using System.Runtime.InteropServices;

namespace DesktopIconHider;

// The values are the LISS_* item states of the desktop's list view theme.
internal enum PlateState { None = 0, Hot = 2, Selected = 3, HotSelected = 6 }

// Explorer draws the rectangle behind a hovered or selected icon from the
// "Desktop::ListView" theme class. The cached icon uses the same picture, so
// the native icon can stay covered and nothing changes hands on hover.
internal static unsafe class IconPlate
{
    private static readonly Dictionary<(Size Size, PlateState State, uint Dpi), ArtworkTile> plates = [];

    internal static void Clear() => plates.Clear();

    internal static ArtworkTile? For(Size size, PlateState state, uint dpi)
    {
        if (state == PlateState.None || size.Width < 5 || size.Height < 5)
            return null;
        var key = (size, state, dpi);
        if (!plates.TryGetValue(key, out ArtworkTile? plate))
        {
            // Label heights are whole text lines, so a layout has few sizes.
            if (plates.Count > 64)
                plates.Clear();
            plates[key] = plate = Themed(size, state, dpi) ?? Plain(size, state);
        }
        return plate;
    }

    private static ArtworkTile? Themed(Size size, PlateState state, uint dpi)
    {
        const int listItem = 1; // LVP_LISTITEM
        nint theme = OpenThemeDataForDpi(0, "Desktop::ListView", dpi);
        if (theme == 0)
            return null;
        try
        {
            // An undefined state falls back to an opaque border with zero alpha.
            if (!IsThemePartDefined(theme, listItem, (int)state))
                return null;
            int[]? pixels = ArtworkBitmap.Paint(size, 0, dc =>
            {
                Native.Rect area = Native.Rect.From(new Rectangle(Point.Empty, size));
                return DrawThemeBackground(theme, dc, listItem, (int)state, in area, 0) >= 0;
            });
            return pixels is not null && pixels.All(ArtworkBitmap.IsPremultiplied) && pixels.Any(pixel => pixel != 0)
                ? new ArtworkTile(size, pixels) : null;
        }
        finally { CloseThemeData(theme); }
    }

    // The Windows 10 look, measured from the theme above: a light border one
    // pixel inside the edge of a pale translucent fill.
    internal static ArtworkTile Plain(Size size, PlateState state)
    {
        (uint fill, uint border) = state switch
        {
            PlateState.Hot => (0x311D272Eu, 0x65565D63u),
            PlateState.Selected => (0x623B4D5Cu, 0x896C7984u),
            _ => (0x62274359u, 0x895D7282u)
        };
        var pixels = new int[size.Width * size.Height];
        for (int y = 0; y < size.Height; y++)
        {
            for (int x = 0; x < size.Width; x++)
            {
                int edge = Math.Min(Math.Min(x, size.Width - 1 - x), Math.Min(y, size.Height - 1 - y));
                pixels[y * size.Width + x] = (int)(edge == 1 ? border : fill);
            }
        }
        return new ArtworkTile(size, pixels);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenThemeDataForDpi(nint window, string classes, uint dpi);
    [DllImport("uxtheme.dll")]
    private static extern int CloseThemeData(nint theme);
    [DllImport("uxtheme.dll")]
    private static extern bool IsThemePartDefined(nint theme, int part, int state);
    [DllImport("uxtheme.dll")]
    private static extern int DrawThemeBackground(nint theme, nint dc, int part, int state, in Native.Rect area, nint clip);
}
