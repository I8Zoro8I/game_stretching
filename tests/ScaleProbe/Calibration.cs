using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using WindowProbe;

namespace ScaleProbe;

// This probe can only read the calibration process created by its own WindowsDesktop.
internal sealed class Calibration(WindowsDesktop desktop, WindowInfo original, Size outputSize)
{
    public const int W = 2560, H = 1440;
    public static Size Output => new(W, H);
    public static Size T1Output => new(Thumbnail.Output.Width, Thumbnail.Output.Height);
    public static Pixels[] T1Sources => [new(2560, 1440), new(3840, 2160)];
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
        foreach (var dim in T1Sources)
        {
            Size s = new(dim.Width, dim.Height);
            var content = T1Output;
            if (content.Width * s.Height != content.Height * s.Width)
                throw new InvalidOperationException("T-1 等比画面区域错误");
            foreach (var mark in Targets(s))
            {
                var back = Map(Map(mark, s, content), content, s);
                if (Math.Abs(back.X - mark.X) > 1 || Math.Abs(back.Y - mark.Y) > 1)
                    throw new InvalidOperationException("T-1 靶心坐标反算越界");
                n++;
            }
            n += CheckAxis(s.Width, content.Width);
            n += CheckAxis(s.Height, content.Height);
        }
        return n;
    }

    static int CheckAxis(int source, int output)
    {
        int previous = 0;
        for (int i = 0; i < output; i++)
        {
            int mapped = Map(new Point(i, 0), new Size(output, 1), new Size(source, 1)).X;
            int expected = (int)Math.Floor((i + 0.5) * source / output);
            if (mapped != expected || mapped < previous || mapped >= source ||
                (i == 0 && mapped != 0) || (i == output - 1 && mapped != source - 1))
                throw new InvalidOperationException("T-1 输出轴坐标映射错误");
            previous = mapped;
        }
        return output;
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
        var result = new Bitmap(outputSize.Width, outputSize.Height, PixelFormat.Format32bppRgb);
        using var output = Graphics.FromImage(result);
        output.InterpolationMode = InterpolationMode.HighQualityBilinear;
        output.PixelOffsetMode = PixelOffsetMode.Half;
        output.CompositingMode = CompositingMode.SourceCopy;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        output.Clear(Color.Black);
        output.DrawImage(input, new Rectangle(Point.Empty, outputSize), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
        return result;
    }

    public Thumbnail? StartThumbnail(nint dest)
    {
        var source = CheckOwner();
        return StartThumbnail(dest, source.Key.Handle, outputSize);
    }

    public static Thumbnail? StartThumbnail(nint dest, nint source, Size outputSize) =>
        Thumbnail.Start(dest, source, new Pixels(outputSize.Width, outputSize.Height));

    public void RepaintSource()
    {
        const uint InvalidateAndUpdateNow = 0x0001 | 0x0100;
        if (!RedrawWindow(CheckOwner().Key.Handle, 0, 0, InvalidateAndUpdateNow))
            throw new InvalidOperationException("标定源重绘失败。");
    }

    public static int ReadPulse(Form output, Size source)
    {
        var mark = Map(new Point(source.Width / 2 - 600, source.Height / 2 - 120), source, output.ClientSize);
        Point p = output.PointToScreen(mark);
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
        var size = output.ClientSize;
        var origin = output.PointToScreen(Point.Empty);
        bool Ready() => GetForegroundWindow() == output.Handle && output.ClientSize == size &&
            output.PointToScreen(Point.Empty) == origin &&
            Screen.FromHandle(output.Handle).Bounds.Contains(new Rectangle(origin, size));
        if (!Ready()) throw new InvalidOperationException("测量时请保持标定输出完整显示在前台。");
        foreach (var t in Targets(source))
        {
            var p = Map(t, source, size);
            p.Offset(origin);
            if (WindowFromPoint(p) != output.Handle) throw new InvalidOperationException("检测点被其他窗口遮挡。");
        }
        using var visible = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(visible))
            g.CopyFromScreen(origin, Point.Empty, size, CopyPixelOperation.SourceCopy);
        if (!Ready()) throw new InvalidOperationException("采样期间输出位置、尺寸或焦点变化。");
        return Analyze(visible, source);
    }

    public static AuditResult Analyze(Bitmap image, Size source)
    {
        var result = PixelAudit.Analyze(image, source);
        if (!result.Passed || image.Size != T1Output) return result;
        // The dark-blue chart is never black at the outer edge, away from rounded corners.
        int w = image.Width, h = image.Height;
        Point[] edges = [new(w / 3, 1), new(w * 2 / 3, 1), new(w / 3, h - 2), new(w * 2 / 3, h - 2),
            new(1, h / 3), new(1, h * 2 / 3), new(w - 2, h / 3), new(w - 2, h * 2 / 3)];
        foreach (var p in edges)
            if (image.GetPixel(p.X, p.Y).B < 20)
                return result with { Passed = false, Note = $"画面没有覆盖边缘 ({p.X}, {p.Y})" };
        return result;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetProp(nint hwnd, string key);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] static extern bool RedrawWindow(nint hwnd, nint update, nint region, uint flags);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point pt);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
}
