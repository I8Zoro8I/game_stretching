using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using WindowProbe;

namespace ScaleProbe;

// This probe can only read the calibration process created by its own WindowsDesktop.
internal sealed class Calibration(WindowsDesktop desktop, WindowInfo original)
{
    public const int W = 2560, H = 1440;
    public static Size Output => new(W, H);
    public static Point[] Targets(Size s) =>
        (from y in new[] { 64, s.Height / 2, s.Height - 65 }
         from x in new[] { 64, s.Width / 2, s.Width - 65 }
         select new Point(x, y)).ToArray();

    public static Point Map(Point p, Size from, Size to) => new(
        (int)((2L * p.X + 1) * to.Width / (2L * from.Width)),
        (int)((2L * p.Y + 1) * to.Height / (2L * from.Height)));

    public static int CheckMapping()
    {
        int n = 0;
        foreach (var dim in Pixels.Presets.Skip(1))
        {
            Size s = new(dim.Width, dim.Height);
            foreach (Point mark in Targets(s))
            {
                var p = Map(mark, s, Output);
                var back = Map(p, Output, s);
                if (Math.Abs(back.X - mark.X) > 1 || Math.Abs(back.Y - mark.Y) > 1) throw new InvalidOperationException("靶心坐标反算越界");
                n++;
            }
            for (int i = 0; i < W; i++)
            {
                var p = new Point(i, i % H);
                if (Map(Map(p, Output, s), s, Output) != p) throw new InvalidOperationException("显示坐标往返错误");
                n++;
            }
        }
        return n;
    }

    public WindowInfo CheckOwner()
    {
        var current = desktop.Read(original.Key.Handle);
        if (current?.Key != original.Key || !desktop.Owns(current.Key) || !current.Ordinary ||
            GetProp(current.Key.Handle, "GameStretching.Fixture.SourceClicks") == 0)
            throw new InvalidOperationException("标定窗口已关闭、重建或切换状态，停止测量。");
        return current;
    }

    public long SourceClicks() => (long)GetProp(CheckOwner().Key.Handle, "GameStretching.Fixture.SourceClicks") - 1;

    // One synchronous WM_PRINT snapshot per preset, never per frame.
    public Bitmap ReadSource(Size source)
    {
        var live = CheckOwner();
        if (live.Client != new Pixels(source.Width, source.Height)) throw new InvalidOperationException("标定源尺寸变化");
        using var input = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(input))
        {
            var hdc = g.GetHdc();
            try
            {
                if (!PrintWindow(live.Key.Handle, hdc, 1)) throw new InvalidOperationException("标定源未能绘制完整客户区。");
            }
            finally { g.ReleaseHdc(hdc); }
        }
        if (CheckOwner().Client != live.Client) throw new InvalidOperationException("读取期间源尺寸变化");
        var baseline = PixelAudit.Analyze(input, source);
        if (!baseline.Passed) throw new InvalidOperationException($"源图未通过检测 {baseline}");
        var result = new Bitmap(W, H, PixelFormat.Format32bppRgb);
        using var output = Graphics.FromImage(result);
        output.InterpolationMode = InterpolationMode.HighQualityBilinear;
        output.PixelOffsetMode = PixelOffsetMode.Half;
        output.CompositingMode = CompositingMode.SourceCopy;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        output.DrawImage(input, new Rectangle(Point.Empty, Output), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
        return result;
    }

    public nint StartThumbnail(nint dest)
    {
        var source = CheckOwner();
        int result = DwmRegisterThumbnail(dest, source.Key.Handle, out var thumbnail);
        if (result != 0) return 0;
        var properties = new ThumbnailProperties
        {
            Flags = 1 | 4 | 8 | 16,
            Destination = new Rect(0, 0, W, H),
            Opacity = 255,
            Visible = 1,
            ClientOnly = 1
        };
        if (DwmUpdateThumbnailProperties(thumbnail, ref properties) == 0) return thumbnail;
        DwmUnregisterThumbnail(thumbnail);
        return 0;
    }

    public void RepaintSource()
    {
        const uint InvalidateAndUpdateNow = 0x0001 | 0x0100;
        if (!RedrawWindow(CheckOwner().Key.Handle, 0, 0, InvalidateAndUpdateNow))
            throw new InvalidOperationException("标定源重绘失败。");
    }

    public static int ReadPulse(Form output, Size source)
    {
        Point p = output.PointToScreen(Map(new Point(source.Width / 2 - 600, source.Height / 2 - 120), source, Output));
        if (GetForegroundWindow() != output.Handle || WindowFromPoint(p) != output.Handle) return 0;
        using var pixel = new Bitmap(1, 1);
        using (var g = Graphics.FromImage(pixel)) g.CopyFromScreen(p, Point.Empty, pixel.Size);
        var c = pixel.GetPixel(0, 0);
        if (c.R > 200 && c.G > 160 && c.B < 60) return 1;
        if (c.R < 125 && c.G < 165 && c.B > 165) return 2;
        return 0;
    }

    // Examine only a foreground output that we own. Never persist desktop pixels.
    public static AuditResult Inspect(Form output, Size source)
    {
        static bool Ready(Form form) => GetForegroundWindow() == form.Handle && form.ClientSize == Output &&
            form.PointToScreen(Point.Empty) == Screen.PrimaryScreen!.Bounds.Location;
        if (!Ready(output)) throw new InvalidOperationException("测量时请保持标定输出在主屏前台。");
        var origin = output.PointToScreen(Point.Empty);
        foreach (var t in Targets(source))
        {
            var p = Map(t, source, Output);
            p.Offset(origin);
            if (WindowFromPoint(p) != output.Handle) throw new InvalidOperationException("检测点被其他窗口遮挡。");
        }
        using var visible = new Bitmap(W, H, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(visible))
            g.CopyFromScreen(origin, Point.Empty, Output, CopyPixelOperation.SourceCopy);
        if (!Ready(output)) throw new InvalidOperationException("采样期间焦点变化。");
        return PixelAudit.Analyze(visible, source);
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    struct ThumbnailProperties
    {
        public uint Flags;
        public Rect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetProp(nint hwnd, string key);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] static extern bool RedrawWindow(nint hwnd, nint update, nint region, uint flags);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point pt);
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref ThumbnailProperties properties);
    [DllImport("dwmapi.dll")] public static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
}
