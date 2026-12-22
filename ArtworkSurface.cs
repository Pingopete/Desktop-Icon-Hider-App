using System.Runtime.InteropServices;

namespace DesktopIconHider;

// One input-transparent layered window holds the cached artwork. Only changed
// pixels are submitted. The live wallpaper and native icons remain separate.
internal sealed unsafe class ArtworkSurface : IDisposable
{
    internal readonly record struct Frame(ArtworkTile Tile, byte Opacity, ArtworkTile? Plate = null);
    private readonly Dictionary<Rectangle, Frame> shown = [];
    private readonly Rectangle bounds;
    private ArtworkTile? stripTile;
    private float[] stripOpacity = [];
    private readonly uint[] stripScale;
    private readonly float[] stripFade;
    private bool hdr;
    private nint dc, bitmap, originalBitmap, pixels;
    internal IconCover Window { get; }

    private ArtworkSurface(Rectangle bounds)
    {
        this.bounds = bounds;
        stripScale = new uint[bounds.Width];
        stripFade = new float[bounds.Width];
        Window = new IconCover(bounds, Color.Empty);
    }

    internal static ArtworkSurface? TryCreate(Rectangle bounds)
    {
        if (bounds.IsEmpty || (long)bounds.Width * bounds.Height > 24_000_000)
            return null;
        var surface = new ArtworkSurface(bounds);
        try
        {
            surface.dc = ArtworkBitmap.CreateCompatibleDC(0);
            if (surface.dc == 0)
                return null;
            surface.bitmap = ArtworkBitmap.CreateDIBSection(surface.dc, ArtworkBitmap.BitmapInfo.For(bounds.Size), 0,
                out surface.pixels, 0, 0);
            if (surface.bitmap == 0 || surface.pixels == 0)
                return null;
            surface.originalBitmap = ArtworkBitmap.SelectObject(surface.dc, surface.bitmap);
            if (surface.originalBitmap is 0 or -1)
                return null;
            new Span<int>((void*)surface.pixels, bounds.Width * bounds.Height).Clear();
            if (!surface.Present(new Rectangle(Point.Empty, bounds.Size)))
                return null;
            var ready = surface;
            surface = null!;
            return ready;
        }
        finally { surface?.Dispose(); }
    }

    internal IReadOnlyDictionary<Rectangle, Frame> Shown => shown;

    // The same opacity needs other pixels once HDR is turned on or off.
    private bool BlendChanged()
    {
        bool before = hdr;
        return (hdr = HdrBlend.Active) != before;
    }

    internal bool Draw(IReadOnlyDictionary<Rectangle, Frame> next)
    {
        bool changed = BlendChanged();
        Rectangle dirty = Rectangle.Empty;
        void Include(Rectangle area) => dirty = dirty.IsEmpty ? area : Rectangle.Union(dirty, area);
        foreach (var (area, prior) in shown)
            if (changed || !next.TryGetValue(area, out Frame frame) || frame != prior)
                Include(area);
        foreach (var (area, frame) in next)
            if (!shown.TryGetValue(area, out Frame prior) || frame != prior)
                Include(area);
        if (dirty.IsEmpty)
            return true;

        var buffer = new Span<int>((void*)pixels, bounds.Width * bounds.Height);
        dirty = Rectangle.Intersect(dirty, bounds);
        dirty.Offset(-bounds.X, -bounds.Y);
        for (int y = dirty.Top; y < dirty.Bottom; y++)
            buffer.Slice(y * bounds.Width + dirty.X, dirty.Width).Clear();
        foreach (var (area, frame) in next)
        {
            var relative = area;
            relative.Offset(-bounds.X, -bounds.Y);
            Rectangle intersection = Rectangle.Intersect(dirty, relative);
            if (intersection.Width <= 0 || intersection.Height <= 0)
                continue;
            for (int y = intersection.Top; y < intersection.Bottom; y++)
            {
                int from = (y - relative.Y) * relative.Width + intersection.X - relative.X;
                int to = y * bounds.Width + intersection.X;
                Span<int> row = buffer.Slice(to, intersection.Width);
                ReadOnlySpan<int> art = frame.Tile.Pixels.AsSpan(from, intersection.Width);
                float fade = hdr ? HdrBlend.Fade(frame.Opacity) : 0;
                ReadOnlySpan<int> plate = frame.Plate is null ? default : frame.Plate.Pixels.AsSpan(from, intersection.Width);
                for (int x = 0; x < row.Length; x++)
                {
                    // Blend first and scale the result, so the plate fades with its icon.
                    int pixel = plate.IsEmpty ? art[x] : ArtworkBitmap.Over(art[x], plate[x]);
                    if (pixel == 0)
                        continue; // already clear, or the title of the icon above
                    if (frame.Opacity != 255)
                        pixel = hdr ? ArtworkBitmap.ScalePixel(pixel, HdrBlend.Scale(pixel, fade),
                            ArtworkBitmap.Dither(intersection.X + x, y)) : ArtworkBitmap.ScalePixel(pixel, frame.Opacity);
                    // An unfolded title can reach into the icon below.
                    row[x] = row[x] == 0 ? pixel : ArtworkBitmap.Over(pixel, row[x]);
                }
            }
        }
        if (!Present(dirty))
            return false;
        shown.Clear();
        foreach (var (area, frame) in next)
            shown.Add(area, frame);
        return true;
    }

    // A dark bar has about 30 levels to fade through. Plain rounding makes them
    // bands of 13 to 46 columns, and in HDR each edge was measured as a jump of
    // up to 4 levels. Dithered, the average of any few pixels follows the curve.
    // The given columns of the tile changed since it was last drawn.
    internal bool DrawStrip(ArtworkTile tile, ReadOnlySpan<float> opacity, int changedLeft = 0, int changedRight = 0)
    {
        if (tile.Size != bounds.Size || (opacity.Length != 1 && opacity.Length != bounds.Width))
            return false;
        int left = 0, right = bounds.Width;
        if (!BlendChanged() && ReferenceEquals(tile, stripTile) && stripOpacity.Length == opacity.Length)
        {
            bool changed = changedLeft < changedRight;
            if (opacity.SequenceEqual(stripOpacity))
            {
                if (!changed)
                    return true;
                (left, right) = (changedLeft, changedRight);
            }
            else if (opacity.Length > 1)
            {
                while (opacity[left] == stripOpacity[left])
                    left++;
                while (opacity[right - 1] == stripOpacity[right - 1])
                    right--;
                if (changed)
                    (left, right) = (Math.Min(left, changedLeft), Math.Max(right, changedRight));
            }
        }
        bool whole = opacity.Length == 1;
        for (int x = left; x < right; x++)
        {
            stripScale[x] = (uint)Math.Round(opacity[whole ? 0 : x] * (16777216 / 255.0));
            stripFade[x] = HdrBlend.Fade(opacity[whole ? 0 : x]);
        }
        var buffer = new Span<int>((void*)pixels, tile.Pixels.Length);
        for (int y = 0; y < bounds.Height; y++)
        {
            int start = y * bounds.Width, last = 0, shade = 0;
            for (int x = left; x < right; x++)
            {
                int pixel = tile.Pixels[start + x];
                uint scale = stripScale[x];
                if (hdr && scale is not (0 or 1 << 24))
                {
                    if (pixel != last) // most of a bar is one color
                        shade = HdrBlend.Shade(last = pixel, 255);
                    scale = HdrBlend.Scale(255, shade, stripFade[x]);
                }
                buffer[start + x] = ArtworkBitmap.ScalePixel(pixel, scale, whole && !hdr ? 1u << 23 : ArtworkBitmap.Dither(x, y));
            }
        }
        // One complete strip per compositor update. In particular, submit
        // both the cleared trailing edge and the new leading edge together.
        if (!Present())
        {
            stripTile = null;
            return false;
        }
        stripTile = tile;
        if (stripOpacity.Length != opacity.Length)
            stripOpacity = new float[opacity.Length];
        opacity.CopyTo(stripOpacity);
        return true;
    }

    private bool Present(Rectangle? area = null)
    {
        Point destination = bounds.Location, source = Point.Empty;
        Size size = bounds.Size;
        Native.Rect dirty = Native.Rect.From(area.GetValueOrDefault());
        var blend = new BlendFunction { Alpha = 255, AlphaFormat = 1 };
        var info = new LayeredWindowInfo
        {
            Size = (uint)sizeof(LayeredWindowInfo),
            Destination = &destination,
            Dimensions = &size,
            SourceDc = dc,
            Source = &source,
            Blend = &blend,
            Flags = 2, // ULW_ALPHA
            Dirty = area.HasValue ? &dirty : null
        };
        return UpdateLayeredWindowIndirect(Window.Handle, in info);
    }

    public void Dispose()
    {
        Window.Dispose();
        if (originalBitmap is not 0 and not -1)
            ArtworkBitmap.SelectObject(dc, originalBitmap);
        if (bitmap != 0)
            ArtworkBitmap.DeleteObject(bitmap);
        if (dc != 0)
            ArtworkBitmap.DeleteDC(dc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        internal byte Operation, Flags, Alpha, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayeredWindowInfo
    {
        internal uint Size;
        internal nint DestinationDc;
        internal Point* Destination;
        internal Size* Dimensions;
        internal nint SourceDc;
        internal Point* Source;
        internal uint ColorKey;
        internal BlendFunction* Blend;
        internal uint Flags;
        internal Native.Rect* Dirty;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindowIndirect(nint window, in LayeredWindowInfo info);
}
