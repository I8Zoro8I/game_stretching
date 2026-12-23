using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowProbe;

namespace ScaleProbe;

internal static class GameSourceCheck
{
    public static int Run(string id)
    {
        var profile = Profile.Games.Single(game => game.Id == id);
        string name = profile.Name;
        var desktop = new WindowsDesktop();
        var clock = Stopwatch.StartNew();
        Console.WriteLine($"Waiting up to 20 seconds for a foreground {name} 2K/4K window.");
        string? last = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            var candidates = desktop.Find(profile)
                .Where(w => !w.Minimized && (id != "starrail" || w.Key.ClassName == "UnityWndClass"))
                .ToArray();
            string state;
            if (candidates.Length == 1)
            {
                var window = candidates[0];
                bool supported = Calibration.T1Sources.Contains(window.Client);
                var hit = ReadHitCount(desktop, window);
                state = $"{name} client {window.Client}; {window.Mode}; DPI {window.Dpi}; " +
                    $"source geometry {(supported ? "matches" : "does not match")} T-1; " +
                    $"foreground hit test {(hit is int count ? $"{count}/9" : "unavailable")}.";
                if (supported && hit == 9)
                {
                    Console.WriteLine(state);
                    Console.WriteLine("Geometry only. Verify the in-game resolution and render scale separately. No output window or input forwarding.");
                    return 0;
                }
            }
            else
                state = candidates.Length == 0 ? $"No visible {name} game window." : "Multiple candidates; no window selected.";
            if (state != last) Console.WriteLine(state);
            last = state;
            Thread.Sleep(250);
        }
        Console.WriteLine("No qualifying foreground sample. No game state was changed.");
        return 4;
    }

    static int? ReadHitCount(WindowsDesktop desktop, WindowInfo window)
    {
        nint hwnd = window.Key.Handle;
        var origin = Point.Empty;
        if (GetForegroundWindow() != hwnd || !ClientToScreen(hwnd, ref origin)) return null;
        int hits = 0;
        foreach (int x in new[] { 0, window.Client.Width / 2, window.Client.Width - 1 })
            foreach (int y in new[] { 0, window.Client.Height / 2, window.Client.Height - 1 })
            {
                nint hit = WindowFromPoint(new Point(origin.X + x, origin.Y + y));
                if (hit == hwnd || GetAncestor(hit, 2) == hwnd) hits++;
            }
        var after = Point.Empty;
        return ClientToScreen(hwnd, ref after) && after == origin &&
            desktop.Read(hwnd) == window && GetForegroundWindow() == hwnd ? hits : null;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
}
