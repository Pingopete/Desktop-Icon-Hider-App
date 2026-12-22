using System.Runtime.InteropServices;

namespace DesktopIconHider;

// Hints that Explorer, a display or the theme changed. Nothing depends on
// them: the fades also find out by themselves, only later.
internal sealed class ShellEvents : NativeWindow, IDisposable
{
    private const int SettingChange = 0x1A, DisplayChange = 0x7E, PowerBroadcast = 0x218, ThemeChanged = 0x31A, ColorChanged = 0x320;
    private static readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Action layout, look;

    internal ShellEvents(Action layout, Action look)
    {
        this.layout = layout;
        this.look = look;
        // Windows broadcasts these only to top-level windows. This one is never shown.
        CreateHandle(new CreateParams { Caption = "Desktop Icon Hider events", Style = unchecked((int)0x80000000), ExStyle = 0x80 });
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == taskbarCreated || message.Msg == DisplayChange ||
            message.Msg == PowerBroadcast && (message.WParam == 0x12 || message.WParam == 0x7)) // resumed
            layout();
        else if (message.Msg is ThemeChanged or ColorChanged ||
            message.Msg == SettingChange && message.LParam != 0 && Marshal.PtrToStringUni(message.LParam) == "ImmersiveColorSet")
            look();
        base.WndProc(ref message);
    }

    public void Dispose() => DestroyHandle();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
}
