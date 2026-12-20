using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using WindowProbe;

namespace ScaleProbe;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Console.WriteLine($"PASS coordinate checks {Calibration.CheckMapping()}");
        if (args is ["--check"]) return 0;
        bool manual = args is [] or ["--manual"];
        bool layered = args is ["--layered"];
        if (!manual && !layered && args is not ["--measure"]) return 2;
        if (Screen.PrimaryScreen?.Bounds.Size != Calibration.Output)
        {
            Console.Error.WriteLine("本轮检测要求当前主屏为 2560 × 1440。未改动任何显示设置。");
            return 2;
        }
        var desktop = new WindowsDesktop();
        using var process = desktop.LaunchFixture(scaleSource: true, layered: layered);
        try
        {
            var watch = Stopwatch.StartNew();
            WindowInfo? initial = null;
            while (!process.HasExited && watch.ElapsedMilliseconds < 10000)
            {
                initial = desktop.Find(pid: process.Id).FirstOrDefault(w => desktop.Owns(w.Key) && w.Ordinary);
                if (initial != null && desktop.LastPaint(initial.Key).Sequence > 0) break;
                Thread.Sleep(100);
            }
            if (initial == null) throw new InvalidOperationException("未找到自有标定窗口。");
            var folder = Path.GetFullPath(Path.Combine("artifacts", "scale-evidence", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")));
            Directory.CreateDirectory(folder);
            Console.WriteLine($"Evidence {folder}");
            using var view = new ScaleView(desktop, initial, manual, layered, folder);
            Application.Run(view);
            return view.Result;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Refresh();
                process.CloseMainWindow();
                process.WaitForExit(4000);
            }
        }
    }
}

internal sealed class ScaleView : Form
{
    readonly WindowsDesktop desktop;
    readonly WindowInfo initial;
    readonly Calibration calibration;
    readonly Trial trial;
    readonly bool manual, layered;
    bool incomplete;
    int livePassed;
    readonly string folder;
    readonly List<object> report = [];
    readonly HashSet<int> visited = [];
    readonly CancellationTokenSource stop = new();
    readonly Pixels[] cases = Pixels.Presets.Skip(1).ToArray();
    Size source;
    int step, presses, misses;
    Bitmap? picture;
    bool takingClicks, finished;
    string feedback = "";
    public int Result { get; private set; } = 1;

    public ScaleView(WindowsDesktop desktop, WindowInfo initial, bool manual, bool layered, string folder)
    {
        this.desktop = desktop;
        this.initial = initial;
        this.manual = manual;
        this.layered = layered;
        this.folder = folder;
        calibration = new(desktop, initial);
        trial = new(desktop, desktop.Owns);
        Text = "Game Stretching · 2560 × 1440 外部缩放验证";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen!.Bounds;
        KeyPreview = true;
        TopMost = true;
        BackColor = Color.FromArgb(9, 23, 46);
        DoubleBuffered = true;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!finished)
        {
            e.Cancel = true;
            stop.Cancel();
        }
        base.OnFormClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) stop.Cancel();
        if (e.KeyCode == Keys.Space && takingClicks) takingClicks = false;
        base.OnKeyDown(e);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            Bounds = Screen.PrimaryScreen!.Bounds;
            Activate();
            await Task.Delay(400, stop.Token);
            if (ClientSize != Calibration.Output) throw new InvalidOperationException($"输出尺寸不符 {ClientSize}");
            for (step = 0; step < cases.Length; step++)
                await Measure(cases[step]);
            if (!manual) Console.WriteLine($"DWM live geometry and pulse: {livePassed}/{cases.Length}. Single-frame geometry: {cases.Length}/{cases.Length}.");
            else Console.WriteLine(incomplete ? "手动标定不完整。" : "输出窗已覆盖全部靶区。请另查源窗口收到的点击数。");
            Result = incomplete ? 4 : 0;
        }
        catch (OperationCanceledException) { Console.WriteLine("已取消，恢复标定窗。"); Result = 3; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        finally
        {
            if (trial.Original != null) Console.WriteLine(trial.Restore().Message);
            picture?.Dispose();
            picture = null;
            finished = true;
            Close();
        }
    }

    async Task Measure(Pixels dim)
    {
        var ct = stop.Token;
        source = new Size(dim.Width, dim.Height);
        visited.Clear(); presses = 0; misses = 0;
        var old = desktop.LastPaint(initial.Key);
        long sourceBefore = calibration.SourceClicks();
        var request = trial.Apply(initial, dim, Position.Center, true);
        if (!request.Success) throw new InvalidOperationException(request.Message);
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(65, ct);
            var paint = desktop.LastPaint(initial.Key);
            if (paint.Sequence != old.Sequence && paint.Size == dim) break;
        }
        if (!trial.Observe().Success || desktop.LastPaint(initial.Key).Size != dim)
            throw new InvalidOperationException("源窗口未按目标重绘。");
        var actual = calibration.CheckOwner();
        Console.WriteLine($"Source {actual.Client} / Output {ClientSize.Width} x {ClientSize.Height} / DPI {DeviceDpi}");
        AuditResult? live = null, afterRepaint = null;
        int pulse = 0;
        if (!manual)
        {
            var thumbnail = calibration.StartThumbnail(Handle);
            if (thumbnail != 0)
            {
                try
                {
                    Calibration.DwmFlush();
                    await Task.Delay(450, ct);
                    live = Calibration.Inspect(this, source);
                    Console.WriteLine($"DWM {live}");
                    calibration.RepaintSource();
                    for (int i = 0; i < 9; i++)
                    {
                        await Task.Delay(100, ct);
                        pulse |= Calibration.ReadPulse(this, source);
                    }
                    afterRepaint = Calibration.Inspect(this, source);
                    Console.WriteLine($"DWM after repaint, live pulse={pulse == 3} {afterRepaint}");
                }
                finally { Calibration.DwmUnregisterThumbnail(thumbnail); }
            }
            if (live?.Passed == true && afterRepaint?.Passed == true && pulse == 3) livePassed++;
        }
        picture = calibration.ReadSource(source);
        var raster = PixelAudit.Analyze(picture, source);
        if (!raster.Passed) throw new InvalidOperationException($"拉伸位图校验失败 {raster}");
        Refresh();
        Calibration.DwmFlush();
        await Task.Delay(500, ct);
        var visible = Calibration.Inspect(this, source);
        Console.WriteLine($"Panel {visible}");
        if (!visible.Passed) throw new InvalidOperationException($"实际输出未通过 {visible.Note}");
        // Persist only our own scaled pixels, never desktop readback.
        if (!manual) picture.Save(Path.Combine(folder, $"source-{dim.Width}x{dim.Height}.png"), ImageFormat.Png);
        string coverage = "unmeasured";
        if (manual)
        {
            takingClicks = true;
            feedback = "用鼠标点亮九个粉色方块，顺序不限";
            Invalidate();
            var clock = Stopwatch.StartNew();
            while (takingClicks && visited.Count < 9 && clock.Elapsed.TotalSeconds < 100)
            {
                await Task.Delay(100, ct);
                if (!ContainsFocus && clock.Elapsed.TotalSeconds > 2) throw new InvalidOperationException("输出窗失焦，本轮已停止。");
            }
            coverage = visited.Count == 9 ? "complete" : takingClicks ? "timeout" : "skipped";
            incomplete |= visited.Count != 9;
            takingClicks = false;
            Invalidate();
            await Task.Delay(350, ct);
        }
        long received = calibration.SourceClicks() - sourceBefore;
        bool maintained = trial.Observe().Success;
        var restore = trial.Restore();
        bool restored = restore.Success && desktop.Read(initial.Key.Handle) == initial;
        Console.WriteLine($"Mouse output={presses} distinctTargets={visited.Count} outside={misses} source={received} stable={maintained} restored={restored}");
        report.Add(new
        {
            Source = dim.ToString(),
            Output = "2560 × 1440",
            Dpi = DeviceDpi,
            Layered = layered,
            Thumbnail = live,
            RepaintedThumbnail = afterRepaint,
            LiveChangeSeen = pulse == 3,
            Raster = raster,
            Screen = visible,
            Manual = manual,
            OutputPresses = presses,
            DistinctTargets = visited.Count,
            Misses = misses,
            Coverage = coverage,
            MappedHits = presses - misses,
            RepeatHits = presses - misses - visited.Count,
            SourcePresses = received,
            Stable = maintained,
            Restored = restored
        });
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        picture.Dispose();
        picture = null;
        Refresh();
        if (!restored || !maintained) throw new InvalidOperationException("源窗口未保持预期尺寸或未恢复，终止。");
        if (coverage == "timeout") throw new OperationCanceledException();
        await Task.Delay(160, ct);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!takingClicks || e.Button != MouseButtons.Left) return;
        presses++;
        var pos = Calibration.Map(e.Location, ClientSize, source);
        var pts = Calibration.Targets(source);
        int hit = Array.FindIndex(pts, p => Math.Abs(pos.X - p.X) <= 20 && Math.Abs(pos.Y - p.Y) <= 20);
        if (hit >= 0) visited.Add(hit); else misses++;
        feedback = hit < 0 ? "请点粉色方块内部" : $"靶点 {hit + 1}    输出 ({e.X}, {e.Y})   →   源坐标 ({pos.X}, {pos.Y})";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (picture != null) g.DrawImageUnscaled(picture, 0, 0);
        if (!takingClicks) return;
        var points = Calibration.Targets(source);
        using var pen = new Pen(Color.FromArgb(94, 239, 162), 6);
        foreach (int id in visited)
        {
            Point p = Calibration.Map(points[id], source, ClientSize);
            g.DrawEllipse(pen, p.X - 33, p.Y - 33, 66, 66);
            g.DrawLines(pen, [new Point(p.X - 12, p.Y), new Point(p.X - 2, p.Y + 10), new Point(p.X + 14, p.Y - 12)]);
        }
        using var label = new Font("Microsoft YaHei UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Microsoft YaHei UI", 21, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bar = new SolidBrush(Color.FromArgb(240, 15, 36, 67));
        int x = ClientSize.Width / 2;
        g.FillRectangle(bar, x - 480, 110, 960, 110);
        const TextFormatFlags align = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, $"第 {step + 1} / 5 组     {source.Width} × {source.Height}   →   2560 × 1440       命中 {visited.Count} / 9",
            label, new Rectangle(x - 480, 112, 960, 55), Color.White, align);
        TextRenderer.DrawText(g, feedback, small, new Rectangle(x - 480, 168, 960, 44), Color.FromArgb(118, 240, 210), align);
        TextRenderer.DrawText(g, "点亮后自动换档     ·     空格跳过本档     ·     Esc 结束", small,
            new Rectangle(x - 430, ClientSize.Height - 175, 860, 65), Color.White, Color.FromArgb(15, 36, 67), align);
    }
}
