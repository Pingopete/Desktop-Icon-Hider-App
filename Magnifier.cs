using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal sealed class Magnifier : IDisposable
{
    private bool initialized;
    private static readonly object gate = new();
    private static int clients;

    internal bool Initialize()
    {
        lock (gate)
        {
            if (initialized)
                return true;
            if (!Environment.Is64BitProcess || (clients == 0 && !MagInitialize()))
                return false;
            clients++;
            return initialized = true;
        }
    }

    internal static nint Create(nint host, Size size) =>
        CreateWindowEx(Native.WsExTransparent, "Magnifier", null, 0x50000000,
            0, 0, size.Width, size.Height, host, 0, GetModuleHandle(null), 0);

    internal static bool Filter(nint child, nint[] exclude) =>
        MagSetWindowFilterList(child, 0, exclude.Length, exclude);

    internal static bool SetSource(nint child, Rectangle bounds) =>
        MagSetWindowSource(child, Native.Rect.From(bounds));

    internal static bool Repaint(nint child) => InvalidateRect(child, 0, false);

    public void Dispose()
    {
        lock (gate)
        {
            if (!initialized)
                return;
            if (--clients == 0)
                MagUninitialize();
            initialized = false;
        }
    }

    [DllImport("magnification.dll")]
    private static extern bool MagInitialize();

    [DllImport("magnification.dll")]
    private static extern bool MagUninitialize();

    [DllImport("magnification.dll")]
    private static extern bool MagSetWindowSource(nint child, Native.Rect source);

    [DllImport("magnification.dll", SetLastError = true)]
    private static extern bool MagSetWindowFilterList(nint child, uint mode, int count, nint[] windows);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint ex, string type, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint handle, nint rect, bool erase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
}

