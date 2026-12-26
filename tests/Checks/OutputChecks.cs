using System.Runtime.InteropServices;
using System.Windows.Interop;
using GameStretching;
using WindowProbe;

static class OutputChecks
{
    static nint Handle(PreviewWindow window) => new WindowInteropHelper(window).Handle;

    public static Pixels Client(PreviewWindow output)
    {
        if (!GetClientRect(Handle(output), out var rect)) throw new InvalidOperationException("client");
        return new(rect.Right, rect.Bottom);
    }

    public static void TryResize(PreviewWindow output, int dx, int dy)
    {
        var hwnd = Handle(output);
        if (!GetWindowRect(hwnd, out var r) ||
            !SetWindowPos(hwnd, 0, 0, 0, r.Right - r.Left + dx, r.Bottom - r.Top + dy, 0x16))
            throw new InvalidOperationException("test resize");
    }

    public static void CheckEdges(PreviewWindow output)
    {
        var hwnd = Handle(output);
        if (!GetWindowRect(hwnd, out var r)) throw new InvalidOperationException("frame");
        int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
        int[] codes = [13, 12, 14, 10, 1, 11, 16, 15, 17];
        int i = 0;
        foreach (int y in new[] { r.Top + 2, cy, r.Bottom - 3 })
            foreach (int x in new[] { r.Left + 2, cx, r.Right - 3 })
            {
                nint hit = SendMessage(hwnd, 0x84, 0, (y << 16) | (x & 65535));
                if (hit != codes[i]) throw new InvalidOperationException(
                    $"hit test {i}, expected {codes[i]}, got {hit}, bordered {output.Bordered}");
                i++;
            }
    }

    // If another application occupies the first display, use an available monitor
    // for the two small samples. Only this test's output may be moved.
    public static async Task MoveToVisibleDisplay(PreviewWindow output)
    {
        var hwnd = Handle(output);
        if (!GetWindowRect(hwnd, out var frame)) throw new InvalidOperationException("frame");
        var center = new Point((frame.Left + frame.Right)/2, (frame.Top + frame.Bottom)/2);
        if (GetAncestor(WindowFromPoint(center), 2) == hwnd) return;
        var desired = Client(output);
        var displays = new List<Rect>();
        EnumDisplayMonitors(0, 0, (nint monitor, nint dc, ref Rect bounds, nint state) =>
        {
            displays.Add(bounds);
            return true;
        }, 0);
        foreach (var display in displays)
        {
            if (display.Left <= center.X && display.Right > center.X && display.Top <= center.Y && display.Bottom > center.Y)
                continue;
            if (display.Right - display.Left < desired.Width + 50 || display.Bottom - display.Top < desired.Height + 100) continue;
            if (!SetWindowPos(hwnd, -1, display.Left + 25, display.Top + 25, 0, 0, 0x11)) continue;
            await Task.Delay(220);
            var actual = Client(output);
            TryResize(output, desired.Width - actual.Width, desired.Height - actual.Height);
            await Task.Delay(180);
            if (GetAncestor(WindowFromPoint(new(display.Left + 90, display.Top + 90)), 2) == hwnd) break;
        }
    }

    public static async Task LiveColors(PreviewWindow output, Pixels source)
    {
        var hwnd = Handle(output);
        var origin = new Point();
        if (!ClientToScreen(hwnd, ref origin)) throw new InvalidOperationException("origin");
        var size = Client(output);
        var pt = new Point(origin.X + (source.Width / 2 - 600) * size.Width / source.Width,
            origin.Y + (source.Height / 2 - 120) * size.Height / source.Height);
        bool gold = false, blue = false;
        for (int i = 0; i < 25 && !(gold && blue); i++)
        {
            await Task.Delay(100);
            if (GetAncestor(WindowFromPoint(pt), 2) != hwnd) throw new InvalidOperationException("pulse hidden");
            nint dc = GetDC(0);
            uint c = GetPixel(dc, pt.X, pt.Y);
            ReleaseDC(0, dc);
            int r = (byte)c, g = (byte)(c >> 8), b = (byte)(c >> 16);
            gold |= r > 220 && g > 185 && b < 35;
            blue |= r is > 30 and < 100 && g is > 70 and < 145 && b > 190;
        }
        if (!gold || !blue) throw new InvalidOperationException("live thumbnail did not update");
        Console.WriteLine($"PASS live blue/gold transitions {source} -> {size}, bordered {output.Bordered}");
    }

    // Only read individual points that belong to this test's own output window.
    public static void CheckPicture(PreviewWindow output)
    {
        var hwnd = Handle(output);
        var origin = new Point();
        if (!ClientToScreen(hwnd, ref origin)) throw new InvalidOperationException("origin");
        var size = Client(output);
        DwmFlush();
        var dc = GetDC(0);
        int matches = 0;
        try
        {
            foreach (var fy in new[] { .017, .47, .983 })
                foreach (var fx in new[] { .011, .481, .989 })
                {
                    var pt = new Point(origin.X + (int)(fx * size.Width), origin.Y + (int)(fy * size.Height));
                    nint hit = WindowFromPoint(pt);
                    if (GetAncestor(hit, 2) != hwnd)
                    {
                        throw new InvalidOperationException($"output covered at {pt}, check desktop visibility");
                    }
                    uint c = GetPixel(dc, pt.X, pt.Y);
                    if (Math.Abs((int)(c & 255) - 36) < 8 && Math.Abs((int)((c >> 8) & 255) - 61) < 8 &&
                        Math.Abs((int)((c >> 16) & 255) - 84) < 8) matches++;
                    else Console.WriteLine($"marker mismatch {fx},{fy} color {c:X}");
                }
        }
        finally { ReleaseDC(0, dc); }
        if (matches != 9) throw new InvalidOperationException($"Only {matches}/9 targets in output {size}");
        Console.WriteLine($"PASS visible nonuniform output {size} 9/9 targets, bordered {output.Bordered}");
    }

    [StructLayout(LayoutKind.Sequential)] readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] readonly record struct Rect(int Left, int Top, int Right, int Bottom);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint hwnd, ref Point origin);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point pt);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, int flags);
    delegate bool MonitorCallback(nint monitor, nint dc, ref Rect rect, nint state);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint state);
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
}
