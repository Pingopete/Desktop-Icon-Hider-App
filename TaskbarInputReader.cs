namespace DesktopIconHider;

internal static class TaskbarInputReader
{
    internal static Func<TaskbarSnapshot, TaskbarInput> ForDesktop()
    {
        var coverage = new DesktopCoverage(includeMaximized: false);
        var focus = new FocusActivity();
        string? lastHold = null;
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
            if (hold != lastHold)
                TaskbarLog.Write($"hold: {hold ?? "none"}");
            if (covered != wasCovered)
                TaskbarLog.Write(covered ? $"covered by {coverage.Description}" : "no longer covered");
            (lastHold, wasCovered) = (hold, covered);
            return new(pointer, hold is not null, covered, overApp,
                focus.Sample(hold is null && foreground == snapshot.Window.Hwnd, pointer, inDock, Native.InputIdleTime(), now));
        };
    }

    private static bool PointsAtDesktop(Point point) =>
        Native.WindowClass(Native.GetAncestor(Native.WindowFromPoint(point), 2)) is "Progman" or "WorkerW";
}

// Keyboard use of the bar, or the pointer on it, counts as using it. Moving
// the pointer elsewhere on the desktop does not.
internal sealed class FocusActivity
{
    private long active, sampled;
    private bool focused;
    private Point? last;

    internal long? Sample(bool hasFocus, Point? pointer, bool inDock, long inputIdle, long now)
    {
        bool moved = pointer != last;
        last = pointer;
        if (hasFocus && !focused || moved && inDock)
            active = now;
        else if (!moved && inputIdle < now - sampled) // a key, button or wheel since the last sample
            active = now;
        sampled = now;
        focused = hasFocus;
        return hasFocus ? now - active : null;
    }
}
