namespace DesktopIconHider;

internal static class TaskbarInputReader
{
    internal static Func<TaskbarSnapshot, TaskbarInput> ForDesktop()
    {
        var coverage = new DesktopCoverage(includeMaximized: false);
        var focus = new FocusActivity();
        string? lastHold = null, lastFocus = null;
        bool wasCovered = false;
        return snapshot =>
        {
            long now = Environment.TickCount64;
            nint foreground = Native.GetForegroundWindow();
            Point? pointer = Native.GetCursorPos(out Point position) ? position : null;
            // If the pointer reaches the desktop, nothing covers it there.
            bool covered = coverage.IsCovered(snapshot.Primary.Bounds, foreground, now) &&
                !(pointer is Point at && snapshot.Primary.Bounds.Contains(at) && PointsAtDesktop(at));
            bool overApp = pointer.HasValue && NativeTaskbar.PointerOverApp(snapshot, position, foreground);
            bool inDock = pointer is Point p && snapshot.Dock.Contains(p) && ShellCoverage.IsOverPrimaryTaskbar(p);
            bool button = Native.GetAsyncKeyState(1) < 0 || Native.GetAsyncKeyState(2) < 0;
            string? hold = inDock && button ? "click" : NativeTaskbar.HoldReason(snapshot.Window, foreground, button);
            // Windows reports no foreground window for a moment while the focus moves.
            bool focused = foreground == snapshot.Window.Hwnd || foreground == 0 && focus.InUse;
            long? rested = focus.Sample(focused, hold is not null, inDock && button, BarKeys.Shortcut(),
                focused ? BarKeys.Navigation() : 0, now);
            string? barFocus = !focused ? null : focus.InUse ? "bar in use" : "left on the bar";
            if (hold != lastHold)
                TaskbarLog.Write($"hold: {hold ?? "none"}");
            if (covered != wasCovered)
                TaskbarLog.Write(covered ? $"covered by {coverage.Description}" : "no longer covered");
            if (barFocus != lastFocus)
                TaskbarLog.Write($"focus: {barFocus ?? "elsewhere"}");
            (lastHold, lastFocus, wasCovered) = (hold, barFocus, covered);
            return new(pointer, hold is not null, covered, overApp, rested);
        };
    }

    private static bool PointsAtDesktop(Point point) =>
        Native.WindowClass(Native.GetAncestor(Native.WindowFromPoint(point), 2)) is "Progman" or "WorkerW";
}

// Read only for the bar: the shortcuts that focus it, and the keys that move through it while it has focus.
internal static class BarKeys
{
    private static readonly int[] navigation = [0x09, 0x0D, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x5D];

    // Win+T or Win+B
    internal static bool Shortcut() => (Down(0x5B) || Down(0x5C)) && (Down(0x54) || Down(0x42));

    internal static int Navigation()
    {
        int down = 0;
        for (int i = 0; i < navigation.Length; i++)
            if (Down(navigation[i]))
                down |= 1 << i;
        return down;
    }

    private static bool Down(int key) => Native.GetAsyncKeyState(key) < 0;
}

// Explorer often leaves the keyboard focus on the bar, for example after Start or
// Task View closes or a window is minimized. That alone is not use of the bar.
// A click on it or a key meant for it is, until the focus goes elsewhere.
internal sealed class FocusActivity
{
    private const int Handover = 500; // The focus follows a click or shortcut within this time.
    private long summoned = -Handover, active;
    private int down = -1;

    internal bool InUse { get; private set; }

    // The time since the bar was last used, or null while it is not in use.
    internal long? Sample(bool focused, bool held, bool clicked, bool shortcut, int keys, long now)
    {
        if (clicked || shortcut)
            summoned = now;
        // A key that was already down closed something else.
        bool pressed = (keys & ~down) != 0;
        bool began = !InUse;
        InUse = focused && (InUse || pressed || now - summoned < Handover);
        if (InUse && (began || held || clicked || shortcut || keys != 0))
            active = now;
        down = focused ? keys : -1;
        return InUse ? now - active : null;
    }
}
