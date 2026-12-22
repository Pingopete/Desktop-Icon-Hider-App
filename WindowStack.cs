using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class WindowStack
{
    private const uint Quiet = Native.SwpNoActivate | 0x0200 | 0x0400; // NOOWNERZORDER | NOSENDCHANGING
    internal const uint Async = 0x4000;

    internal static bool Topmost(nint window) => (Native.GetWindowLong(window, -20) & Native.WsExTopmost) != 0;

    internal static bool IsAbove(nint upper, nint lower)
    {
        int guard = 0;
        for (nint w = Native.GetWindow(upper, Native.GwNext); w != 0 && guard++ < 4000; w = Native.GetWindow(w, Native.GwNext))
            if (w == lower)
                return true;
        return false;
    }

    // Top to bottom, taken in one call, so windows that move meanwhile cannot end it early.
    internal static List<nint> Snapshot()
    {
        var all = new List<nint>(512);
        EnumWindows((w, _) => { all.Add(w); return true; }, 0);
        return all;
    }

    internal static void Raise(nint bar) =>
        Native.SetWindowPos(bar, -1, 0, 0, 0, 0, Quiet | Async | Native.SwpNoMove | Native.SwpNoSize);

    internal static bool Covers(nint bar, nint strip, Rectangle dock)
    {
        if (!Native.TryGetVisibleFrame(strip, out Rectangle frame) || frame != dock)
            return false;
        int guard = 0;
        for (nint w = Native.GetWindow(bar, Native.GwPrevious); w != 0 && guard++ < 128; w = Native.GetWindow(w, Native.GwPrevious))
        {
            if (w == strip)
                return true;
            if (Native.TryGetVisibleFrame(w, out Rectangle other) && other.IntersectsWith(dock))
                return false;
        }
        return false;
    }

    // The window that keeps the user from seeing the strip in place of the transparent bar, or 0.
    // The strip does not have to be the one in front: around Start and thumbnail previews Explorer lifts
    // the bar to a band no app can enter, and walking up from the strip does not even meet it there.
    // A tooltip or preview over a part of the dock is fine too.
    internal static nint Obstruction(nint bar, nint strip, Rectangle dock)
    {
        if (!Native.TryGetVisibleFrame(strip, out Rectangle frame) || frame != dock)
            return strip;
        nint lower = IsAbove(bar, strip) ? strip : bar, upper = lower == bar ? strip : bar;
        int guard = 0;
        for (nint w = Native.GetWindow(lower, Native.GwPrevious); w != 0 && w != upper && guard++ < 4000; w = Native.GetWindow(w, Native.GwPrevious))
            if (Native.TryGetVisibleFrame(w, out Rectangle other) && other.IntersectsWith(dock) &&
                Rectangle.Intersect(other, dock).Width * 2 >= dock.Width)
                return w;
        return 0;
    }

    internal static bool EnsureCovers(nint bar, nint strip, Rectangle dock)
    {
        if (Covers(bar, strip, dock))
            return true;
        bool top = Topmost(bar);
        nint anchor = Native.GetWindow(bar, Native.GwPrevious);
        if (anchor == strip)
            anchor = Native.GetWindow(strip, Native.GwPrevious);
        if (anchor == 0 || Topmost(anchor) != top)
            anchor = top ? -1 : 0;
        if (Native.IsIconic(strip))
            Native.ShowWindow(strip, 4);
        bool Place(nint after) =>
            Native.SetWindowPos(strip, after, dock.X, dock.Y, dock.Width, dock.Height, Quiet | Native.SwpShowWindow);
        // Windows refuses a place next to a window that has just closed or is of a higher band.
        nint front = top ? -1 : 0;
        return (Place(anchor) || anchor != front && Place(front)) && Covers(bar, strip, dock);
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(Native.EnumWindow callback, nint parameter);
}
