using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DesktopIconHider;

internal sealed class FrameClock : NativeWindow, IDisposable
{
    private const int TickMessage = 0x8000 + 23;
    private readonly System.Windows.Forms.Timer? fallback;
    private readonly EventWaitHandle? deadline;
    private readonly ManualResetEvent? stop;
    private readonly Thread? worker;
    private int pending;
    private int interval = 75;
    private bool disposed;

    internal event EventHandler? Tick;

    internal FrameClock()
    {
        CreateHandle(new CreateParams { Parent = (nint)(-3) });
        SafeWaitHandle timer = CreateWaitableTimerEx(0, null, 2, 0x00100002);
        if (timer.IsInvalid)
        {
            timer.Dispose();
            fallback = new System.Windows.Forms.Timer { Interval = interval };
            fallback.Tick += (_, _) => Tick?.Invoke(this, EventArgs.Empty);
            return;
        }

        deadline = new EventWaitHandle(false, EventResetMode.AutoReset);
        SafeWaitHandle defaultHandle = deadline.SafeWaitHandle;
        deadline.SafeWaitHandle = timer;
        defaultHandle.Dispose();
        stop = new ManualResetEvent(false);
        nint target = Handle;
        worker = new Thread(() => WaitForTicks(target)) { IsBackground = true, Name = "Desktop fade clock" };
    }

    internal int Interval
    {
        get => interval;
        set
        {
            if (interval == value)
                return;
            interval = value;
            if (fallback is not null)
                fallback.Interval = interval;
            else
                ArmDeadline();
        }
    }

    internal void Start()
    {
        if (fallback is not null)
        {
            fallback.Start();
            return;
        }

        worker!.Start();
        ArmDeadline();
    }

    private void ArmDeadline()
    {
        long due = -interval * 10_000L;
        SetWaitableTimer(deadline!.SafeWaitHandle, in due, interval, 0, 0, false);
    }

    private void WaitForTicks(nint target)
    {
        WaitHandle[] handles = [stop!, deadline!];
        while (WaitHandle.WaitAny(handles) == 1)
        {
            // Keep one outstanding invalidation, never a queue of old pointer samples.
            if (Interlocked.CompareExchange(ref pending, 1, 0) == 0 &&
                !PostMessage(target, TickMessage, 0, 0))
                Interlocked.Exchange(ref pending, 0);
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg != TickMessage)
        {
            base.WndProc(ref message);
            return;
        }

        try { Tick?.Invoke(this, EventArgs.Empty); }
        finally { Interlocked.Exchange(ref pending, 0); }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        fallback?.Dispose();
        if (stop is not null)
        {
            stop.Set();
            if (worker!.IsAlive)
                worker.Join();
            deadline!.Dispose();
            stop.Dispose();
        }
        DestroyHandle();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, nint completion, nint argument,
        bool resume);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
}

