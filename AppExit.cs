using System.Diagnostics;

namespace DesktopIconHider;

/// <summary>
/// Lets "DesktopIconHider.exe --exit" close the running copy through the same path as the tray
/// menu's Exit, so the taskbar and icons are handed back to Windows before files are replaced.
/// </summary>
internal sealed class AppExit : IDisposable
{
    internal const string InstanceName = @"Local\DesktopIconHider";
    internal const int Closed = 0;
    internal const int Unsupported = 4;
    internal const int TimedOut = 5;
    private readonly EventWaitHandle request;
    private readonly RegisteredWaitHandle wait;

    /// <summary>Create on the UI thread, after the instance mutex is owned.</summary>
    internal AppExit(Action exit, string instance = InstanceName)
    {
        SynchronizationContext ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        request = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Exit");
        request.Reset(); // Another waiter can keep an earlier request alive.
        wait = ThreadPool.RegisterWaitForSingleObject(request, (_, _) => ui.Post(_ => exit(), null),
            null, Timeout.Infinite, executeOnlyOnce: true);
    }

    /// <summary>Asks the running copy to close, then waits until its main thread has finished restoring.</summary>
    internal static int Request(int timeoutMilliseconds, string instance = InstanceName)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            EventWaitHandle? request;
            while (!EventWaitHandle.TryOpenExisting(instance + ".Exit", out request))
            {
                if (!Mutex.TryOpenExisting(instance, out Mutex? running))
                    return Closed;
                running.Dispose();
                // A copy that is still starting owns the mutex before it creates the event.
                if (clock.ElapsedMilliseconds > 3000)
                    return Unsupported;
                Thread.Sleep(50);
            }

            using (request)
            {
                if (!Mutex.TryOpenExisting(instance, out Mutex? owner))
                    return Closed;
                using (owner)
                {
                    request.Set();
                    try
                    {
                        if (!owner.WaitOne((int)Math.Max(0, timeoutMilliseconds - clock.ElapsedMilliseconds)))
                            return TimedOut;
                    }
                    catch (AbandonedMutexException)
                    {
                        // Expected: Main ends while it still owns the mutex, after its cleanup.
                    }
                    owner.ReleaseMutex();
                    return Closed;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Unsupported; // For example, a copy started as administrator.
        }
    }

    public void Dispose()
    {
        wait.Unregister(null);
        request.Dispose();
    }
}
