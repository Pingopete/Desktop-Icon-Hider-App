using System.Diagnostics;

namespace DesktopIconHider;

internal static class ShellCoverage
{
    internal static bool IsOverPrimaryTaskbar(Point point)
    {
        nint root = Native.GetAncestor(Native.WindowFromPoint(point), 2);
        return root != 0 && root == Native.FindWindowEx(0, 0, "Shell_TrayWnd", null);
    }

    internal static bool ForegroundOccludesPoint(nint foreground, Point point, nint desktop)
    {
        if (IsShellFrame(foreground) || !Native.TryGetVisibleFrame(foreground, out Rectangle frame) || !frame.Contains(point))
            return false;
        // During Show Desktop the foreground handle can briefly still
        // belong to the game, even though Explorer is already in front.
        var visited = new HashSet<nint>();
        for (nint window = Native.GetWindow(desktop, Native.GwPrevious); window != 0 && visited.Add(window);
             window = Native.GetWindow(window, Native.GwPrevious))
        {
            if (window == foreground)
                return true;
        }
        return false;
    }

    internal static bool IsShellFrame(nint window)
    {
        string windowClass = Native.WindowClass(window);
        return windowClass is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ||
            IsShellPopup(window, windowClass) ||
            (windowClass == "CEF-OSC-WIDGET" && window != Native.GetForegroundWindow() &&
                IsOverlaySurface(windowClass, ProcessName(window)));
    }

    // NVIDIA can leave a monitor-sized surface above the desktop even while
    // its controls are closed. Do not count other Chromium windows as overlays.
    internal static bool IsOverlaySurface(string windowClass, string processName) =>
        windowClass == "CEF-OSC-WIDGET" && processName == "NVIDIA Overlay";

    internal static bool IsShellPopup(nint window) => IsShellPopup(window, Native.WindowClass(window));

    // Start, search and the notification flyouts belong to an open taskbar.
    // The touch keyboard and emoji panel do not.
    internal static bool IsShellFlyout(nint window) => IsShellPopup(window) && ProcessName(window) != "TextInputHost";

    private static bool IsShellPopup(nint window, string windowClass)
    {
        return IsSurfaceClass(windowClass) && IsSurface(windowClass, ProcessName(window));
    }

    private static string ProcessName(nint window)
    {
        int id = (int)Native.WindowProcess(window);
        if (id <= 0)
            return "";
        try
        {
            using Process process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    private static bool IsSurfaceClass(string windowClass) =>
        windowClass is "Windows.UI.Core.CoreWindow" or "Microsoft.UI.Content.DesktopChildSiteBridge" or
            "XamlExplorerHostIslandWindow" or "Windows.UI.Composition.DesktopWindowContentBridge";

    internal static bool IsSurface(string windowClass, string processName) =>
        IsSurfaceClass(windowClass) && processName is "StartMenuExperienceHost" or "ShellExperienceHost" or
            "SearchApp" or "SearchHost" or "SearchUI" or "TextInputHost" or "ShellHost";
}

