using WindowProbe;

namespace ScaleProbe;

internal sealed class LivePreview(WindowsDesktop desktop, WindowInfo source) : Form
{
    static Size Output => Calibration.T1Output;
    Thumbnail? thumbnail;
    readonly System.Windows.Forms.Timer monitor = new() { Interval = 500 };

    public static int Run()
    {
        var desktop = new WindowsDesktop();
        var candidates = desktop.Find(Profile.Games.Single(g => g.Id == "wuwa"))
            .Where(w => !w.Minimized).ToArray();
        if (candidates.Length != 1 || !Calibration.T1Sources.Contains(candidates[0].Client))
        {
            Console.Error.WriteLine("需要一个可见的鸣潮 2560 × 1440 或 3840 × 2160 窗口。");
            return 4;
        }
        using var preview = new LivePreview(desktop, candidates[0]);
        Application.Run(preview);
        return preview.Result;
    }

    int Result { get; set; } = 1;

    protected override void OnLoad(EventArgs e)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Color.Black;
        Text = $"鸣潮 · {source.Client} → {Output.Width} × {Output.Height} · 仅预览";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = Output;
        base.OnLoad(e);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (ClientSize != Output || !SourceUnchanged() ||
            (thumbnail = Calibration.StartThumbnail(Handle, source.Key.Handle, ClientSize)) == null)
        {
            Console.Error.WriteLine("未能创建鸣潮实时预览。未更改游戏。");
            Close();
            return;
        }
        Console.WriteLine($"DWM registered: {source.Client} -> {ClientSize.Width} x {ClientSize.Height}. Verify visible pixels separately.");
        Result = 0;
        monitor.Tick += (_, _) =>
        {
            if (!SourceUnchanged() || (WindowState != FormWindowState.Minimized && ClientSize != Output))
            {
                Console.Error.WriteLine("源窗口或输出尺寸已变化，关闭预览。");
                Close();
            }
        };
        monitor.Start();
    }

    bool SourceUnchanged() => desktop.Read(source.Key.Handle) is { Minimized: false } current &&
        current.Key == source.Key && current.Client == source.Client;

    protected override void Dispose(bool disposing)
    {
        if (disposing) monitor.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        thumbnail?.Dispose();
        thumbnail = null;
        base.OnHandleDestroyed(e);
    }
}
