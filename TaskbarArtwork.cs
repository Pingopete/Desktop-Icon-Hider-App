using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class TaskbarArtwork
{
    private static int capturing;

    internal static Task<ArtworkTile?> CaptureAsync(nint window, Size size, ArtworkTile? opaqueReference) => Task.Run(() =>
    {
        // PrintWindow is synchronous. Let the old rendering path continue
        // if Explorer is busy, and never queue a second capture behind it.
        if (Interlocked.Exchange(ref capturing, 1) != 0)
            return null;
        try
        {
            if (opaqueReference is null)
                return NativeOpacity(window) == 255 && Capture(window, size) is { } full && NativeOpacity(window) == 255
                    ? full : null;

            // WM_PRINT may provide the underlying artwork while the native
            // window is dimmed. Accept it only if it still looks undimmed.
            foreach (uint flags in new uint[] { 0, 2 })
            {
                if (Capture(window, size, flags) is { } frame && SameBackground(opaqueReference, frame))
                    return frame;
            }
            return null;
        }
        finally { Volatile.Write(ref capturing, 0); }
    });

    private static byte NativeOpacity(nint window) =>
        Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) && (flags & 2) != 0
            ? alpha : (byte)255;

    internal static bool SameBackground(ArtworkTile prior, ArtworkTile next)
    {
        int samples = 0, matches = 0;
        for (int y = 0; y < prior.Size.Height; y += 5)
        {
            int offset = y * prior.Size.Width;
            for (int x = 0; x < prior.Size.Width; x += 7)
            {
                samples++;
                if (prior.Pixels[offset + x] == next.Pixels[offset + x])
                    matches++;
            }
        }
        return matches * 10 >= samples * 9;
    }

    internal static ArtworkTile? Capture(nint window, Size size, uint flags = 2)
    {
        if (!Native.TryGetWindowBounds(window, out Rectangle bounds) || bounds.Size != size ||
            size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 4_000_000)
            return null;
        nint dc = ArtworkBitmap.CreateCompatibleDC(0);
        if (dc == 0)
            return null;
        nint bitmap = 0, previous = 0;
        try
        {
            bitmap = ArtworkBitmap.CreateDIBSection(dc, ArtworkBitmap.BitmapInfo.For(size), 0, out nint data, 0, 0);
            if (bitmap == 0 || data == 0)
                return null;
            previous = ArtworkBitmap.SelectObject(dc, bitmap);
            if (previous is 0 or -1)
                return null;
            int[] pixels = new int[size.Width * size.Height];
            const int unpainted = 0x01ff00ff;
            Array.Fill(pixels, unpainted);
            Marshal.Copy(pixels, 0, data, pixels.Length);
            if (!PrintWindow(window, dc, flags))
                return null;
            Marshal.Copy(data, pixels, 0, pixels.Length);
            // Some implementations return an unpainted or uniformly painted
            // bitmap. The native fade remains usable when the capture fails.
            if (Array.IndexOf(pixels, unpainted) >= 0 || !HasArtwork(pixels))
                return null;
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] |= unchecked((int)0xff000000);
            return new(size, pixels);
        }
        finally
        {
            if (previous is not 0 and not -1)
                ArtworkBitmap.SelectObject(dc, previous);
            if (bitmap != 0)
                ArtworkBitmap.DeleteObject(bitmap);
            ArtworkBitmap.DeleteDC(dc);
        }
    }

    private static bool HasArtwork(int[] pixels)
    {
        var colors = new HashSet<int>();
        foreach (int pixel in pixels)
        {
            colors.Add(pixel & 0x00ffffff);
            if (colors.Count >= 32)
                return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
}

internal sealed class TaskbarArtworkCache(TaskbarSnapshot original) : IDisposable
{
    private ArtworkSurface? surface;
    private Task<ArtworkTile?>? pending;
    private ArtworkTile? current;
    private ArtworkTile? opaqueReference;
    private ArtworkTile? dimmedCandidate;
    private bool capturingOpaque;
    private long nextCapture, nextPlacement;
    private bool placed, unavailable;
    internal bool HasArtwork => current is not null && !unavailable;
    internal bool Matches(TaskbarSnapshot snapshot) => snapshot.Window == original.Window && snapshot.Dock == original.Dock;

    internal void Warm(long now, bool nativeIsOpaque, bool refreshWhileDimmed = false)
    {
        if (unavailable)
            return;
        surface ??= ArtworkSurface.TryCreate(original.Dock);
        if (surface is null)
        {
            unavailable = true;
            return;
        }
        if (pending is { IsCompleted: true } read)
        {
            if (read.IsCompletedSuccessfully && read.Result is { } next)
            {
                bool matchesCurrent = current is not null && current.Pixels.AsSpan().SequenceEqual(next.Pixels);
                // A dimmed or retracting native window can return a transient
                // frame. A single capture must never replace good artwork.
                if (capturingOpaque || matchesCurrent || dimmedCandidate is { } candidate &&
                    candidate.Pixels.AsSpan().SequenceEqual(next.Pixels))
                {
                    if (!matchesCurrent)
                        current = next;
                    if (capturingOpaque)
                        opaqueReference = current;
                    dimmedCandidate = null;
                }
                else
                {
                    dimmedCandidate = next;
                }
            }
            else
            {
                dimmedCandidate = null;
                if (!capturingOpaque)
                    nextCapture = now + 15000;
            }
            _ = read.Exception;
            pending = null;
        }
        if ((nativeIsOpaque || refreshWhileDimmed && opaqueReference is not null) && pending is null && now >= nextCapture)
        {
            nextCapture = now + (current is null ? 500 : dimmedCandidate is not null ? 300 : 5000);
            capturingOpaque = nativeIsOpaque;
            pending = TaskbarArtwork.CaptureAsync(original.Window.Hwnd, original.Dock.Size, nativeIsOpaque ? null : opaqueReference);
        }
    }

    internal bool Present(ReadOnlySpan<byte> opacity, long now)
    {
        if (!HasArtwork || surface is null || current is null)
            return false;

        // The live desktop is already under this window. DWM blends the
        // translucent Explorer artwork over it, including on an HDR output.
        // No copy of the wallpaper or foreground window is involved.
        if (!surface.DrawStrip(current, opacity))
            return Fail();

        if (!placed || now >= nextPlacement)
        {
            nint bar = original.Window.Hwnd;
            nint anchor = Native.GetWindow(bar, Native.GwPrevious);
            if (anchor != surface.Window.Handle)
            {
                bool topmost = (Native.GetWindowLong(bar, -20) & Native.WsExTopmost) != 0;
                if (anchor == 0 && topmost)
                    anchor = -1; // HWND_TOPMOST
                if (!surface.Window.PlaceAfter(anchor) || Native.GetWindow(bar, Native.GwPrevious) != surface.Window.Handle)
                    return Fail();
            }
            nextPlacement = now + 125;
            placed = true;
        }
        return true;
    }

    internal void Hide()
    {
        if (placed)
            surface?.Window.Hide();
        placed = false;
    }

    private bool Fail()
    {
        unavailable = true;
        Dispose();
        return false;
    }

    public void Dispose()
    {
        placed = false;
        surface?.Dispose();
        surface = null;
    }
}
