using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Explorer owns the ListView, artwork, text edit and input. Keep only a
// complete layout and the selected rectangles. Selection queries run off the fade thread.
internal sealed class DesktopLayoutCache : IDisposable
{
    private sealed record SelectionRead(DesktopItems Items, int Generation, HashSet<Rectangle>? Rectangles, bool LayoutChanged = false);
    private readonly WinEventProc callback;
    private nint hook;
    private nint list;
    private long refreshAt = long.MaxValue;
    private long nextSelection;
    private bool focused;
    private bool selectionDirty;
    private bool editing;
    private int selectionGeneration;
    private Task<SelectionRead>? pendingSelection;
    private readonly HashSet<Rectangle> selection = [];

    internal DesktopLayoutCache() => callback = OnEvent;
    internal bool Watching => hook != 0;
    internal bool Editing => editing;
    internal Rectangle EditBounds { get; private set; }
    internal IReadOnlySet<Rectangle> Selection => selection;
    internal bool RefreshDue(long now) => now >= refreshAt;
    internal void Reading()
    {
        long now = Environment.TickCount64;
        while (followUps.TryPeek(out long at) && at <= now)
            followUps.Dequeue();
        refreshAt = followUps.TryPeek(out long next) ? next : long.MaxValue;
    }

    // Moving, sorting and resizing icons raise no notification. Look a few
    // times after the pointer action or menu that can cause it.
    internal void Follow(long now)
    {
        followUps.Clear();
        foreach (int delay in (int[])[30, 150, 500, 1200])
            followUps.Enqueue(now + delay);
        refreshAt = Math.Min(refreshAt, now + 30);
    }
    private readonly Queue<long> followUps = [];

    private Task<long>? pendingMetrics;
    private long nextMetrics;

    // The spacing and image list change with the icon size, for example on
    // Ctrl+wheel. That raises no notification either.
    internal static long Metrics(nint list) =>
        SendMessageTimeoutW(list, 0x1033, 0, 0, 3, 100, out nint spacing) != 0 && // LVM_GETITEMSPACING
        SendMessageTimeoutW(list, 0x1002, 0, 0, 3, 100, out nint images) != 0 // LVM_GETIMAGELIST
            ? ((long)spacing << 32) ^ (uint)(long)images : 0;

    internal void WatchMetrics(DesktopItems items, long now)
    {
        if (pendingMetrics is { IsCompleted: true } read)
        {
            pendingMetrics = null;
            if (read.IsCompletedSuccessfully && read.Result != 0 && items.Metrics != 0 && read.Result != items.Metrics &&
                refreshAt == long.MaxValue)
                Follow(now);
            _ = read.Exception;
        }
        if (pendingMetrics is null && now >= nextMetrics)
        {
            nextMetrics = now + 250;
            nint target = items.List;
            pendingMetrics = Task.Run(() => Metrics(target));
        }
    }

    internal void Bind(nint handle, IReadOnlySet<Rectangle>? selected = null)
    {
        InvalidateSelection();
        if (list == handle && focused && selected is { } current)
        {
            // Same read as the new positions, so a moved icon stays selected.
            selection.Clear();
            selection.UnionWith(current);
        }
        if (list == handle && Watching)
            return;
        Dispose();
        list = handle;
        selectionDirty = true;
        uint thread = Native.GetWindowThreadProcessId(handle, out uint process);
        if (thread != 0 && process != 0)
            hook = SetWinEventHook(0x8000, 0x800C, 0, callback, process, thread, 0);
    }

    internal void Invalidate(long now)
    {
        // Coalesce a burst of moves, without postponing a read indefinitely.
        refreshAt = Math.Min(refreshAt, now + 70);
        InvalidateSelection();
    }

    private void InvalidateSelection()
    {
        selectionGeneration++;
        selectionDirty = true;
    }

    private void OnEvent(nint source, uint kind, nint hwnd, int obj, int child, uint thread, uint time)
    {
        if (source != hook || hwnd != list || obj is not (-4 or 0))
            return;
        if (kind == 0x8005) // the focused label unfolds, and the previous one folds
            refreshAt = Math.Min(refreshAt, Environment.TickCount64);
        else if (kind is >= 0x8006 and <= 0x8009)
            InvalidateSelection();
        else if (kind <= 0x8004 || kind is 0x800B or 0x800C)
            Invalidate(Environment.TickCount64);
    }

    internal void Observe(DesktopItems items, bool active, long now)
    {
        nint field = active || editing ? Native.FindWindowEx(list, 0, "Edit", null) : 0;
        bool edit = field != 0 && Native.IsWindowVisible(field);
        if (editing && !edit)
            Invalidate(now);
        editing = edit;
        EditBounds = edit && Native.TryGetWindowBounds(field, out Rectangle bounds) ? bounds : Rectangle.Empty;
        if (editing)
            return;
        if (!active)
        {
            // The focused title folds without a notification.
            if (focused)
                Invalidate(now);
            focused = false;
            selection.Clear();
            return;
        }
        if (pendingSelection is { IsCompleted: true } read)
        {
            pendingSelection = null;
            if (read.IsCompletedSuccessfully)
            {
                SelectionRead completed = read.Result;
                if (ReferenceEquals(completed.Items, items) && completed.Generation == selectionGeneration)
                {
                    if (completed.LayoutChanged)
                        Invalidate(now);
                    else if (completed.Rectangles is { } found)
                    {
                        selection.Clear();
                        selection.UnionWith(found);
                    }
                    else
                    {
                        nextSelection = now + 150;
                    }
                }
            }
            _ = read.Exception;
        }
        if (pendingSelection is not null || focused && !selectionDirty && now < nextSelection)
            return;
        focused = true;
        selectionDirty = false;
        nextSelection = now + (Watching ? 2000 : 100);
        int version = selectionGeneration;
        pendingSelection = Task.Run(() => ReadSelection(items, version));
    }

    private static SelectionRead ReadSelection(DesktopItems items, int version)
    {
        nint list = items.List;
        if (!Query(list, 0x1032, 0, 0, out int count) || count < 0)
            return new(items, version, null);
        if (count == 0)
            return new(items, version, []);
        int total = ItemCount(list);
        if (total != items.Items.Length || count > total)
            return new(items, version, null, LayoutChanged: true);
        if (count == total)
            return new(items, version, [.. items.Items]);
        var found = new HashSet<Rectangle>();
        int index = -1;
        for (int i = 0; i < count; i++)
        {
            if (!Query(list, 0x100C, index, 2, out int next) || next <= index || next >= total)
                return new(items, version, null);
            index = next;
            found.Add(items.Items[index]);
        }
        return new(items, version, found);
    }

    internal static HashSet<Rectangle>? SelectedOf(nint list, Rectangle[] items)
    {
        SelectionRead read = ReadSelection(new(0, list, Rectangle.Empty, Color.Empty, items), 0);
        return read.Rectangles;
    }

    private static bool Query(nint list, uint message, int start, int flags, out int value)
    {
        nint ok = SendMessageTimeoutW(list, message, start, flags, 3, 100, out nint result);
        value = (int)result;
        return ok != 0;
    }

    internal static int FocusedItem(nint hwnd) =>
        SendMessageTimeoutW(hwnd, 0x100C, -1, 1, 3, 100, out nint index) != 0 ? (int)index : -1;

    internal static int ItemCount(nint hwnd) =>
        SendMessageTimeoutW(hwnd, 0x1004, 0, 0, 3, 100, out nint count) != 0 ? (int)count : -1;

    public void Dispose()
    {
        if (hook != 0)
            UnhookWinEvent(hook);
        list = hook = 0;
        selectionGeneration++;
        refreshAt = long.MaxValue;
        editing = focused = false;
        selection.Clear();
    }

    private delegate void WinEventProc(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}
