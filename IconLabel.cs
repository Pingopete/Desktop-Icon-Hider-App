using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Lays out and paints a desktop icon title the way Explorer's list view does.
// Used on the artwork worker only.
internal sealed unsafe class IconLabel : IDisposable
{
    private const uint SingleLine = 0x20, NoPrefix = 0x800, Center = 1, EndEllipsis = 0x8000;
    private readonly nint font;
    internal int LineHeight { get; }

    internal IconLabel(uint dpi = 96)
    {
        byte* logFont = stackalloc byte[92];
        if (SystemParametersInfoForDpi(0x1F, 92, logFont, 0, dpi)) // SPI_GETICONTITLELOGFONT
            font = CreateFontIndirectW(logFont);
        LineHeight = Measure("Ay").Height;
    }

    // Lines are what Explorer shows in this state. Whole means the same text
    // is shown when the icon has focus, so one tile serves both.
    internal readonly record struct Placement(int IconTop, int TextTop, int TextWidth, string[] Lines, bool Whole, int Fit, int FullLines);

    // An item is icon, gap, one line or more of text. The space that is left
    // over is 7 pixels at 100% scaling: 2 above, 3 between and 2 below.
    internal Placement? Arrange(Size item, int iconSize, string text, bool unfolded = false)
    {
        if (font == 0 || LineHeight <= 0 || item.Height - iconSize < LineHeight)
            return null;
        int fit = (item.Height - iconSize) / LineHeight;
        int spare = item.Height - iconSize - fit * LineHeight;
        int edge = (int)Math.Round(spare * 2 / 7d);
        int room = item.Width - 4;
        // The label is as wide as its widest line with long words split. A
        // folded label keeps words whole and shortens each line to that width.
        List<string> full = Wrap(text, room, split: true);
        int width = Math.Min(room, full.Max(line => Measure(line).Width));
        List<string> lines = unfolded ? full : Wrap(text, room, split: false);
        if (unfolded && full.Count != fit)
            return null;
        if (lines.Count > fit)
            lines = [.. lines[..(fit - 1)], string.Join(' ', lines[(fit - 1)..])];
        return new(edge, item.Height - edge - fit * LineHeight, width, [.. lines], full.SequenceEqual(lines), fit, full.Count);
    }

    private List<string> Wrap(string text, int room, bool split)
    {
        var lines = new List<string>();
        for (string left = text; left.Length != 0 && lines.Count < 32;)
        {
            int cut = left.Length;
            if (Measure(left).Width > room)
            {
                cut = 0;
                for (int next = left.IndexOf(' '); next >= 0 && Measure(left[..next]).Width <= room; next = left.IndexOf(' ', next + 1))
                    cut = next;
                if (cut == 0 && split)
                    for (cut = 1; cut < left.Length && Measure(left[..(cut + 1)]).Width <= room;)
                        cut++;
                else if (cut == 0 && (cut = left.IndexOf(' ')) <= 0)
                    cut = left.Length;
            }
            lines.Add(left[..cut]);
            left = left[cut..].TrimStart();
        }
        return lines.Count == 0 ? [""] : lines;
    }

    internal int[]? Paint(Size item, Placement place)
    {
        // Rendering on black and on white gives the color and the coverage of
        // both the ClearType text and its shadow.
        int[]? dark = PaintOn(0), light = PaintOn(0xffffff);
        if (dark is null || light is null)
            return null;
        for (int i = 0; i < dark.Length; i++)
        {
            int b = dark[i] & 255, g = (dark[i] >> 8) & 255, r = (dark[i] >> 16) & 255;
            int through = (light[i] & 255) - b + ((light[i] >> 8) & 255) - g + ((light[i] >> 16) & 255) - r;
            int alpha = Math.Clamp(Math.Max(255 - through / 3, Math.Max(b, Math.Max(g, r))), 0, 255);
            dark[i] = alpha << 24 | r << 16 | g << 8 | b;
        }
        return dark;

        int[]? PaintOn(int color) => ArtworkBitmap.Paint(item, color, dc =>
        {
            nint previous = ArtworkBitmap.SelectObject(dc, font);
            SetBkMode(dc, 1);
            int left = (item.Width - place.TextWidth - 4) / 2 + 2;
            var row = new Rectangle(left, place.TextTop, place.TextWidth, LineHeight);
            foreach (string line in place.Lines)
            {
                DrawLine(dc, line, row);
                row.Offset(0, LineHeight);
            }
            ArtworkBitmap.SelectObject(dc, previous);
            return true;
        });
    }

    private static void DrawLine(nint dc, string text, Rectangle row)
    {
        if (text.Length == 0)
            return;
        Native.Rect area = Native.Rect.From(row);
        const uint format = SingleLine | NoPrefix | Center | EndEllipsis;
        // Explorer's own label effect: white text, black shadow, offset 2,2.
        try { DrawShadowText(dc, text, (uint)text.Length, in area, format, 0xffffff, 0, 2, 2); }
        catch (EntryPointNotFoundException)
        {
            SetTextColor(dc, 0xffffff);
            DrawTextW(dc, text, text.Length, ref area, format);
        }
    }

    private Size Measure(string text)
    {
        if (font == 0 || text.Length == 0)
            return Size.Empty;
        nint dc = ArtworkBitmap.CreateCompatibleDC(0);
        nint previous = ArtworkBitmap.SelectObject(dc, font);
        var area = default(Native.Rect);
        DrawTextW(dc, text, text.Length, ref area, SingleLine | NoPrefix | 0x400); // DT_CALCRECT
        ArtworkBitmap.SelectObject(dc, previous);
        ArtworkBitmap.DeleteDC(dc);
        return area.Bounds.Size;
    }

    public void Dispose()
    {
        if (font != 0)
            ArtworkBitmap.DeleteObject(font);
    }

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoForDpi(uint action, uint size, void* value, uint flags, uint dpi);
    [DllImport("gdi32.dll")]
    private static extern nint CreateFontIndirectW(void* logFont);
    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint dc, string text, int length, ref Native.Rect area, uint format);
    // Exported by version 6 only: the application manifest must ask for it.
    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawShadowText(nint dc, string text, uint length, in Native.Rect area, uint format,
        uint color, uint shadow, int offsetX, int offsetY);
}
