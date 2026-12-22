using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Explorer exposes one alpha value for the entire taskbar. Live, mouse-transparent
// strips show the scene behind it at the sides. The native controls keep input.
internal sealed class TaskbarGradient(TaskbarSnapshot original) : ITaskbarGradient
{
    private readonly Magnifier magnifier = new();
    private readonly List<IconCover> covers = [];
    private readonly int[][] runs = new int[FadeBands.Layers.Length + 1][];
    private TaskbarFadeMap? applied;
    private int revision;
    private long refresh;
    private int nextRefresh;
    private long checkOrder;
    private bool showing;
    private bool unavailable;
    private int prepared;
    private nint[] exclude = [];
    public bool Ready => prepared == runs.Length;

    public bool Update(TaskbarFadeMap? frame)
    {
        if (unavailable)
            return false;
        if (!Ready && !PrepareNext())
            return Fail();
        if (frame is null || frame.Peak == 0 || !Ready)
        {
            Hide();
            return true;
        }
        if (frame != applied || revision != frame.Revision)
        {
            if (!ApplyProfile(frame.Covers))
                return Fail();
            applied = frame;
            revision = frame.Revision;
        }
        long now = Environment.TickCount64;
        if (!showing || now >= checkOrder)
        {
            checkOrder = now + 125;
            // Keep our strip immediately above the bar, below open menus.
            nint previous = Native.GetWindow(original.Window.Hwnd, Native.GwPrevious);
            if (!showing || previous != covers[0].Handle || covers.Any(c => !Native.IsWindowVisible(c.Handle)))
            {
                for (int i = 0; previous != 0 && i < covers.Count; i++)
                {
                    if (!covers.Any(c => c.Handle == previous))
                        break;
                    previous = Native.GetWindow(previous, Native.GwPrevious);
                }
                if (previous == 0 && (Native.GetWindowLong(original.Window.Hwnd, -20) & Native.WsExTopmost) != 0)
                    previous = -1;
                for (int i = covers.Count - 1; i >= 0; i--)
                {
                    if (!covers[i].PlaceAfter(previous))
                        return Fail();
                    previous = covers[i].Handle;
                }
            }
        }
        if (!showing)
        {
            foreach (IconCover cover in covers)
                if (!cover.RefreshMagnifier())
                    return Fail();
            showing = true;
            refresh = Environment.TickCount64 + 55;
        }
        else if (now >= refresh)
        {
            // A second capture in a single tick can saturate the GUI message
            // loop. Share one repaint slot fairly across all 12 layers.
            covers[covers.Count - 1 - nextRefresh].RepaintMagnifier();
            nextRefresh = (nextRefresh + 1) % covers.Count;
            refresh = now + 16;
        }
        return true;
    }

    // Magnifier setup is relatively expensive on a 4K HDR screen. Prepare
    // one hidden window per tick, independently of where the cursor is.
    private bool PrepareNext()
    {
        if (covers.Count == 0 && !magnifier.Initialize())
            return false;
        if (covers.Count < runs.Length)
        {
            // A fast sweep can leave multiple independent peaks. In the
            // worst case a run starts at every other column.
            runs[covers.Count] = new int[8 + 4 * ((original.Dock.Width + 1) / 2)];
            var cover = new IconCover(original.Dock, Color.Empty);
            covers.Add(cover);
            return cover.CreateMagnifier();
        }
        if (prepared == 0)
            exclude = [original.Window.Hwnd, .. covers.Select(c => c.Handle)];
        byte opacity = prepared == runs.Length - 1 ? (byte)255 : FadeBands.Layers[prepared];
        IconCover layer = covers[prepared];
        if (!layer.SetMagnifierFilter(exclude) || !layer.SetOpacity(opacity) || !layer.RefreshMagnifier())
            return false;
        prepared++;
        return true;
    }

    // Build sorted, non-overlapping rectangles in one scan of the visible
    // width. Submit each layer in one call even when the height changes.
    private bool ApplyProfile(ReadOnlySpan<byte> opacity)
    {
        int width = original.Dock.Width;
        if (opacity.Length != width)
            return false;
        int height = original.Dock.Height;
        int outer = 1 << (runs.Length - 1);
        Span<int> starts = stackalloc int[runs.Length];
        Span<int> counts = stackalloc int[runs.Length];
        counts.Clear();
        int previous = 0;
        for (int x = 0; x <= width; x++)
        {
            byte cover = x < width ? opacity[x] : (byte)0;
            int mask = x == width ? 0 : cover == 255 ? outer : FadeBands.ForOpacity(cover).Mask;
            int changed = previous ^ mask;
            while (changed != 0)
            {
                int i = System.Numerics.BitOperations.TrailingZeroCount((uint)changed);
                changed &= changed - 1;
                if ((mask & (1 << i)) != 0)
                    starts[i] = x;
                else
                {
                    int at = 8 + 4 * counts[i]++;
                    int[] data = runs[i];
                    data[at] = starts[i];
                    data[at + 1] = 0;
                    data[at + 2] = x;
                    data[at + 3] = height;
                }
            }
            previous = mask;
        }
        for (int i = 0; i < runs.Length; i++)
        {
            int[] data = runs[i];
            int count = counts[i];
            data[0] = 32;
            data[1] = 1; // RDH_RECTANGLES
            data[2] = count;
            data[3] = count * 16;
            data[4] = count == 0 ? 0 : data[8];
            data[5] = 0;
            data[6] = count == 0 ? 0 : data[6 + count * 4];
            data[7] = height;
            nint region = count == 0 ? CreateRectRgn(0, 0, 0, 0) : ExtCreateRegion(0, 32 + data[3], data);
            if (region == 0)
                return false;
            if (SetWindowRgn(covers[i].Handle, region, false) == 0)
            {
                DeleteObject(region);
                return false;
            }
        }
        return true;
    }

    public void Hide()
    {
        if (!showing)
            return;
        foreach (IconCover cover in covers)
            cover.Hide();
        showing = false;
    }

    private bool Fail()
    {
        unavailable = true;
        Dispose();
        return false;
    }

    public void Dispose()
    {
        foreach (IconCover cover in covers)
            cover.Dispose();
        covers.Clear();
        magnifier.Dispose();
    }

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int x, int y, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint ExtCreateRegion(nint transform, int bytes, [In] int[] data);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint region);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
}
