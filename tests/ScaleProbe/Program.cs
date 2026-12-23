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
        if (args is ["--starrail-check"]) return GameSourceCheck.Run("starrail");
        if (args is ["--wuwa-check"]) return GameSourceCheck.Run("wuwa");
        if (args is ["--wuwa-preview"]) return LivePreview.Run();
        if (args is ["--magpie-check", var source] && source is "fixture" or "wuwa" or "starrail")
            return MagpieCheck.Run(source);
        Console.WriteLine($"PASS coordinate checks {Calibration.CheckMapping()}");
        if (args is ["--check"]) return 0;
        bool manual = args is [] or ["--manual"];
        bool t1 = args is ["--t1"] or ["--t1", "--layered"];
        bool layered = args is ["--layered"] or ["--t1", "--layered"];
        if (!manual && !layered && !t1 && args is not ["--measure"]) return 2;
        Size output = t1 ? Calibration.T1Output : Calibration.Output;
        if (t1)
            foreach (var display in Screen.AllScreens)
                Console.WriteLine($"Display {display.DeviceName}: {display.Bounds.Width} x {display.Bounds.Height} physical px");
        var screen = t1
            ? Screen.AllScreens.FirstOrDefault(s => s.Bounds.Width >= output.Width && s.Bounds.Height >= output.Height)
            : Screen.PrimaryScreen;
        bool fullyVisible = screen != null && (t1 || screen.Bounds.Size == output);
        if (!t1 && !fullyVisible)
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
            using var view = new ScaleView(desktop, initial, manual, layered, folder, output,
                (screen ?? Screen.PrimaryScreen)!.Bounds.Location, fullyVisible,
                t1 ? Calibration.T1Sources : Pixels.Presets.Skip(1).ToArray());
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
    readonly bool fullyVisible, movable;
    readonly Size output;
    readonly Point origin;
    bool incomplete;
    int livePassed;
    readonly string folder;
    readonly List<object> report = [];
    readonly HashSet<int> visited = [];
    readonly CancellationTokenSource stop = new();
    readonly Pixels[] cases;
    Size source;
    int step, presses, misses;
    Bitmap? picture;
    bool takingClicks, finished;
    string feedback = "";
    public int Result { get; private set; } = 1;

    public ScaleView(WindowsDesktop desktop, WindowInfo initial, bool manual, bool layered, string folder,
        Size output, Point origin, bool fullyVisible, Pixels[] cases)
    {
        this.desktop = desktop;
        this.initial = initial;
        this.manual = manual;
        this.layered = layered;
        this.folder = folder;
        this.output = output;
        this.origin = origin;
        this.fullyVisible = fullyVisible;
        movable = output == Calibration.T1Output;
        this.cases = cases;
        calibration = new(desktop, initial, output);
        trial = new(desktop, desktop.Owns);
        Text = $"Game Stretching · {output.Width} × {output.Height} 外部缩放验证";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = movable ? FormBorderStyle.FixedSingle : FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        Location = origin;
        ClientSize = output;
        KeyPreview = true;
        TopMost = true;
        BackColor = movable ? Color.Black : Color.FromArgb(9, 23, 46);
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
            ClientSize = output;
            Activate();
            await Task.Delay(400, stop.Token);
            VerifyOutput();
            if (fullyVisible && !manual)
            {
                Console.WriteLine("如测试窗未在前台，请点击标定输出窗口继续；Esc 取消。");
                var wait = Stopwatch.StartNew();
                while (!ContainsFocus && wait.Elapsed < TimeSpan.FromSeconds(15))
                    await Task.Delay(100, stop.Token);
            }
            if (!fullyVisible)
                Console.WriteLine("无显示器能完整显示该物理尺寸；仅验证实际客户区与位图，不验证屏幕画面。");
            for (step = 0; step < cases.Length; step++)
                await Measure(cases[step]);
            if (!manual)
            {
                Console.WriteLine($"DWM live geometry and pulse: {(fullyVisible ? $"{livePassed}/{cases.Length}" : "not measured")}. " +
                    $"Single-frame raster: {cases.Length}/{cases.Length}. Screen readback: {(fullyVisible ? "passed" : "not measured")}.");
            }
            else Console.WriteLine(incomplete ? "手动标定不完整。" : "输出窗已覆盖全部靶区。请另查源窗口收到的点击数。");
            bool t1LiveFailed = output == Calibration.T1Output && fullyVisible && livePassed != cases.Length;
            Result = incomplete || t1LiveFailed ? 4 : 0;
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
        VerifyOutput();
        Console.WriteLine($"Source {actual.Client} / Output {ClientSize.Width} x {ClientSize.Height} / DPI {DeviceDpi}");
        AuditResult? live = null, afterRepaint = null;
        AuditResult? movedLive = null;
        bool moved = false;
        int pulse = 0;
        if (!manual && fullyVisible)
        {
            var thumbnail = calibration.StartThumbnail(Handle);
            if (thumbnail != null)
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
                    if (movable)
                    {
                        var before = Location;
                        var work = Screen.FromHandle(Handle).WorkingArea;
                        int x = Math.Clamp(before.X, work.Left, Math.Max(work.Left, work.Right - Width));
                        int y = Math.Clamp(before.Y, work.Top, Math.Max(work.Top, work.Bottom - Height));
                        int left = x - work.Left, right = work.Right - Width - x;
                        Location = new Point(x + (right >= left ? Math.Min(120, Math.Max(0, right)) : -Math.Min(120, left)), y);
                        moved = Location != before;
                        await Task.Delay(200, ct);
                        VerifyOutput();
                        movedLive = Calibration.Inspect(this, source);
                        Console.WriteLine($"DWM after move {before} -> {Location}, moved={moved} {movedLive}");
                    }
                }
                finally { thumbnail.Dispose(); }
            }
            if (live?.Passed == true && afterRepaint?.Passed == true && pulse == 3 &&
                (!movable || (moved && movedLive?.Passed == true))) livePassed++;
        }
        picture = calibration.ReadSource(source);
        var raster = Calibration.Analyze(picture, source);
        if (!raster.Passed) throw new InvalidOperationException($"拉伸位图校验失败 {raster}");
        Refresh();
        Calibration.DwmFlush();
        await Task.Delay(500, ct);
        VerifyOutput();
        var visible = fullyVisible ? Calibration.Inspect(this, source) : null;
        if (visible != null)
        {
            Console.WriteLine($"Panel {visible}");
            if (!visible.Passed) throw new InvalidOperationException($"实际输出未通过 {visible.Note}");
        }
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
            Output = new Pixels(output.Width, output.Height).ToString(),
            OutputClient = new Pixels(ClientSize.Width, ClientSize.Height).ToString(),
            FullyVisible = fullyVisible,
            Dpi = DeviceDpi,
            Layered = layered,
            Thumbnail = live,
            RepaintedThumbnail = afterRepaint,
            Moved = moved,
            MovedThumbnail = movedLive,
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

    void VerifyOutput()
    {
        if (ClientSize != output || (!movable && PointToScreen(Point.Empty) != origin))
            throw new InvalidOperationException($"输出尺寸或位置不符：{ClientSize}，{PointToScreen(Point.Empty)}");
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
        TextRenderer.DrawText(g, $"第 {step + 1} / {cases.Length} 组     {source.Width} × {source.Height}   →   {output.Width} × {output.Height}       命中 {visited.Count} / 9",
            label, new Rectangle(x - 480, 112, 960, 55), Color.White, align);
        TextRenderer.DrawText(g, feedback, small, new Rectangle(x - 480, 168, 960, 44), Color.FromArgb(118, 240, 210), align);
        TextRenderer.DrawText(g, "点亮后自动换档     ·     空格跳过本档     ·     Esc 结束", small,
            new Rectangle(x - 430, ClientSize.Height - 175, 860, 65), Color.White, Color.FromArgb(15, 36, 67), align);
    }
}
