namespace DesktopIconHider;

internal sealed class RevealHotkey : NativeWindow, IDisposable
{
    internal const int MessageId = 0x0312; // WM_HOTKEY
    internal const int Id = 1;
    internal const int Key = 0x49; // I
    internal const uint Modifiers = 0x01 | 0x02 | 0x04; // Alt, Ctrl, Shift
    internal const string DisplayName = "Ctrl+Alt+Shift+I";

    private readonly Action toggle;

    internal RevealHotkey(Action toggle, bool register)
    {
        this.toggle = toggle;
        CreateHandle(new CreateParams { Parent = (nint)(-3) }); // HWND_MESSAGE
        Registered = register && Native.RegisterHotKey(Handle, Id, Modifiers | 0x4000, Key); // MOD_NOREPEAT
    }

    internal bool Registered { get; }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == MessageId && message.WParam == Id &&
            (((long)message.LParam) & 0x00FF0007) == ((Key << 16) | Modifiers))
        {
            toggle();
            return;
        }

        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (Registered && Handle != 0)
            Native.UnregisterHotKey(Handle, Id);
        DestroyHandle();
    }
}

