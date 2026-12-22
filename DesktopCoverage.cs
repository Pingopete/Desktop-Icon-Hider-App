namespace DesktopIconHider;

// Win+D can put Explorer ahead of a borderless window without destroying
// the window or changing its bounds. The desktop's position in the stack
// determines which windows can actually cover it.
internal sealed class DesktopCoverage(bool includeMaximized)
{
    private Rectangle previousScope;
    private nint previousForeground;
    private long nextScan;
    private bool covered;
    private nint coveringWindow;

    // For the log only: the window class and program, never its title.
    internal string Description
    {
        get
        {
            string program = "?";
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)Native.WindowProcess(coveringWindow));
                program = process.ProcessName;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return $"{Native.WindowClass(coveringWindow)} ({program})";
        }
    }

    internal bool IsCovered(Rectangle scope, nint foreground, long now)
    {
        if (foreground != previousForeground || scope != previousScope || now >= nextScan)
        {
            previousScope = scope;
            previousForeground = foreground;
            List<nint> stack = WindowStack.Snapshot();
            nint desktop = FindDesktop(stack);
            // No desktop means Explorer is restarting or rearranging. Keep the last answer.
            if (desktop != 0)
            {
                coveringWindow = FindCoveringWindow(stack, scope, desktop, includeMaximized);
                covered = coveringWindow != 0 &&
                    (includeMaximized || !AnotherAppInFront(stack, coveringWindow, foreground, scope));
            }
            nextScan = now + 150;
        }
        return covered;
    }

    internal static nint FindDesktop(List<nint> stack)
    {
        foreach (nint window in stack)
            if (Native.WindowClass(window) is "Progman" or "WorkerW" && Native.IsWindowVisible(window) &&
                Native.FindWindowEx(window, 0, "SHELLDLL_DefView", null) is not 0 and var view &&
                Native.FindWindowEx(view, 0, "SysListView32", null) != 0)
                return window;
        return 0;
    }

    // A window the user is working in, in front of a borderless app, needs the taskbar like on any desktop.
    internal static bool AnotherAppInFront(List<nint> stack, nint app, nint foreground, Rectangle scope)
    {
        if (foreground == 0 || foreground == app || Native.WindowProcess(foreground) == Native.WindowProcess(app) ||
            ShellCoverage.IsShellFrame(foreground) || !Native.TryGetVisibleFrame(foreground, out Rectangle frame) ||
            !frame.IntersectsWith(scope))
            return false;
        int front = stack.IndexOf(foreground);
        return front >= 0 && front < stack.IndexOf(app);
    }

    internal static nint FindCoveringWindow(Rectangle scope, nint desktop, bool includeMaximized) =>
        FindCoveringWindow(WindowStack.Snapshot(), scope, desktop, includeMaximized);

    private static nint FindCoveringWindow(List<nint> stack, Rectangle scope, nint desktop, bool includeMaximized)
    {
        foreach (nint window in stack)
        {
            if (window == desktop)
                return 0;
            if (includeMaximized ? FadeEffect.WindowCovers(scope, window, desktop, 0) : NativeTaskbarFullscreen(scope, window, desktop))
                return window;
        }
        return 0;
    }

    internal static bool NativeTaskbarFullscreen(Rectangle scope, nint window, nint desktop) =>
        !IsZoomed(window) && FadeEffect.WindowCovers(scope, window, desktop, 0);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsZoomed(nint window);
}
