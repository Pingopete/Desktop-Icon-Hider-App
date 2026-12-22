using System.Runtime.InteropServices;

namespace DesktopIconHider;

// What Explorer has painted into its bar right now, such as a hover highlight.
// The pixels come from the window's own surface, so Explorer is never asked and
// cannot be waited for. A translucent bar has its alpha there. What Windows
// blends below it is taken from a complete picture, which costs far more.
// Only one thread may use an instance at a time.
internal sealed unsafe class TaskbarPaint : IDisposable
{
    // Not premultiplied, so it cannot be mistaken for something Explorer paints.
    internal const int Unpainted = 0x01ff00ff;

    private readonly nint window;
    private readonly Rectangle dock;
    private readonly int[] painted, backdrop;
    private nint dc, bitmap, originalBitmap, bits;
    private bool large;

    // The finished picture. Sample reports which of its columns are new.
    internal int[] Picture { get; }
    internal bool Ready { get; private set; }

    private TaskbarPaint(nint window, Rectangle dock)
    {
        (this.window, this.dock) = (window, dock);
        int length = dock.Width * dock.Height;
        painted = new int[length];
        backdrop = new int[length];
        Picture = new int[length];
    }

    internal static TaskbarPaint? TryCreate(nint window, Rectangle dock)
    {
        if (dock.Width <= 0 || dock.Height <= 0 || (long)dock.Width * dock.Height > 4_000_000)
            return null;
        var paint = new TaskbarPaint(window, dock);
        paint.dc = ArtworkBitmap.CreateCompatibleDC(0);
        if (paint.dc != 0)
            paint.bitmap = ArtworkBitmap.CreateDIBSection(paint.dc, ArtworkBitmap.BitmapInfo.For(dock.Size), 0, out paint.bits, 0, 0);
        if (paint.bitmap != 0 && paint.bits != 0)
            paint.originalBitmap = ArtworkBitmap.SelectObject(paint.dc, paint.bitmap);
        if (paint.originalBitmap is not 0 and not -1)
            return paint;
        paint.Dispose();
        return null;
    }

    private Span<int> Surface => new((void*)bits, painted.Length);

    // False while the bar slides or is cut off by the edge of the display.
    private bool Read()
    {
        if (!Native.TryGetWindowBounds(window, out Rectangle bounds) || bounds != dock)
            return false;
        nint source = GetDCEx(window, 0, 0x1 | 0x2); // the whole window with its children
        if (source == 0)
            return false;
        try
        {
            Surface.Fill(Unpainted);
            if (!BitBlt(dc, 0, 0, dock.Width, dock.Height, source, 0, 0, 0x00CC0020) || !GdiFlush())
                return false;
        }
        finally { ReleaseDC(window, source); }
        return !Surface.Contains(Unpainted) && TaskbarArtwork.HasArtwork(Surface);
    }

    internal int[]? Copy() => Read() ? Surface.ToArray() : null;

    // Pixels that changed while the complete picture was taken are marked, so
    // that the next sample repairs them.
    internal static int[]? Stable(int[]? before, int[]? after)
    {
        if (before is null || after is null)
            return null;
        for (int i = 0; i < after.Length; i++)
            if (before[i] != after[i])
                after[i] = Unpainted;
        return after;
    }

    // Splits a complete picture into Explorer's paint and the backdrop below it.
    // Not ready if the two do not belong together.
    internal void Adopt(int[] complete, int[]? paint)
    {
        Ready = false;
        if (paint is null)
            return;
        int below = 0, wrong = 0;
        for (int i = 0; i < paint.Length; i++)
        {
            int pixel = paint[i], alpha = (int)((uint)pixel >> 24);
            if (pixel == 0) // most of the bar
            {
                backdrop[i] = below = complete[i];
                continue;
            }
            // Mostly opaque pixels say too little about it. The next one is close enough.
            if (pixel != Unpainted && alpha < 128)
                below = Below(complete[i], pixel, 255 - alpha);
            backdrop[i] = below;
            if (pixel != Unpainted && !Close(Blend(pixel, below), complete[i], 4))
                wrong++;
        }
        paint.CopyTo(painted, 0);
        complete.CopyTo(Picture, 0);
        large = false;
        Ready = wrong * 100 <= paint.Length;
    }

    // Whether a complete picture shows only this paint over the backdrop we have.
    internal bool Explains(int[] complete, int[]? paint)
    {
        if (!Ready || paint is null)
            return false;
        int wrong = 0;
        for (int i = 0; i < paint.Length; i++)
        {
            int expected = paint[i] == 0 ? backdrop[i] : Blend(paint[i], backdrop[i]);
            if (expected != complete[i] && paint[i] != Unpainted && !Close(expected, complete[i], 2))
                wrong++;
        }
        // Rounding only. Anything more may be content that is not in the bar's own surface.
        return wrong <= 16;
    }

    // Updates the picture. False if nothing new can be shown yet.
    internal bool Sample(out int left, out int right)
    {
        (left, right) = (dock.Width, 0);
        if (!Ready || !Read())
            return false;
        Span<int> now = Surface;
        int changes = 0;
        for (int y = 0; y < dock.Height; y++)
        {
            int start = y * dock.Width;
            Span<int> row = now.Slice(start, dock.Width), prior = painted.AsSpan(start, dock.Width);
            int first = row.CommonPrefixLength(prior);
            if (first == row.Length)
                continue;
            int last = row.Length;
            while (row[last - 1] == prior[last - 1])
                last--;
            for (int x = first; x < last; x++)
                if (row[x] != prior[x])
                    changes++;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
        }
        // A highlight moving between two buttons is shown at once. If much more
        // changes, the first picture may be half painted, so take the next one.
        bool confirm = changes > 5 * dock.Height * dock.Height && !large;
        large = confirm;
        if (changes == 0 || confirm)
            return false;
        for (int y = 0; y < dock.Height; y++)
            for (int i = y * dock.Width + left, end = y * dock.Width + right; i < end; i++)
                if (now[i] != painted[i])
                {
                    painted[i] = now[i];
                    Picture[i] = Blend(now[i], backdrop[i]);
                }
        return true;
    }

    // Windows adds the paint to the attenuated backdrop. GDI text has no alpha, so a sum can exceed white.
    private static int Blend(int paint, int below)
    {
        int alpha = (int)((uint)paint >> 24);
        if (alpha == 255)
            return paint;
        int under = ArtworkBitmap.ScalePixel(below, (byte)(255 - alpha)), result = unchecked((int)0xff000000);
        for (int shift = 0; shift < 24; shift += 8)
            result |= Math.Min(255, (paint >> shift & 255) + (under >> shift & 255)) << shift;
        return result;
    }

    private static int Below(int complete, int paint, int weight)
    {
        int result = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            int part = (complete >> shift & 255) - (paint >> shift & 255);
            result |= Math.Clamp((part * 255 + weight / 2) / weight, 0, 255) << shift;
        }
        return result;
    }

    private static bool Close(int a, int b, int limit)
    {
        for (int shift = 0; shift < 24; shift += 8)
            if (Math.Abs((a >> shift & 255) - (b >> shift & 255)) > limit)
                return false;
        return true;
    }

    public void Dispose()
    {
        if (originalBitmap is not 0 and not -1)
            ArtworkBitmap.SelectObject(dc, originalBitmap);
        if (bitmap != 0)
            ArtworkBitmap.DeleteObject(bitmap);
        if (dc != 0)
            ArtworkBitmap.DeleteDC(dc);
        dc = bitmap = originalBitmap = 0;
    }

    [DllImport("user32.dll")] private static extern nint GetDCEx(nint window, nint region, uint flags);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint target, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
