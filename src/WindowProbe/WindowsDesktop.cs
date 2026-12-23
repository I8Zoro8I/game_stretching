using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowProbe;

public sealed class WindowsDesktop : IDesktop
{
    private readonly record struct Owner(int Pid, uint Tid, string Name, long Started);
    private const string FixtureProperty = "GameStretching.Fixture.Generation";

    private static Owner? GetOwner(nint hwnd)
    {
        uint tid = GetWindowThreadProcessId(hwnd, out int pid);
        if (tid == 0 || pid == Environment.ProcessId) return null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return new(pid, tid, proc.ProcessName, proc.StartTime.ToFileTimeUtc());
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null; // Process exited or its identity is inaccessible. No elevation.
        }
    }

    public List<WindowInfo> Find(Profile? game = null, int? pid = null, bool manual = false)
    {
        var result = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, 4) != 0) return true; // GW_OWNER
            GetWindowThreadProcessId(h, out var owner);
            if (pid != null && owner != pid) return true;
            if (GetOwner(h) is not { } process) return true;
            if (!manual && pid == null)
            {
                if (game == null || !game.CandidateProcess(process.Name)) return true;
                var title = new StringBuilder(260);
                if (GetWindowText(h, title, title.Capacity) == 0 || !game.Matches(process.Name, title.ToString()))
                    return true;
            }
            if (manual && new[] { "launcher", "updater", "crashreport", "shellexperiencehost", "explorer" }
                .Any(t => process.Name.Contains(t, StringComparison.OrdinalIgnoreCase))) return true;
            if (Read(h) is { } info && (info.Minimized || (info.Client.Width >= 200 && info.Client.Height >= 100)
                || pid != null) && info.Key.ProcessId == process.Pid && info.Key.Started == process.Started)
                result.Add(info);
            return true;
        }, 0);
        return result.OrderByDescending(w => (long)w.Client.Width * w.Client.Height).ToList();
    }

    public WindowInfo? Read(nint handle)
    {
        if (!IsWindowVisible(handle) || GetWindow(handle, 4) != 0 || GetOwner(handle) is not { } p) return null;
        if (DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
        uint style = unchecked((uint)GetWindowLong(handle, -16)), ex = unchecked((uint)GetWindowLong(handle, -20));
        if (style == 0 || (style & 0x40000000) != 0 || (ex & 0x08000080) != 0) return null;
        var name = new StringBuilder(256);
        if (GetClassName(handle, name, name.Capacity) == 0 || name.ToString() == "#32770") return null;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetWindowRect(handle, out var frame) || !GetClientRect(handle, out var client)
            || !GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor)) return null;
        uint dpi = GetDpiForWindow(handle);
        var generation = p.Name == "StretchFixture" ? GetProp(handle, FixtureProperty) : 0;
        if (dpi == 0 || GetWindowThreadProcessId(handle, out int pid) != p.Tid || pid != p.Pid) return null;
        var key = new Identity(handle, pid, p.Started, p.Tid, name.ToString(), generation);
        return new(key, p.Name, frame.Bounds, client.Bounds.Size, style, ex, monitor.Work.Bounds,
            monitor.Device.Replace(@"\\.\", ""), dpi, IsIconic(handle), IsZoomed(handle));
    }

    private Process? fixture;

    // Bind ownership only to a new child started from the adjacent test executable.
    public Process LaunchFixture(string? nonce = null, bool scaleSource = false, bool layered = false)
    {
        if (nonce != null && scaleSource) throw new ArgumentException("测试模式不能混用。");
        if (fixture is { HasExited: false }) return fixture;
        fixture?.Dispose();
        var file = Path.Combine(AppContext.BaseDirectory, "StretchFixture.exe");
        if (!File.Exists(file)) throw new FileNotFoundException("缺少自有测试窗。请解压完整便携包后重试。");
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        if (scaleSource) start.ArgumentList.Add(layered ? "--scale-layered" : "--scale-source");
        else if (layered) start.ArgumentList.Add("--layered-display");
        if (nonce != null)
        {
            if (nonce.Length == 0 || !nonce.All(char.IsAsciiDigit)) throw new ArgumentException(nameof(nonce));
            start.ArgumentList.Add("--automation");
            start.ArgumentList.Add(nonce);
        }
        fixture = Process.Start(start) ?? throw new InvalidOperationException("自有测试窗未启动。");
        return fixture;
    }

    public bool Owns(Identity key)
    {
        try
        {
            return key.Generation > 0 && fixture is { HasExited: false }
                && key.ProcessId == fixture.Id && key.Started == fixture.StartTime.ToFileTimeUtc();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; }
    }

    public (uint Sequence, Pixels Size) LastPaint(Identity key)
    {
        if (!Owns(key) || GetProp(key.Handle, FixtureProperty) != key.Generation) return default;
        long raw = GetProp(key.Handle, "GameStretching.Fixture.Paint");
        return ((uint)(raw >> 32), new Pixels((ushort)(raw >> 16), (ushort)raw));
    }

    public int Place(Identity expected, Bounds frame)
    {
        // This build has no write path for games, manually picked windows or unrelated processes.
        var live = Read(expected.Handle);
        if (live?.Key != expected || !live.Ordinary || !Owns(expected) || !frame.Size.Valid) return 1400;
        if (IsHungAppWindow(expected.Handle)) return 1460;
        const uint flags = 0x0004 | 0x0010 | 0x0200; // NOZORDER, NOACTIVATE, NOOWNERZORDER
        if (SetWindowPos(expected.Handle, 0, frame.X, frame.Y, frame.Width, frame.Height, flags)) return 0;
        int code = Marshal.GetLastWin32Error();
        return code == 0 ? 1 : code;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Bounds Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Area, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool Callback(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out int pid);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint h, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint h);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint h);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint h);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint h, uint flags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(nint h, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(nint h, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(nint h, StringBuilder name, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowLong(nint h, int index);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern nint GetProp(nint h, string key);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint h, out Rect rect);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, uint attr, out int value, int size);
}
