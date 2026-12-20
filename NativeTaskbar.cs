using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal readonly record struct TaskbarWindow(long Handle, int ProcessId, long StartedUtc, int Session, uint Dpi)
{
    internal nint Hwnd => (nint)Handle;
}

internal readonly record struct TaskbarDisplay(long Handle, Rectangle Bounds, Rectangle Work, bool Primary);

internal sealed record TaskbarSnapshot(TaskbarWindow Window, Rectangle Original, Rectangle Dock,
    int ExtendedStyle, uint AppBarState, TaskbarDisplay[] Displays, bool Conflict)
{
    internal const uint AutoHide = 1;
    internal TaskbarDisplay Primary => Displays.Single(display => display.Primary);
    internal Rectangle Reserved => Rectangle.FromLTRB(Primary.Bounds.Left, Primary.Bounds.Top,
        Primary.Bounds.Right, Dock.Top);

    internal bool SameTopology(TaskbarSnapshot other) =>
        Displays.Select(display => (display.Handle, display.Bounds, display.Primary))
            .SequenceEqual(other.Displays.Select(display => (display.Handle, display.Bounds, display.Primary)));

    internal bool SameSecondaryWork(TaskbarSnapshot other) =>
        Displays.Where(display => !display.Primary).SequenceEqual(other.Displays.Where(display => !display.Primary));

    internal bool CanLease => !Conflict && (ExtendedStyle & Native.WsExLayered) == 0 &&
        Dock.Width > 0 && Dock.Height > 0 && Dock.Height < Primary.Bounds.Height / 4 &&
        Dock.Left == Primary.Bounds.Left && Dock.Right == Primary.Bounds.Right &&
        Dock.Bottom == Primary.Bounds.Bottom && Original.Size == Dock.Size && Original.Left == Dock.Left &&
        Original.Top >= Dock.Top && Original.Top < Dock.Bottom &&
        ((AppBarState & AutoHide) != 0 ? Primary.Work == Primary.Bounds : Primary.Work == Reserved || Primary.Work == Primary.Bounds);
}

internal interface ITaskbarShell
{
    TaskbarSnapshot? Read();
    bool SetAutoHide(TaskbarWindow taskbar, uint state);
    bool SetWorkArea(Rectangle work);
    bool SetLayered(TaskbarWindow window, int expectedStyle, bool enabled);
    bool SetAlpha(TaskbarWindow window, byte alpha);
    bool ReadAlpha(TaskbarWindow window, out byte alpha);
    bool EnsureDocked(TaskbarWindow window, Rectangle dock);
    void RestorePosition(TaskbarWindow window, Rectangle original);
}

internal sealed class NativeTaskbar : ITaskbarShell
{
    private const int ExStyle = -20;
    private const uint AlphaFlag = 2;
    private const uint SwpNoSendChanging = 0x0400;
    private const uint NoPositionSideEffects = Native.SwpNoSize | Native.SwpNoActivate | 0x0004 | 0x0200 | SwpNoSendChanging;
    private const string MainClass = "Shell_TrayWnd";
    private const string SecondaryClass = "Shell_SecondaryTrayWnd";

    public TaskbarSnapshot? Read()
    {
        nint taskbar = Native.FindWindowEx(0, 0, MainClass, null);
        if (!TryIdentify(taskbar, out TaskbarWindow window) || !Native.TryGetWindowBounds(taskbar, out Rectangle actual))
            return null;

        var displays = new List<TaskbarDisplay>();
        bool available = EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
        {
            MonitorInfo info = new() { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(handle, ref info))
                return false;
            displays.Add(new(handle.ToInt64(), info.Bounds.Bounds, info.Work.Bounds, (info.Flags & 1) != 0));
            return true;
        }, 0);
        if (!available || displays.Count(display => display.Primary) != 1)
            return null;

        AppBarData dock = AppBar(taskbar);
        if (SHAppBarMessage(5, ref dock) == 0) // ABM_GETTASKBARPOS, ABE_BOTTOM
            return null;
        AppBarData state = AppBar(taskbar);
        uint mode = (uint)SHAppBarMessage(4, ref state); // ABM_GETSTATE
        bool conflict = dock.Edge != 3 || HasSecondaryBar() || HasOtherAutoHideBar(displays, taskbar);
        return new(window, actual, dock.Box.Bounds, Native.GetWindowLong(taskbar, ExStyle),
            mode, displays.OrderBy(display => display.Handle).ToArray(), conflict);
    }

    public bool SetAutoHide(TaskbarWindow expected, uint mode)
    {
        if (!SameWindow(expected))
            return false;
        AppBarData info = AppBar(expected.Hwnd);
        info.Parameter = (nint)mode;
        SHAppBarMessage(10, ref info); // ABM_SETSTATE is acknowledged separately by Read.
        return true;
    }

    public bool SetWorkArea(Rectangle work)
    {
        Native.Rect rectangle = Native.Rect.From(work);
        // Temporary session work area. Do not write the user profile. The
        // feasibility probe established the reservation without a broadcast.
        return SystemParametersInfo(0x002F, 0, ref rectangle, 0);
    }

    public bool SetLayered(TaskbarWindow window, int expectedStyle, bool enabled)
    {
        if (!SameWindow(window, requireDpi: enabled) ||
            Native.GetWindowLong(window.Hwnd, ExStyle) != expectedStyle)
            return false;

        int next = enabled ? expectedStyle | Native.WsExLayered : expectedStyle & ~Native.WsExLayered;
        Marshal.SetLastPInvokeError(0);
        nint previous = SetWindowLongPtr(window.Hwnd, ExStyle, next);
        return (previous != 0 || Marshal.GetLastPInvokeError() == 0) &&
            Native.GetWindowLong(window.Hwnd, ExStyle) == next;
    }

    public bool SetAlpha(TaskbarWindow window, byte alpha) =>
        Native.WindowProcess(window.Hwnd) == (uint)window.ProcessId &&
        Native.SetLayeredWindowAttributes(window.Hwnd, 0, alpha, AlphaFlag);

    public bool ReadAlpha(TaskbarWindow window, out byte alpha) =>
        Native.GetLayeredWindowAttributes(window.Hwnd, out uint key, out alpha, out uint flags) &&
        key == 0 && flags == AlphaFlag;

    public bool EnsureDocked(TaskbarWindow window, Rectangle dock)
    {
        if (!Native.TryGetWindowBounds(window.Hwnd, out Rectangle actual))
            return false;
        if (actual == dock)
            return true;
        if (actual.Size != dock.Size || actual.Left != dock.Left || actual.Top < dock.Top || actual.Top > dock.Bottom ||
            !SameWindow(window))
            return false;
        return Native.SetWindowPos(window.Hwnd, 0, dock.X, dock.Y, 0, 0, NoPositionSideEffects) &&
            Native.TryGetWindowBounds(window.Hwnd, out actual) && actual == dock;
    }

    public void RestorePosition(TaskbarWindow window, Rectangle original)
    {
        if (SameWindow(window) && Native.TryGetWindowBounds(window.Hwnd, out Rectangle current) &&
            current.Size == original.Size && current != original)
            Native.SetWindowPos(window.Hwnd, 0, original.X, original.Y, 0, 0, NoPositionSideEffects);
    }

    internal static bool HoldVisible(TaskbarWindow window, nint foreground)
    {
        if (foreground == window.Hwnd || Native.GetAncestor(foreground, 3) == window.Hwnd ||
            ShellCoverage.IsShellPopup(foreground))
            return true;
        uint thread = GetWindowThreadProcessId(window.Hwnd, out _);
        GuiThreadInfo gui = new() { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref gui) &&
            ((gui.Flags & 0x1C) != 0 || gui.Capture != 0);
    }

    internal static bool PointerOverApp(TaskbarSnapshot snapshot, Point point, nint foreground)
    {
        Rectangle dock = snapshot.Dock;
        // An app can occupy the full work area while the bar is hidden.
        // Reserve the actual screen edge as a way to open the native bar.
        if (point.Y == dock.Bottom - 1 && dock.Contains(point))
            return false;

        const uint rootWindow = 2, rootOwner = 3;
        nint root = Native.GetAncestor(Native.WindowFromPoint(point), rootWindow);
        if (root == snapshot.Window.Hwnd || Native.GetAncestor(root, rootOwner) == snapshot.Window.Hwnd ||
            ShellCoverage.IsShellPopup(root))
            return false;

        string windowClass = Native.WindowClass(root);
        if (Native.WindowProcess(root) != (uint)snapshot.Window.ProcessId)
            return true;
        if (windowClass is "TaskListThumbnailWnd" or "NotifyIconOverflowWindow" or "#32768")
            return false;
        if (windowClass is "Progman" or "WorkerW")
            return ShellCoverage.ForegroundOccludesPoint(foreground, point, root);
        return true;
    }

    internal static bool Fullscreen(Rectangle scope, nint foreground) =>
        DesktopCoverage.NativeTaskbarFullscreen(scope, foreground, Native.GetShellWindow());

    private static bool SameWindow(TaskbarWindow expected, bool requireDpi = true) =>
        TryIdentify(expected.Hwnd, out TaskbarWindow actual) &&
        actual with { Dpi = expected.Dpi } == expected && (!requireDpi || actual.Dpi == expected.Dpi);

    private static bool TryIdentify(nint handle, out TaskbarWindow window)
    {
        window = default;
        if (handle == 0 || handle != Native.FindWindowEx(0, 0, MainClass, null) || Native.WindowClass(handle) != MainClass)
            return false;

        uint owner = Native.WindowProcess(handle);
        if (owner == 0)
            return false;
        try
        {
            using Process process = Process.GetProcessById((int)owner);
            using Process self = Process.GetCurrentProcess();
            if (!process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                process.SessionId != self.SessionId)
                return false;
            uint dpi = GetDpiForWindow(handle);
            if (dpi == 0)
                return false;
            window = new(handle.ToInt64(), process.Id, process.StartTime.ToUniversalTime().Ticks, process.SessionId, dpi);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool HasSecondaryBar()
    {
        for (nint bar = Native.FindWindowEx(0, 0, SecondaryClass, null); bar != 0;
            bar = Native.FindWindowEx(0, bar, SecondaryClass, null))
        {
            if (Native.IsWindowVisible(bar))
                return true;
        }
        return false;
    }

    private static bool HasOtherAutoHideBar(IEnumerable<TaskbarDisplay> monitors, nint native)
    {
        foreach (TaskbarDisplay monitor in monitors)
        {
            for (uint edge = 0; edge < 4; edge++)
            {
                AppBarData data = AppBar(0);
                data.Edge = edge;
                data.Box = Native.Rect.From(monitor.Bounds);
                nint owner = (nint)SHAppBarMessage(11, ref data); // ABM_GETAUTOHIDEBAREX
                if (owner != 0 && (owner != native || !monitor.Primary || edge != 3))
                    return true;
            }
        }
        return false;
    }

    private static AppBarData AppBar(nint window) => new() { Size = (uint)Marshal.SizeOf<AppBarData>(), Window = window };

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        internal uint Size;
        internal nint Window;
        internal uint Callback, Edge;
        internal Native.Rect Box;
        internal nint Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal Native.Rect Bounds, Work;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal Native.Rect CaretBounds;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint parameter);

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint message, ref AppBarData data);
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorCallback callback, nint parameter);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint handle, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint param, ref Native.Rect rect, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint process);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
}
