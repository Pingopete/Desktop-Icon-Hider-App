using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Shows parts of the window with the live wallpaper in one of ours, at the same place on the
// screen. Windows composes them itself, so they take no video memory and are never a frame late.
internal sealed class WallpaperView(nint window, Rectangle bounds) : IDisposable
{
    private readonly Dictionary<Rectangle, nint> parts = [];
    private readonly Stack<nint> spare = []; // hidden. Moving one is much quicker than a new one.
    private nint source;
    private Point origin;

    internal (nint Window, Point Location) Shown => (source, origin);

    internal bool Show(HashSet<Rectangle> tiles)
    {
        foreach (Rectangle tile in tiles)
        {
            if (parts.ContainsKey(tile))
                continue;
            nint part = spare.TryPop(out nint old) && Place(old, tile) ? old : Register(tile);
            if (part == 0)
                return false;
            parts.Add(tile, part);
        }
        foreach (Rectangle gone in parts.Keys.Where(tile => !tiles.Contains(tile)).ToArray())
        {
            DwmUpdateThumbnailProperties(parts[gone], new Properties { Flags = 8 });
            spare.Push(parts[gone]);
            parts.Remove(gone);
        }
        return true;
    }

    // The parts of the old window stay until those of the new one are there.
    internal bool Follow(nint wallpaper, Point location)
    {
        (nint oldSource, Point oldOrigin) = (source, origin);
        (source, origin) = (wallpaper, location);
        var next = new Dictionary<Rectangle, nint>();
        foreach (Rectangle tile in parts.Keys)
        {
            nint part = Register(tile);
            if (part == 0)
            {
                foreach (nint made in next.Values)
                    DwmUnregisterThumbnail(made);
                (source, origin) = (oldSource, oldOrigin);
                return false;
            }
            next.Add(tile, part);
        }
        Dispose();
        foreach (var (tile, part) in next)
            parts.Add(tile, part);
        return true;
    }

    // Windows forgets every view when its compositor restarts.
    internal bool Lost => parts.Count != 0 && DwmQueryThumbnailSourceSize(parts.Values.First(), out _) < 0;

    private nint Register(Rectangle tile)
    {
        if (DwmRegisterThumbnail(window, source, out nint part) < 0)
            return 0;
        return Place(part, tile) ? part : 0;
    }

    private bool Place(nint part, Rectangle tile)
    {
        var properties = new Properties
        {
            Flags = 0x1F, // all of them
            Destination = Native.Rect.From(tile with { X = tile.X - bounds.X, Y = tile.Y - bounds.Y }),
            Source = Native.Rect.From(tile with { X = tile.X - origin.X, Y = tile.Y - origin.Y }),
            Opacity = 255,
            Visible = 1
        };
        if (DwmUpdateThumbnailProperties(part, in properties) >= 0)
            return true;
        DwmUnregisterThumbnail(part);
        return false;
    }

    public void Dispose()
    {
        foreach (nint part in parts.Values)
            DwmUnregisterThumbnail(part);
        parts.Clear();
        while (spare.TryPop(out nint part))
            DwmUnregisterThumbnail(part);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Properties
    {
        internal int Flags;
        internal Native.Rect Destination, Source;
        internal byte Opacity;
        internal int Visible, ClientAreaOnly;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(nint thumbnail, in Properties properties);
    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out Size size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(nint thumbnail);
}
