using System.Runtime.InteropServices;
using System.Text;

namespace DesktopIconHider;

internal static class Native
{
    internal const int WsExTransparent = 0x20;
    internal const int WsExLayered = 0x80000;
    internal const int WsExNoActivate = 0x08000000;
    internal const int WsExToolWindow = 0x80;
    internal const int WsExTopmost = 0x8;
    internal const int GwNext = 2;
    internal const int GwPrevious = 3;
    internal const int GwOwner = 4;
    internal const uint SwpNoActivate = 0x10;
    internal const uint SwpNoMove = 0x2;
    internal const uint SwpNoSize = 0x1;
    internal const uint SwpShowWindow = 0x40;

    internal static string WindowClass(nint handle)
    {
        var name = new StringBuilder(64);
        GetClassName(handle, name, name.Capacity);
        return name.ToString();
    }

    internal static bool TryGetVisibleFrame(nint handle, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (!IsWindowVisible(handle) || IsIconic(handle) ||
            (DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0))
            return false;

        if (DwmGetWindowAttribute(handle, 9, out Rect rect, Marshal.SizeOf<Rect>()) != 0 &&
            !GetWindowRect(handle, out rect))
            return false;

        bounds = rect.Bounds;
        return bounds.Width > 0 && bounds.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        internal int Left, Top, Right, Bottom;
        internal readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);

        internal static Rect From(Rectangle bounds) =>
            new() { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
    }

    internal static uint WindowProcess(nint handle)
    {
        GetWindowThreadProcessId(handle, out uint process);
        return process;
    }

    internal static bool TryGetWindowBounds(nint handle, out Rectangle bounds)
    {
        bool ok = GetWindowRect(handle, out Rect rect);
        bounds = rect.Bounds;
        return ok && bounds.Width > 0 && bounds.Height > 0;
    }

    internal delegate bool EnumWindow(nint handle, nint parameter);

    [DllImport("user32.dll")]
    internal static extern bool EnumChildWindows(nint handle, EnumWindow callback, nint parameter);

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(nint handle, out uint process);

    [DllImport("user32.dll")]
    internal static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    internal static extern nint GetTopWindow(nint parent);

    [DllImport("user32.dll")]
    internal static extern nint GetWindow(nint handle, int command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    internal static extern int GetWindowLong(nint handle, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint FindWindowEx(nint parent, nint previous, string windowClass, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    internal static extern bool IsWindow(nint handle);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    internal static extern nint GetAncestor(nint handle, uint flags);

    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(nint window);

    // The system value stays fixed while a process runs. Explorer's own window
    // follows a change of the display scale.
    internal static uint DesktopDpi(nint list) => GetDpiForWindow(list != 0 ? list : GetShellWindow()) is not 0 and var dpi ? dpi : GetDpiForSystem();

    // While a menu is open it owns the mouse, and Explorer highlights nothing new.
    internal static bool InMenuMode(nint window)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(GetWindowThreadProcessId(window, out _), ref info) && (info.Flags & 0x1C) != 0;
    }

    // The list captures the mouse for a selection marquee. An icon drag gives
    // the capture to OLE instead.
    internal static bool HasCapture(nint window)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(GetWindowThreadProcessId(window, out _), ref info) && info.Capture == window;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal Rect CaretArea;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    // Time since the last keyboard or pointer input in this session.
    internal static long InputIdleTime()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Time) : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        internal uint Size, Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    internal static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    internal static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint handle, out Rect rect);

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    internal static extern bool ShowWindow(nint handle, int command);

    [DllImport("user32.dll")]
    internal static extern bool SetLayeredWindowAttributes(nint handle, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")]
    internal static extern bool GetLayeredWindowAttributes(nint handle, out uint key, out byte alpha, out uint flags);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PaintStruct
    {
        internal nint Dc;
        internal int Erase;
        internal Rect Paint;
        internal int Restore, Update;
        private int reserved1, reserved2, reserved3, reserved4, reserved5, reserved6, reserved7, reserved8;
    }

    [DllImport("user32.dll")]
    internal static extern nint BeginPaint(nint handle, out PaintStruct paint);

    [DllImport("user32.dll")]
    internal static extern bool EndPaint(nint handle, in PaintStruct paint);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out Rect value, int bytes);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int bytes);

    [DllImport("oleacc.dll")]
    internal static extern int AccessibleChildren(Accessibility.IAccessible container, int childStart, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Struct, SizeParamIndex = 2)] object?[] children,
        out int obtained);

    [DllImport("oleacc.dll")]
    internal static extern int AccessibleObjectFromWindow(nint handle, uint objectId, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible accessible);
}
