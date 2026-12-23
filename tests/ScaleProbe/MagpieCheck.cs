using System.Runtime.InteropServices;
using System.Drawing.Imaging;
using WindowProbe;

namespace ScaleProbe;

internal static class MagpieCheck
{
    const string OutputClass = "Window_Magpie_967EB565-6F73-4E94-AE53-00CC42592A22";
    const string RendererClass = "Magpie_Renderer";

    public static int Run(string profile)
    {
        var desktop = new WindowsDesktop();
        nint window = FindWindow(OutputClass, null);
        if (window == 0 || !IsWindowVisible(window) || IsIconic(window) || GetProp(window, "Magpie.Windowed") == 0)
            return Fail("No visible Magpie windowed output.");
        nint handle = GetProp(window, "Magpie.SrcHWND");
        if (desktop.Read(handle) is not { Minimized: false } source)
            return Fail("The source window could not be read.");
        bool matches = profile == "fixture"
            ? source.ProcessName == "StretchFixture" && source.Key.Generation > 0
            : desktop.Find(Profile.Games.Single(p => p.Id == profile)).Select(w => w.Key).SequenceEqual([source.Key]);
        if (!matches || GetWindow(window, 4) != handle)
            return Fail("The output is not linked to the selected source.");

        // Magpie reports the source and destination image rectangles, excluding frame chrome.
        var from = ReportedBounds(window, "Src");
        var to = ReportedBounds(window, "Dest");
        nint renderer = FindWindowEx(window, 0, RendererClass, null);
        if (renderer == 0) renderer = window;
        if (!ReadClientBounds(renderer, out var client) || !GetWindowRect(window, out var frame))
            return Fail("Output geometry is unavailable.");
        bool Stable() => IsWindowVisible(window) && !IsIconic(window) &&
            GetProp(window, "Magpie.SrcHWND") == handle && desktop.Read(handle) == source &&
            from == ReportedBounds(window, "Src") && to == ReportedBounds(window, "Dest") &&
            ReadClientBounds(renderer, out var clientAfter) && client == clientAfter &&
            GetWindowRect(window, out var after) && frame == after;
        if (!Stable())
            return Fail("Window geometry changed while reading; retry after dragging or resizing.");

        Console.WriteLine($"Source client: {source.Client}; source image: {from.Size}; output image: {to.Size}; " +
            $"renderer client: {client.Size} at ({client.Left}, {client.Top}); output origin: ({frame.Left}, {frame.Top}).");
        if (!Thumbnail.Supports(source.Client) || from.Size != source.Client ||
            to.Size != Thumbnail.Output || client != to)
            return Fail("Image geometry does not meet T-1.");
        var display = Screen.AllScreens.FirstOrDefault(screen => screen.Bounds.Contains(
            Rectangle.FromLTRB(client.Left, client.Top, client.Right, client.Bottom)));
        if (display == null)
            return Fail("The output image is not entirely inside a single display.");
        Console.WriteLine($"Entire output image fits on {display.DeviceName}.");
        if (profile == "fixture" && GetProp(handle, "GameStretching.Fixture.SourceClicks") != 0)
        {
            // Test chart only. Keep screen samples in memory and never write them to disk.
            var size = new Size(client.Size.Width, client.Size.Height);
            using var sample = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            using (var surface = Graphics.FromImage(sample))
                surface.CopyFromScreen(new Point(client.Left, client.Top), Point.Empty, size);
            if (!Stable()) return Fail("Output changed during screen sampling.");
            var audit = Calibration.Analyze(sample, new Size(source.Client.Width, source.Client.Height));
            Console.WriteLine($"Screen chart: {audit.Targets}/9 targets, circle " +
                $"{audit.HorizontalDiameter:F1} x {audit.VerticalDiameter:F1} px; {audit.Note}");
            if (!audit.Passed) return Fail("The actual screen image did not pass chart and edge checks.");
            Console.WriteLine("Screen chart and edge samples passed. Input is not tested.");
            return 0;
        }
        Console.WriteLine("Geometry only. Verify visible edges and game input separately.");
        return 0;
    }

    static Rect ReportedBounds(nint hwnd, string prefix)
    {
        int Read(string suffix) => unchecked((int)GetProp(hwnd, "Magpie." + prefix + suffix));
        return new(Read("Left"), Read("Top"), Read("Right"), Read("Bottom"));
    }

    static bool ReadClientBounds(nint renderer, out Rect bounds)
    {
        bounds = default;
        var origin = Point.Empty;
        if (!GetClientRect(renderer, out var client) || !ClientToScreen(renderer, ref origin))
            return false;
        bounds = new(origin.X, origin.Y, origin.X + client.Size.Width, origin.Y + client.Size.Height);
        return true;
    }

    static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 4;
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        public Pixels Size => new(Right - Left, Bottom - Top);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetProp(nint hwnd, string name);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
}
