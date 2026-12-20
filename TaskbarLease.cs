using System.Diagnostics;

namespace DesktopIconHider;

internal sealed class TaskbarLease(ITaskbarShell shell, TaskbarSnapshot original)
{
    private const int Layered = Native.WsExLayered;
    private bool AutoHide => (original.AppBarState & TaskbarSnapshot.AutoHide) != 0;
    internal TaskbarSnapshot Original => original;

    internal string? Acquire(Func<bool>? guardHealthy = null)
    {
        if (guardHealthy?.Invoke() == false || shell.Read() is not { } before || !SameLeaseSite(before) ||
            !before.CanLease || before.AppBarState != original.AppBarState ||
            !SameStyle(before.ExtendedStyle, original.ExtendedStyle) || before.Primary.Work != original.Primary.Work)
            return "The primary taskbar or display layout changed before activation.";

        // Switching auto-hide off even briefly makes Explorer reflow the last
        // desktop grid row. Leave its reservation alone and move only the bar.
        if (before.Primary.Work != before.Primary.Bounds && !shell.SetWorkArea(before.Primary.Bounds))
            return "Windows rejected the full primary work area.";

        if (shell.Read() is not { } expanded || !SameLeaseSite(expanded) || expanded.Primary.Work != expanded.Primary.Bounds ||
            expanded.AppBarState != original.AppBarState || (!AutoHide && expanded.Original != original.Dock) ||
            !SameStyle(expanded.ExtendedStyle, original.ExtendedStyle))
            return "Explorer did not keep the taskbar docked over the full monitor.";

        if (guardHealthy?.Invoke() == false || !shell.SetLayered(original.Window, expanded.ExtendedStyle, true) || !shell.SetAlpha(original.Window, 0))
            return "Windows rejected the native taskbar opacity.";
        return Validate(0) ? null : "The taskbar or its work area changed during activation.";
    }

    internal bool Validate(byte alpha) =>
        shell.Read() is { } current && SameLeaseSite(current) &&
        current.AppBarState == original.AppBarState && (current.Original == current.Dock ||
            (AutoHide && alpha == 0 && current.Original.Size == current.Dock.Size && current.Original.Left == current.Dock.Left)) &&
        current.Primary.Work == current.Primary.Bounds &&
        SameStyle(current.ExtendedStyle, original.ExtendedStyle | Layered) &&
        shell.ReadAlpha(original.Window, out byte observed) && observed == alpha;

    // Explorer owns z-order and changes this bit as games gain or lose focus.
    private static bool SameStyle(int actual, int expected) =>
        ((actual ^ expected) & ~Native.WsExTopmost) == 0;

    internal bool CanResume(TaskbarSnapshot current) =>
        current.CanLease && SameLeaseSite(current) && current.AppBarState == original.AppBarState &&
        current.Primary.Work == original.Primary.Work && SameStyle(current.ExtendedStyle, original.ExtendedStyle);

    internal bool EnsureDocked() => !AutoHide || shell.EnsureDocked(original.Window, original.Dock);

    internal bool Apply(byte alpha) => (alpha == 0 || EnsureDocked()) && shell.SetAlpha(original.Window, alpha);

    internal bool Restore(bool legacyAutoHide = false)
    {
        TaskbarSnapshot? current = shell.Read();
        if (current is null)
            return false;

        bool sameWindow = current.Window with { Dpi = original.Window.Dpi } == original.Window;
        if (sameWindow && (current.ExtendedStyle & Layered) != 0)
        {
            // The lease added WS_EX_LAYERED. Explorer can independently
            // change topmost or other bits, so remove only our bit on the
            // original HWND and preserve the shell's current style.
            if (current.ExtendedStyle != (original.ExtendedStyle | Layered) &&
                !shell.ReadAlpha(original.Window, out _))
                return false;
            if (AutoHide && SameTopologyAndDock(current) && !current.Conflict && current.AppBarState == original.AppBarState &&
                (!Native.GetCursorPos(out Point position) || !original.Dock.Contains(position)))
                shell.RestorePosition(original.Window, original.Original);
            shell.SetAlpha(original.Window, 255);
            if (!shell.SetLayered(original.Window, current.ExtendedStyle, false))
                return false;
        }

        // Only pre-upgrade journals can own an auto-hide change. Respect an
        // independent user change made while this version was running.
        if (!legacyAutoHide && current.AppBarState != original.AppBarState)
            return !sameWindow || shell.Read() is { } clean && (clean.ExtendedStyle & Layered) == 0;

        if (!SameTopologyAndDock(current) || current.Conflict)
        {
            // A new monitor or appbar owns its present work area. Do not
            // apply old geometry across a topology, DPI, or ownership change.
            return current.AppBarState == original.AppBarState;
        }

        // Explorer may have restarted with the leased global auto-hide state.
        // Only the global state is restored to a replacement Explorer HWND,
        // and only on the same session, dock, and monitor layout.
        if (legacyAutoHide && current.AppBarState == (original.AppBarState & ~TaskbarSnapshot.AutoHide) && current.AppBarState != original.AppBarState &&
            !shell.SetAutoHide(current.Window, original.AppBarState))
            return false;

        if (!WaitFor(() => shell.Read() is { } state && SameTopologyAndDock(state) &&
            state.AppBarState == original.AppBarState))
            return false;
        if (!WaitFor(() => shell.Read() is { } state && SameTopologyAndDock(state) &&
            state.Primary.Work == original.Primary.Work))
        {
            if (shell.Read() is not { } remaining || !SameTopologyAndDock(remaining) || remaining.Conflict ||
                !original.SameSecondaryWork(remaining) ||
                (remaining.Primary.Work != remaining.Primary.Bounds && remaining.Primary.Work != remaining.Reserved) ||
                !shell.SetWorkArea(original.Primary.Work))
                return false;
        }

        if (sameWindow && original.Window.Dpi == current.Window.Dpi &&
            Native.GetCursorPos(out Point cursor) && !original.Dock.Contains(cursor))
            shell.RestorePosition(original.Window, original.Original);

        return shell.Read() is { } final && SameTopologyAndDock(final) && final.AppBarState == original.AppBarState &&
            final.Primary.Work == original.Primary.Work && original.SameSecondaryWork(final) &&
            (!sameWindow || (final.ExtendedStyle & Layered) == 0);
    }

    private bool SameLeaseSite(TaskbarSnapshot current) =>
        current.Window == original.Window && SameTopologyAndDock(current) && !current.Conflict &&
        original.SameSecondaryWork(current);

    private bool SameTopologyAndDock(TaskbarSnapshot current) =>
        current.Window.Session == original.Window.Session && current.Window.Dpi == original.Window.Dpi &&
        current.Dock == original.Dock && original.SameTopology(current);

    private static bool WaitFor(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (condition())
                return true;
            Thread.Sleep(40);
        } while (elapsed.ElapsedMilliseconds < 640);
        return false;
    }
}
