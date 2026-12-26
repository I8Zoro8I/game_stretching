using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WindowProbe;

namespace GameStretching;

/// <summary>Only the output HWND is sized. The source is a read-only DWM relationship.</summary>
public sealed class PreviewWindow : Window
{
    readonly WindowsDesktop desktop;
    WindowInfo source;
    readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromMilliseconds(500) };
    Thumbnail? thumbnail;
    nint hwnd;
    bool applying, ending;
    Pixels lockedFrame;
    public Pixels Actual { get; private set; }
    public bool Bordered { get; private set; }
    public bool Free { get; private set; }
    public Identity SourceKey => source.Key;
    public string? EndReason { get; private set; }
    public event Action? Updated;

    public static Pixels Available(WindowInfo source, bool bordered, bool free)
    {
        if (!bordered) return source.Work.Size;
        var rect = new Rect();
        uint style = free ? 0x00CF0000u : 0x00CA0000u;
        if (!AdjustWindowRectExForDpi(ref rect, style, false, 0, source.Dpi)) return source.WorkClient;
        return new(source.Work.Width - rect.Width, source.Work.Height - rect.Height);
    }

    public PreviewWindow(WindowsDesktop desktop, WindowInfo source)
    {
        this.desktop = desktop;
        this.source = source;
        Title = "窗口拉伸";
        Width = 640;
        Height = 360;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Black;
        var surface = new Grid { Background = Brushes.Transparent };
        Content = surface;
        surface.MouseLeftButtonDown += (_, e) =>
        {
            if (!Bordered && e.LeftButton == MouseButtonState.Pressed) DragMove();
        };
        surface.MouseRightButtonUp += (_, _) => OpenMenu(surface);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        monitor.Tick += (_, _) =>
        {
            if (!SourceReady()) Stop("源窗口已关闭、最小化或重建，已停止拉伸。");
        };
        DpiChanged += (_, _) =>
        {
            if (applying || Free || !Actual.Valid) return;
            var keep = Actual;
            Dispatcher.InvokeAsync(() =>
            {
                if (!ending && !Free && WindowState == WindowState.Normal)
                    TryChange(() => Place(keep, null));
            }, DispatcherPriority.Loaded);
        };
    }

    void OpenMenu(FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        void Add(string text, Action action, bool selected = false)
        {
            var item = new MenuItem { Header = text, IsChecked = selected };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("带边框窗口", () => SetModes(true, Free), Bordered);
        Add("无边框窗口", () => SetModes(false, Free), !Bordered);
        menu.Items.Add(new Separator());
        Add("固定分辨率", () => SetModes(Bordered, false), !Free);
        Add("可自由拉伸", () => SetModes(Bordered, true), Free);
        menu.Items.Add(new Separator());
        Add("结束拉伸    Esc", Close);
        menu.IsOpen = true;
    }

    bool SourceReady()
    {
        if (desktop.Read(source.Key.Handle) is not { Minimized: false, Client.Valid: true } now ||
            now.Key != source.Key) return false;
        source = now;
        return true;
    }

    public void Present(Pixels size, bool bordered, bool free, Position position)
    {
        TryChange(() =>
        {
            if (!SourceReady()) throw new InvalidOperationException("请还原源窗口或重新选择。");
            Place(size, position, bordered, free);
            if (thumbnail == null)
            {
                thumbnail = Thumbnail.Start(hwnd, SourceKey.Handle, Actual)
                    ?? throw new InvalidOperationException("Windows 无法显示该源窗口，请检查窗口状态。");
                monitor.Start();
            }
            BringForward();
        });
    }

    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void SetModes(bool bordered, bool free)
    {
        if (bordered == Bordered && free == Free) return;
        TryChange(() => Place(Actual, null, bordered, free));
    }

    void TryChange(Action action)
    {
        if (ending) return;
        try { action(); }
        catch (InvalidOperationException e) { Stop(e.Message); }
    }

    // Frame differences are measured after changing the style, in physical pixels.
    // No dependency on WPF's logical units or the source application's DPI awareness.
    void Place(Pixels size, Position? position, bool? bordered = null, bool? free = null)
    {
        if (!size.Valid) throw new InvalidOperationException("输出尺寸无效。");
        applying = true;
        try
        {
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            Bordered = bordered ?? Bordered;
            Free = free ?? Free;
            WindowStyle = Bordered ? WindowStyle.SingleBorderWindow : WindowStyle.None;
            ResizeMode = Free ? ResizeMode.CanResize : ResizeMode.CanMinimize;
            if (hwnd == 0)
            {
                hwnd = new WindowInteropHelper(this).EnsureHandle();
                HwndSource.FromHwnd(hwnd)!.AddHook(HandleMessage);
            }
            const uint noActivate = 0x0014; // SWP_NOZORDER | SWP_NOACTIVATE
            var work = source.Work;
            int corner = Bordered ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 33, ref corner, 4); // optional on Windows 11
            bool keepOrigin = IsVisible && position is null or Position.Keep;
            const uint noSize = 1, noMove = 2, frameChanged = 0x20;
            if (!SetWindowPos(hwnd, 0, work.X + 16, work.Y + 16, 0, 0,
                    noActivate | noSize | frameChanged | (IsVisible ? noMove : 0)))
                throw new InvalidOperationException("无法设置输出窗样式。");
            if (!IsVisible) Show();

            // A move across displays can change the frame. Re-measure once after the move.
            for (int pass = 0; pass < 2; pass++)
            {
                if (!GetWindowRect(hwnd, out var frame) || !GetClientRect(hwnd, out var client)) break;
                int width = size.Width + frame.Width - client.Width;
                int height = size.Height + frame.Height - client.Height;
                if (!(new Pixels(width, height)).Valid) break;
                int dx = Math.Max(0, work.Width - width), dy = Math.Max(0, work.Height - height);
                int x = position switch
                {
                    Position.Left => work.X,
                    Position.Center => work.X + dx / 2,
                    Position.Right => work.X + dx,
                    Position.Keep when keepOrigin => frame.Left,
                    Position.Keep => Math.Clamp(frame.Left, work.X, work.X + dx),
                    _ => frame.Left
                };
                int y = position switch
                {
                    null => frame.Top,
                    Position.Keep when keepOrigin => frame.Top,
                    Position.Keep => Math.Clamp(frame.Top, work.Y, work.Y + dy),
                    _ => work.Y + dy / 2
                };
                if (!SetWindowPos(hwnd, 0, x, y, width, height, noActivate)) break;
                if (GetClientRect(hwnd, out client) && client.Size == size &&
                    GetWindowRect(hwnd, out var measured))
                {
                    lockedFrame = measured.Size;
                    UpdateSurface(size);
                    return;
                }
            }
            throw new InvalidOperationException($"无法保持 {size} px，请改用其他尺寸或无边框窗口。");
        }
        finally { applying = false; }
    }

    void UpdateSurface(Pixels size)
    {
        if (thumbnail != null && size != Actual && !thumbnail.Resize(size))
            throw new InvalidOperationException("无法更新实时画面，已停止拉伸。");
        Actual = size;
        Title = $"{size} px   ·   {(Free ? "可自由拉伸" : "固定分辨率")}   ·   右键切换模式  /  Esc 结束";
        Updated?.Invoke();
    }

    nint HandleMessage(nint handle, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (ending) return 0;
        switch (msg)
        {
            case 0x0083 when !Bordered: // WM_NCCALCSIZE: keep the entire popup drawable.
                handled = true;
                return 0;
            case 0x0084 when !Bordered: // WM_NCHITTEST
                handled = true;
                if (!Free || !GetWindowRect(handle, out var rect) || WindowState != WindowState.Normal) return 1;
                int x = (short)(long)lParam - rect.Left, y = (short)((long)lParam >> 16) - rect.Top;
                int edge = (int)Math.Ceiling(7 * VisualTreeHelper.GetDpi(this).DpiScaleX);
                bool left = x < edge, right = x >= rect.Width - edge;
                if (y < edge) return left ? 13 : right ? 14 : 12;
                if (y >= rect.Height - edge) return left ? 16 : right ? 17 : 15;
                return left ? 10 : right ? 11 : 1;
            case 0x0024: // WM_GETMINMAXINFO: system tracking defaults can truncate 4K.
                var limits = Marshal.PtrToStructure<MinMax>(lParam);
                limits.MaxTrack = new(32767, 32767);
                if (!Free && !applying && lockedFrame.Valid)
                    limits.MinTrack = limits.MaxTrack = new(lockedFrame.Width, lockedFrame.Height);
                Marshal.StructureToPtr(limits, lParam, false);
                handled = true;
                break;
            case 0x0046 when !Free && !applying && lockedFrame.Valid: // WM_WINDOWPOSCHANGING
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                if ((pos.Flags & 1) == 0 && pos.Width > 0 && pos.Height > 0 && !IsIconic(handle))
                {
                    pos.Width = lockedFrame.Width;
                    pos.Height = lockedFrame.Height;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
                break;
            case 0x0005 when !applying && wParam != 1: // WM_SIZE
                if (GetClientRect(handle, out var area) && area.Size.Valid && area.Size != Actual)
                {
                    try { UpdateSurface(area.Size); }
                    catch (InvalidOperationException e) { Dispatcher.InvokeAsync(() => Stop(e.Message)); }
                }
                break;
        }
        return 0;
    }

    void Stop(string reason)
    {
        if (ending) return;
        EndReason = reason;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        ending = true;
        monitor.Stop();
        thumbnail?.Dispose();
        hwnd = 0;
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    struct MinMax { public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowPos { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly Pixels Size => new(Width, Height);
    }

    [DllImport("user32.dll")] static extern bool AdjustWindowRectExForDpi(ref Rect rect, uint style, bool menu, uint exStyle, uint dpi);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int data, int length);
}
