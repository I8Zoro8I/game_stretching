using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WindowProbe;

namespace GameStretching;

internal sealed class PreviewWindow : Window
{
    readonly WindowsDesktop desktop;
    readonly WindowInfo source;
    readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromMilliseconds(500) };
    Thumbnail? thumbnail;
    nint hwnd;
    public string? EndReason { get; private set; }

    public PreviewWindow(WindowsDesktop desktop, WindowInfo source, string name)
    {
        this.desktop = desktop;
        this.source = source;
        Title = $"{name} · {source.Client} → {Thumbnail.Output} · 仅预览";
        Width = 640;
        Height = 360;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Black;
        monitor.Tick += (_, _) => CheckSource();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            if (hwnd != 0 && WindowState == WindowState.Normal && !SetClientSize(center: false))
                Stop("移动后无法保持精确的输出尺寸。");
        }, DispatcherPriority.Loaded);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        hwnd = new WindowInteropHelper(this).Handle;
    }

    public bool Start()
    {
        // Keep the first resize on the source display, using physical coordinates.
        new WindowInteropHelper(this).EnsureHandle();
        if (!CheckSource()) return false;
        if (!SetClientSize(center: true))
        {
            Stop("无法创建精确的 2880 × 1620 客户区。");
            return false;
        }
        thumbnail = Thumbnail.Start(hwnd, source.Key.Handle, Thumbnail.Output);
        if (thumbnail == null)
        {
            Stop("Windows 无法预览这个窗口。");
            return false;
        }
        Show();
        if (!SetClientSize(center: false))
        {
            Stop("无法保持精确的输出尺寸。");
            return false;
        }
        monitor.Start();
        return true;
    }

    bool CheckSource()
    {
        if (desktop.Read(source.Key.Handle) is { Minimized: false } live &&
            live.Key == source.Key && live.Client == source.Client) return true;
        Stop("源窗口已关闭、最小化或改变尺寸。");
        return false;
    }

    bool SetClientSize(bool center)
    {
        if (center && !SetWindowPos(hwnd, 0, source.Work.X + 16, source.Work.Y + 16,
            0, 0, 0x0015)) return false; // NOSIZE | NOZORDER | NOACTIVATE
        if (!GetWindowRect(hwnd, out var frame) || !GetClientRect(hwnd, out var client)) return false;
        var size = Thumbnail.Output;
        int width = size.Width + frame.Width - client.Width;
        int height = size.Height + frame.Height - client.Height;
        int x = center ? source.Work.X + Math.Max(0, (source.Work.Width - width) / 2) : frame.Left;
        int y = center ? source.Work.Y + Math.Max(0, (source.Work.Height - height) / 2) : frame.Top;
        return SetWindowPos(hwnd, 0, x, y, width, height, 0x0014) &&
            GetClientRect(hwnd, out client) && client.Width == size.Width && client.Height == size.Height;
    }

    void Stop(string reason)
    {
        EndReason = reason;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        monitor.Stop();
        thumbnail?.Dispose();
        hwnd = 0;
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}
