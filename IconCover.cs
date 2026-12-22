using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal sealed class IconCover : NativeWindow, IDisposable
{
    private readonly Color color;
    private readonly StaticWallpaper? picture;
    private byte opacity;
    private bool hasOpacity;
    private nint magnified;
    private bool sourceSet;
    private nint[] excluded = [];
    private long readyAt = long.MaxValue;
    private WallpaperView? view;

    internal IconCover(Rectangle bounds, Color color, StaticWallpaper? picture = null, bool forView = false)
    {
        Bounds = bounds;
        this.color = color;
        this.picture = picture;
        CreateHandle(new CreateParams
        {
            Style = unchecked((int)0x80000000), // WS_POPUP
            ExStyle = Native.WsExLayered | Native.WsExTransparent | Native.WsExNoActivate | Native.WsExToolWindow |
                (forView ? Native.WsExNoRedirectionBitmap : 0),
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height
        });
    }

    internal Rectangle Bounds { get; }

    internal bool FullyOccluded { get; set; }

    internal bool IsView => view is not null;
    internal (nint Window, Point Location) Wallpaper => view?.Shown ?? default;

    internal bool CreateView(nint source, Point location)
    {
        view = new WallpaperView(Handle, Bounds);
        readyAt = 0;
        // One pixel, to see whether Windows allows it. The first region replaces it.
        return SetOpacity(0) && view.Follow(source, location) && view.Show([new Rectangle(Bounds.Location, new Size(1, 1))]);
    }

    // Where the wallpaper is now. Checks now and then that Windows still shows it.
    internal bool FollowWallpaper(nint source, Point location, bool check) =>
        view is null || view.Shown == (source, location) && !(check && view.Lost) || view.Follow(source, location);

    internal bool CreateMagnifier()
    {
        if (!SetOpacity(0))
            return false;
        magnified = Magnifier.Create(Handle, Bounds.Size);
        return magnified != 0;
    }

    internal bool SetMagnifierFilter(nint[] windows)
    {
        if (IsView || excluded.AsSpan().SequenceEqual(windows))
            return true;
        if (!Magnifier.Filter(magnified, windows))
            return false;
        excluded = windows;
        return true;
    }

    internal bool RefreshMagnifier(bool renewSource = false)
    {
        if (IsView)
            return true;
        // The capture rectangle is fixed for the lifetime of the cover.
        // Repainting samples the current filtered scene without resetting it.
        if (!sourceSet || renewSource)
        {
            if (!Magnifier.SetSource(magnified, Bounds))
                return false;
            sourceSet = true;
        }
        if (!Magnifier.Repaint(magnified))
            return false;
        if (readyAt == long.MaxValue)
            readyAt = Environment.TickCount64 + 45;
        return true;
    }

    internal void RepaintMagnifier() => Magnifier.Repaint(magnified);

    internal bool LiveReady(long now) => now >= readyAt;
    internal bool NeedsLiveFrame => readyAt == long.MaxValue;

    internal bool SetRegion(HashSet<Rectangle> tiles)
    {
        if (view?.Show(tiles) == false)
            return false;
        nint union = CreateRectRgn(0, 0, 0, 0);
        if (union == 0)
            return false;

        try
        {
            foreach (Rectangle tile in tiles)
            {
                nint region = CreateRectRgn(tile.Left - Bounds.Left, tile.Top - Bounds.Top,
                    tile.Right - Bounds.Left, tile.Bottom - Bounds.Top);
                if (region == 0)
                    return false;
                int result = CombineRgn(union, union, region, 2);
                DeleteObject(region);
                if (result == 0)
                    return false;
            }
            if (SetWindowRgn(Handle, union, false) == 0)
                return false;
            union = 0; // Windows owns the region after SetWindowRgn succeeds.
            return true;
        }
        finally
        {
            if (union != 0)
                DeleteObject(union);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(nint handle);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(nint destination, nint source1, nint source2, int operation);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint handle, nint region, bool redraw);

    internal bool SetOpacity(byte alpha)
    {
        if (hasOpacity && alpha == opacity)
            return true;

        const uint lwaAlpha = 2;
        if (!Native.SetLayeredWindowAttributes(Handle, 0, alpha, lwaAlpha))
            return false;

        opacity = alpha;
        hasOpacity = true;
        return true;
    }

    internal bool PlaceAfter(nint anchor)
    {
        if (Native.IsIconic(Handle))
            Native.ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
        return Native.SetWindowPos(Handle, anchor, 0, 0, 0, 0,
            Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate | Native.SwpShowWindow);
    }

    internal void PaintNow() => UpdateWindow(Handle);

    internal void Hide() => Native.ShowWindow(Handle, 0);

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case 0xF: // WM_PAINT
                nint dc = Native.BeginPaint(message.HWnd, out Native.PaintStruct paint);
                try
                {
                    if (dc != 0 && picture is not null)
                        picture.Paint(dc, Bounds);
                    else if (dc != 0 && !color.IsEmpty)
                    {
                        using var graphics = Graphics.FromHdc(dc);
                        using var brush = new SolidBrush(color);
                        graphics.FillRectangle(brush, paint.Paint.Bounds);
                    }
                }
                finally
                {
                    Native.EndPaint(message.HWnd, in paint);
                }
                break;
            case 0x14: // WM_ERASEBKGND
                message.Result = 1;
                break;
            case 0x84: // WM_NCHITTEST
                message.Result = -1; // HTTRANSPARENT
                break;
            default:
                base.WndProc(ref message);
                break;
        }
    }

    public void Dispose()
    {
        view?.Dispose();
        DestroyHandle();
    }
}
