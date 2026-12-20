using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunCoverOrderProbe(StringBuilder report)
    {
        var (desktop, _) = DesktopItems.FindExplorerList();
        Check(desktop != 0, "The Explorer desktop was unavailable.");
        Rectangle primary = Screen.PrimaryScreen!.Bounds;
        Check(DesktopCoverage.FindCoveringWindow(primary, desktop, true) == 0, "A window covers the primary desktop.");
        nint previous = Native.GetWindow(desktop, Native.GwPrevious);
        nint visible = previous;
        var visited = new HashSet<nint>();
        while (visible != 0 && !Native.IsWindowVisible(visible) && visited.Add(visible))
            visible = Native.GetWindow(visible, Native.GwPrevious);
        nint taskbar = Native.FindWindowEx(0, 0, "Shell_TrayWnd", null);
        report.AppendLine($"Explorer {Describe(desktop)}, previous {Describe(previous)}, previous visible {Describe(visible)}.");
        using var cover = new IconCover(new Rectangle(primary.Location, new Size(1, 1)), Color.MidnightBlue);
        Check(cover.SetOpacity(0), "Invisible cover could not be prepared.");
        foreach (var (name, after) in new (string, nint)[] { ("ordinary top", 0), ("nearest window", previous),
            ("nearest visible window", visible), ("taskbar", taskbar), ("topmost", -1), ("return to ordinary", -2) })
        {
            bool result = ProbeSetWindowPos(cover.Handle, after, 0, 0, 0, 0,
                Native.SwpNoSize | Native.SwpNoMove | Native.SwpNoActivate | Native.SwpShowWindow);
            int error = Marshal.GetLastPInvokeError();
            Application.DoEvents();
            bool immediate = IsAbove(cover.Handle, desktop);
            Thread.Sleep(90);
            Application.DoEvents();
            report.AppendLine($"{name}: {result} error {error}, above desktop {immediate}/{IsAbove(cover.Handle, desktop)}, " +
                $"topmost {(Native.GetWindowLong(cover.Handle, -20) & Native.WsExTopmost) != 0}, " +
                $"above taskbar {IsAbove(cover.Handle, taskbar)}, visible {Native.IsWindowVisible(cover.Handle)}, " +
                $"neighbor {Describe(Native.GetWindow(cover.Handle, Native.GwPrevious))}.");
        }
    }

    private static string Describe(nint window) => $"{Native.WindowClass(window)} hwnd {window} " +
        $"ex 0x{Native.GetWindowLong(window, -20):X}, visible {Native.IsWindowVisible(window)}";

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool ProbeSetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
