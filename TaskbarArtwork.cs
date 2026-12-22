using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class TaskbarArtwork
{
    private static int capturing;

    // Paint is what Explorer itself contributed to the picture, if that could be
    // read. Known pictures show nothing but that over the backdrop we already have.
    // Familiar ones have the background of the last accepted picture.
    internal sealed record Shot(ArtworkTile Tile, int[]? Paint, bool Known, bool Familiar);

    internal static Task<Shot?> CaptureAsync(nint window, Size size, bool opaque, ArtworkTile? reference, TaskbarPaint? paint) => Task.Run(() =>
    {
        // PrintWindow is synchronous. Let the old rendering path continue
        // if Explorer is busy, and never queue a second capture behind it.
        if (Interlocked.Exchange(ref capturing, 1) != 0)
            return null;
        try
        {
            int[]? before = paint?.Copy();
            if (opaque)
                return NativeOpacity(window) == 255 && Capture(window, size) is { } full && NativeOpacity(window) == 255
                    ? Finish(full, false) : null;

            // WM_PRINT may provide the underlying artwork while the native
            // window is dimmed or fully transparent. Accept it only if it still looks undimmed.
            // The first kind lacks the backdrop, and makes Explorer paint for nothing if we have its paint.
            byte opacity = NativeOpacity(window);
            foreach (uint flags in before is null ? new uint[] { 0, 2 } : [2])
            {
                if (Capture(window, size, flags) is not { } frame)
                    continue;
                bool familiar = reference is not null && SameBackground(reference, frame);
                Shot shot = Finish(frame, familiar);
                if (familiar || shot.Paint is { } own && (Undimmed(frame.Pixels, own) ||
                    opacity == 0 && NativeOpacity(window) == 0 && Light(frame.Pixels)))
                    return shot;
            }
            return null;

            Shot Finish(ArtworkTile tile, bool familiar)
            {
                int[]? own = before is null ? null : TaskbarPaint.Stable(before, paint!.Copy());
                return new(tile, own, paint?.Explains(tile.Pixels, own) == true, familiar);
            }
        }
        finally { Volatile.Write(ref capturing, 0); }
    });

    private static byte NativeOpacity(nint window) =>
        Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) && (flags & 2) != 0
            ? alpha : (byte)255;

    // At opacity 0 a dimmed picture would be black. A light one proves that it is not dimmed.
    private static bool Light(ReadOnlySpan<int> complete)
    {
        int light = 0;
        foreach (int pixel in complete)
            if ((pixel & 0x00c0c0c0) != 0)
                light++;
        return light * 2 >= complete.Length;
    }

    // Explorer's own surface never dims. A complete picture shows its paint plus as much of the
    // background as the paint lets through, so it cannot be darker or much brighter than that.
    internal static bool Undimmed(ReadOnlySpan<int> complete, ReadOnlySpan<int> paint)
    {
        int judged = 0, wrong = 0;
        for (int i = 0; i < paint.Length; i++)
        {
            int pixel = paint[i], through = 255 - (int)((uint)pixel >> 24);
            if ((pixel & 0x00c0c0c0) == 0 || pixel == TaskbarPaint.Unpainted) // near black says nothing
                continue;
            judged++;
            for (int shift = 0; shift < 24; shift += 8)
            {
                int added = (complete[i] >> shift & 255) - (pixel >> shift & 255);
                if (added < -4 || added > through + 4)
                {
                    wrong++;
                    break;
                }
            }
        }
        return judged >= 50 && wrong * 50 <= judged;
    }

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

    internal static bool HasArtwork(ReadOnlySpan<int> pixels)
    {
        Span<int> colors = stackalloc int[32];
        int count = 0;
        foreach (int pixel in pixels)
        {
            if (colors[..count].Contains(pixel & 0x00ffffff))
                continue;
            colors[count++] = pixel & 0x00ffffff;
            if (count == colors.Length)
                return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
}

internal sealed class TaskbarArtworkCache(TaskbarSnapshot original) : ITaskbarStrip
{
    private ArtworkSurface? surface;
    private Task<TaskbarArtwork.Shot?>? pending;
    private Task<(int Left, int Right)>? sampling;
    private readonly TaskbarPaint? paint = TaskbarPaint.TryCreate(original.Window.Hwnd, original.Dock);
    private ArtworkTile? current; // its pixels follow the bar in place
    private ArtworkTile? opaqueReference;
    private ArtworkTile? dimmedCandidate;
    private (int Left, int Right) undrawn;
    private bool capturingOpaque, capturingAnew, stale, kept, wasOpaque;
    private int missed;
    private long nextCapture, nextAdoption, lastChange;
    private int framesToSample;
    public bool HasArtwork => current is not null;
    internal nint Handle => surface?.Window.Handle ?? 0;
    private int failures;
    private long retryAt, refusedAt, orderAt, wantedAt;
    public string Refusal { get; private set; } = "";
    internal bool Matches(TaskbarSnapshot snapshot) => snapshot.Window == original.Window && snapshot.Dock == original.Dock;

    public void Warm(long now, bool nativeIsOpaque, bool refreshWhileDimmed = false)
    {
        if (surface is null && now >= retryAt)
        {
            surface = ArtworkSurface.TryCreate(original.Dock);
            retryAt = surface is null ? now + 5000 : 0;
        }
        TakeSample(now);
        if (pending is { IsCompleted: true } read)
        {
            if (read.IsCompletedSuccessfully && read.Result is { } next)
            {
                bool matchesReference = opaqueReference is not null && Same(opaqueReference, next.Tile);
                // A dimmed or retracting native window can return a transient
                // frame. A single capture must never replace good artwork.
                if (capturingAnew)
                {
                    Accept(next);
                    dimmedCandidate = null;
                }
                else if (next.Known)
                {
                    opaqueReference = next.Tile;
                    dimmedCandidate = null;
                }
                else if (capturingOpaque || matchesReference || paint is { Ready: false } && next.Paint is not null || dimmedCandidate is { } candidate && Same(candidate, next.Tile))
                {
                    if (!matchesReference || paint?.Ready != true)
                        Accept(next);
                    dimmedCandidate = null;
                }
                else
                {
                    // Confirm it soon. A background that keeps changing never is.
                    nextCapture = now + (next.Familiar || dimmedCandidate is null ? 300 : 15000);
                    dimmedCandidate = next.Familiar || dimmedCandidate is null ? next.Tile : null;
                }
            }
            else
            {
                dimmedCandidate = null;
                if (capturingAnew)
                    nextCapture = now + Math.Min(5000, 250 << Math.Min(missed++, 5));
                else if (!capturingOpaque)
                    nextCapture = now + 15000;
            }
            _ = read.Exception;
            pending = null;
        }
        if (pending is not null || sampling is not null)
            return;
        // Refused pictures of the dimmed bar must not delay the certain one of the lit bar.
        if (nativeIsOpaque && !wasOpaque && (current is null || stale))
            nextCapture = 0;
        wasOpaque = nativeIsOpaque;
        if (now < nextCapture)
            return;
        // Without a picture the whole bar would light up. Get one while nothing of it can be seen.
        bool anew = !nativeIsOpaque && (current is null || stale) && paint is not null && Docked;
        if (nativeIsOpaque || anew || refreshWhileDimmed && opaqueReference is not null)
        {
            nextCapture = now + (current is null ? 500 : 5000);
            capturingOpaque = nativeIsOpaque;
            capturingAnew = anew;
            pending = TaskbarArtwork.CaptureAsync(original.Window.Hwnd, original.Dock.Size, nativeIsOpaque, opaqueReference, paint);
        }
    }

    public void Renew()
    {
        stale = true;
        missed = 0;
        nextCapture = 0;
    }

    private bool Docked => Native.TryGetWindowBounds(original.Window.Hwnd, out Rectangle bounds) && bounds == original.Dock;

    private static bool Same(ArtworkTile a, ArtworkTile b) => a.Pixels.AsSpan().SequenceEqual(b.Pixels);

    private void Accept(TaskbarArtwork.Shot shot)
    {
        // One failed read is no reason to stop following the bar.
        bool keep = shot.Paint is null && paint?.Ready == true && !kept;
        kept = keep;
        if (keep)
            return;
        stale = false;
        missed = 0;
        opaqueReference = shot.Tile; // small accepted changes must not add up
        paint?.Adopt(shot.Tile.Pixels, shot.Paint);
        if (current is null)
            current = shot.Tile with { Pixels = [.. shot.Tile.Pixels] };
        else
            shot.Tile.Pixels.CopyTo(current.Pixels, 0);
        undrawn = (0, original.Dock.Width);
    }

    // Explorer's own animations take some 100 ms, and must also finish after the pointer left.
    public void Follow(long now, bool pointerOnBar)
    {
        TakeSample(now);
        // The first picture is usually taken while the bar is hidden, where its paint cannot
        // be read. Take another as soon as it is docked, without waiting for the pointer to rest.
        if (paint is { Ready: false } && opaqueReference is not null && now >= nextAdoption && Docked)
        {
            nextAdoption = now + 1000;
            nextCapture = 0;
            Warm(now, nativeIsOpaque: false, refreshWhileDimmed: true);
        }
        if (--framesToSample > 0 || paint?.Ready != true || pending is not null || sampling is not null)
            return;
        // Counted in frames of 8 ms, because the clock is coarser than that.
        framesToSample = pointerOnBar || now - lastChange < 500 ? 2 : 6;
        sampling = Task.Run(() => paint.Sample(out int left, out int right) ? (left, right) : (0, 0));
    }

    private void TakeSample(long now)
    {
        if (sampling is not { IsCompleted: true } read)
            return;
        sampling = null;
        _ = read.Exception;
        if (!read.IsCompletedSuccessfully)
            return;
        var (left, right) = read.Result;
        if (left >= right)
            return;
        for (int start = 0; start < current!.Pixels.Length; start += original.Dock.Width)
            paint!.Picture.AsSpan(start + left, right - left).CopyTo(current.Pixels.AsSpan(start + left));
        undrawn = undrawn.Left >= undrawn.Right ? (left, right) : (Math.Min(left, undrawn.Left), Math.Max(right, undrawn.Right));
        lastChange = now;
    }

    public bool Present(ReadOnlySpan<float> opacity, long now)
    {
        // Refusals of an earlier visit say nothing about this one.
        if (now - wantedAt > 250)
        {
            failures = 0;
            refusedAt = retryAt = 0;
        }
        wantedAt = now;
        if (surface is null || current is null)
        {
            if (failures == 0)
                Refusal = "no picture yet";
            return false;
        }
        if (now < retryAt)
            return false;
        nint strip = surface.Window.Handle;
        bool wasHidden = !Native.IsWindowVisible(strip);
        bool drawn = surface.DrawStrip(current, opacity, undrawn.Left, undrawn.Right);
        if (drawn)
            undrawn = default;
        nint obstruction = drawn ? Order(strip, now) : 0;
        if (drawn && obstruction == 0)
        {
            failures = 0;
            refusedAt = 0;
            // The clock and buttons may have changed since the last visit.
            if (wasHidden && paint?.Ready != true)
                nextCapture = 0;
            return true;
        }
        // Explorer re-stacks its popups at any time. Try again on the next
        // frames, then less often. Keep the captured artwork.
        Refusal = !drawn ? "not drawn" : obstruction == strip ? "not placed" : $"behind {Native.WindowClass(obstruction)}";
        if (refusedAt == 0)
            refusedAt = now;
        if (now - refusedAt < 100)
            return false;
        failures++;
        retryAt = now + Math.Min(5000, 50 << Math.Min(failures, 7));
        if (failures >= 3)
        {
            surface.Dispose();
            surface = null;
        }
        return false;
    }

    // Prefers the strip directly over the bar. Without that, it asks again only
    // now and then as long as the strip can still be seen.
    private nint Order(nint strip, long now)
    {
        nint bar = original.Window.Hwnd;
        if (WindowStack.Covers(bar, strip, original.Dock))
            return 0;
        nint obstruction = WindowStack.Obstruction(bar, strip, original.Dock);
        if (obstruction == 0 && now < orderAt)
            return 0;
        orderAt = now + 50;
        return WindowStack.EnsureCovers(bar, strip, original.Dock) ? 0 : WindowStack.Obstruction(bar, strip, original.Dock);
    }

    public void Hide()
    {
        if (surface is not null && Native.IsWindowVisible(surface.Window.Handle))
            surface.Window.Hide();
    }

    public void Dispose()
    {
        surface?.Dispose();
        surface = null;
        // A worker may still be reading.
        if (((Task?)pending ?? sampling) is { } busy)
            busy.ContinueWith(_ => paint?.Dispose(), TaskScheduler.Default);
        else
            paint?.Dispose();
    }
}
