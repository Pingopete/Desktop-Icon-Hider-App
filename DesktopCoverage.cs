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

    internal bool IsCovered(Rectangle scope, nint foreground, long now)
    {
        if (foreground != previousForeground || scope != previousScope || now >= nextScan)
        {
            previousScope = scope;
            previousForeground = foreground;
            var (desktop, _) = DesktopItems.FindExplorerList(requireVisibleIcons: false);
            if (desktop == 0)
                desktop = Native.GetShellWindow();
            covered = FindCoveringWindow(scope, desktop, includeMaximized) != 0;
            nextScan = now + 150;
        }
        return covered;
    }

    internal static nint FindCoveringWindow(Rectangle scope, nint desktop, bool includeMaximized)
    {
        var visited = new HashSet<nint>();
        for (nint window = Native.GetTopWindow(0); window != 0 && window != desktop && visited.Add(window);
             window = Native.GetWindow(window, Native.GwNext))
        {
            bool covers = includeMaximized
                ? FadeEffect.WindowCovers(scope, window, desktop, 0)
                : NativeTaskbarFullscreen(scope, window, desktop);
            if (covers)
                return window;
        }
        return 0;
    }

    internal static bool NativeTaskbarFullscreen(Rectangle scope, nint window, nint desktop) =>
        !IsZoomed(window) && FadeEffect.WindowCovers(scope, window, desktop, 0);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsZoomed(nint window);
}
