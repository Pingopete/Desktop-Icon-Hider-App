using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class TaskbarArtwork
{
    private static int capturing;

    internal static Task<ArtworkTile?> CaptureAsync(nint window, Size size) => Task.Run(() =>
    {
        // PrintWindow is synchronous. Let the old rendering path continue
        // if Explorer is busy, and never queue a second capture behind it.
        if (Interlocked.Exchange(ref capturing, 1) != 0)
            return null;
        try { return Capture(window, size); }
        finally { Volatile.Write(ref capturing, 0); }
    });

    internal static ArtworkTile? Capture(nint window, Size size)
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
            if (previous is 0 or -1 || !PrintWindow(window, dc, 2)) // PW_RENDERFULLCONTENT
                return null;
            int[] pixels = new int[size.Width * size.Height];
            Marshal.Copy(data, pixels, 0, pixels.Length);
            // Some implementations return an unpainted or uniformly painted
            // bitmap. The native fade remains usable when the capture fails.
            if (!HasArtwork(pixels))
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
    private Magnifier? magnifier;
    private IconCover? backdrop;
    private ArtworkSurface? surface;
    private Task<ArtworkTile?>? pending;
    private ArtworkTile? current;
    private long nextCapture, nextPlacement, nextRepaint, captureDeadline;
    private bool placed, failed;
    internal bool HasArtwork => current is not null;

    internal bool Present(ReadOnlySpan<byte> opacity, long now, bool nativeIsOpaque)
    {
        if (failed)
            return false;
        if (backdrop is null && !Prepare())
            return Fail();
        if (pending is { IsCompleted: true } read)
        {
            if (read.IsCompletedSuccessfully && read.Result is { } next &&
                (current is null || !current.Pixels.AsSpan().SequenceEqual(next.Pixels)))
                current = next;
            _ = read.Exception;
            pending = null;
        }
        if (nativeIsOpaque && pending is null && now >= nextCapture)
        {
            nextCapture = now + 250;
            pending = TaskbarArtwork.CaptureAsync(original.Window.Hwnd, original.Dock.Size);
        }
        if (!placed || now >= nextPlacement)
        {
            nint bar = original.Window.Hwnd;
            nint anchor = PreviousVisible(bar);
            if (anchor != backdrop!.Handle || PreviousVisible(anchor) != surface!.Window.Handle)
            {
                while (anchor == backdrop.Handle || anchor == surface!.Window.Handle)
                    anchor = PreviousVisible(anchor);
                bool topmost = (Native.GetWindowLong(bar, -20) & Native.WsExTopmost) != 0;
                if (anchor == 0 && topmost)
                    anchor = -1; // HWND_TOPMOST
                if (!backdrop.PlaceAfter(anchor) || !surface!.Window.PlaceAfter(anchor) ||
                    PreviousVisible(bar) != backdrop.Handle || PreviousVisible(backdrop.Handle) != surface.Window.Handle)
                    return Fail();
            }
            nextPlacement = now + 125;
            placed = true;
        }
        if (now >= nextRepaint)
        {
            if (!backdrop!.RefreshMagnifier())
                return Fail();
            nextRepaint = now + 32;
        }
        if (!backdrop!.LiveReady(now))
            return false;
        if (current is null)
        {
            if (captureDeadline == 0)
                captureDeadline = now + 650;
            if (now > captureDeadline)
                return Fail();
        }
        else if (!surface!.DrawStrip(current, opacity))
        {
            return Fail();
        }
        return backdrop.SetOpacity(255) || Fail();
    }

    private bool Prepare()
    {
        magnifier = new Magnifier();
        if (!magnifier.Initialize())
            return false;
        surface = ArtworkSurface.TryCreate(original.Dock);
        if (surface is null)
            return false;
        backdrop = new IconCover(original.Dock, Color.Empty);
        return backdrop.CreateMagnifier() &&
            backdrop.SetMagnifierFilter([original.Window.Hwnd, surface.Window.Handle, backdrop.Handle]);
    }

    private static nint PreviousVisible(nint window)
    {
        nint previous = Native.GetWindow(window, Native.GwPrevious);
        var visited = new HashSet<nint>();
        while (previous != 0 && visited.Add(previous) && !Native.IsWindowVisible(previous))
            previous = Native.GetWindow(previous, Native.GwPrevious);
        return Native.IsWindowVisible(previous) ? previous : 0;
    }

    internal void Hide()
    {
        if (surface is not null && Native.IsWindowVisible(surface.Window.Handle))
            surface.Window.Hide();
        if (backdrop is not null && Native.IsWindowVisible(backdrop.Handle))
        {
            backdrop.SetOpacity(0);
            backdrop.Hide();
        }
        placed = false;
        captureDeadline = 0;
    }

    private bool Fail()
    {
        failed = true;
        Dispose();
        return false;
    }

    public void Dispose()
    {
        surface?.Dispose();
        surface = null;
        backdrop?.Dispose();
        backdrop = null;
        magnifier?.Dispose();
        magnifier = null;
    }
}
