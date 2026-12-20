using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Explorer owns the ListView, artwork, text edit and input. Keep only a
// complete layout and the selected rectangles. All callbacks run on our UI thread.
internal sealed class DesktopLayoutCache : IDisposable
{
    private readonly WinEventProc callback;
    private nint hook;
    private nint list;
    private long refreshAt = long.MaxValue;
    private long nextSelection;
    private bool focused;
    private bool selectionDirty;
    private bool editing;
    private readonly HashSet<Rectangle> selection = [];

    internal DesktopLayoutCache() => callback = OnEvent;
    internal bool Watching => hook != 0;
    internal bool Editing => editing;
    internal IReadOnlySet<Rectangle> Selection => selection;
    internal bool RefreshDue(long now) => now >= refreshAt;
    internal void Reading() => refreshAt = long.MaxValue;

    internal void Bind(nint handle)
    {
        selectionDirty = true;
        if (list == handle && Watching)
            return;
        Dispose();
        list = handle;
        uint thread = Native.GetWindowThreadProcessId(handle, out uint process);
        if (thread != 0 && process != 0)
            hook = SetWinEventHook(0x8000, 0x800C, 0, callback, process, thread, 0);
    }

    internal void Invalidate(long now)
    {
        // Coalesce a burst of moves, without postponing a read indefinitely.
        refreshAt = Math.Min(refreshAt, now + 70);
        selectionDirty = true;
    }

    private void OnEvent(nint source, uint kind, nint hwnd, int obj, int child, uint thread, uint time)
    {
        if (source != hook || hwnd != list || obj is not (-4 or 0))
            return;
        if (kind is >= 0x8006 and <= 0x8009)
            selectionDirty = true;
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
        if (editing)
            return;
        if (!active)
        {
            focused = false;
            selection.Clear();
            return;
        }
        if (focused && !selectionDirty && now < nextSelection)
            return;
        focused = true;
        selectionDirty = false;
        nextSelection = now + (Watching ? 500 : 100);

        // Only integer messages, with a bounded wait. Never query a remote
        // pointer or change the selection, even if the shell is busy.
        if (!Query(0x1032, 0, 0, out int count) || count < 0)
            return;
        if (count == 0)
        {
            selection.Clear();
            return;
        }
        int total = ItemCount(list);
        if (total != items.Items.Length || count > total)
        {
            Invalidate(now);
            return;
        }
        if (count == total)
        {
            selection.Clear();
            selection.UnionWith(items.Items);
            return;
        }
        var found = new HashSet<Rectangle>();
        int index = -1;
        for (int i = 0; i < count; i++)
        {
            if (!Query(0x100C, index, 2, out int next) || next <= index || next >= total)
                return;
            index = next;
            found.Add(items.Items[index]);
        }
        selection.Clear();
        selection.UnionWith(found);
    }

    private bool Query(uint message, int start, int flags, out int value)
    {
        nint ok = SendMessageTimeoutW(list, message, start, flags, 3, 15, out nint result);
        value = (int)result;
        return ok != 0;
    }

    internal static int ItemCount(nint hwnd) =>
        SendMessageTimeoutW(hwnd, 0x1004, 0, 0, 3, 100, out nint count) != 0 ? (int)count : -1;

    public void Dispose()
    {
        if (hook != 0)
            UnhookWinEvent(hook);
        list = hook = 0;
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
