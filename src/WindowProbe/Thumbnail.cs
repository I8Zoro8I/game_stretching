using System.Runtime.InteropServices;

namespace WindowProbe;

public sealed class Thumbnail : IDisposable
{
    public static Pixels Output => new(2880, 1620);
    public static bool Supports(Pixels source) => source == new Pixels(2560, 1440) ||
        source == new Pixels(3840, 2160);

    nint handle;
    Thumbnail(nint handle) => this.handle = handle;

    public static Thumbnail? Start(nint destination, nint source, Pixels output)
    {
        if (DwmRegisterThumbnail(destination, source, out var handle) != 0) return null;
        var instance = new Thumbnail(handle);
        if (instance.Resize(output)) return instance;
        instance.Dispose();
        return null;
    }

    public bool Resize(Pixels output)
    {
        if (handle == 0 || !output.Valid) return false;
        var properties = new Properties
        {
            Flags = 1 | 4 | 8 | 16,
            Destination = new Rect(0, 0, output.Width, output.Height),
            Opacity = 255, Visible = 1, ClientOnly = 1
        };
        return DwmUpdateThumbnailProperties(handle, ref properties) == 0;
    }

    public void Dispose()
    {
        if (handle == 0) return;
        DwmUnregisterThumbnail(handle);
        handle = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Rect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    struct Properties
    {
        public uint Flags;
        public Rect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref Properties properties);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(nint thumbnail);
}
