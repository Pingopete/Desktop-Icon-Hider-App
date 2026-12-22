using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DesktopIconHider;

internal sealed record TaskbarJournal(Guid Token, int Parent, long ParentStartedUtc, TaskbarSnapshot Original,
    bool PreservedAutoHide = false);

internal sealed class TaskbarWatchdog : IDisposable
{
    private readonly string path;
    private readonly TaskbarJournal journal;
    private readonly EventWaitHandle completed;
    private readonly EventWaitHandle retry;
    private readonly Process process;

    private TaskbarWatchdog(string path, TaskbarJournal journal, EventWaitHandle completed,
        EventWaitHandle retry, Process process)
    {
        this.path = path;
        this.journal = journal;
        this.completed = completed;
        this.retry = retry;
        this.process = process;
    }

    internal static string JournalPath
    {
        get
        {
            using Process process = Process.GetCurrentProcess();
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopIconHider", $"taskbar-lease-{process.SessionId}.json");
        }
    }

    internal static TaskbarWatchdog? Start(TaskbarSnapshot original, string path, string guardArgument)
    {
        using Process self = Process.GetCurrentProcess();
        var journal = new TaskbarJournal(Guid.NewGuid(), self.Id, self.StartTime.ToUniversalTime().Ticks, original,
            PreservedAutoHide: true);
        Process? child = null;
        EventWaitHandle? completed = null;
        EventWaitHandle? retry = null;
        bool ownsJournal = false;
        bool started = false;
        try
        {
            WriteJournal(path, journal);
            ownsJournal = true;

            using var ready = NewEvent(journal, "ready");
            completed = NewEvent(journal, "done");
            retry = NewEvent(journal, "retry");
            child = Process.Start(new ProcessStartInfo
            {
                FileName = Environment.ProcessPath!,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { guardArgument, journal.Token.ToString("N") }
            });
            if (child is null || !ready.WaitOne(2300) || child.HasExited)
                return null;

            started = true;
            return new(path, journal, completed, retry, child);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            if (!started)
            {
                completed?.Set();
                child?.Dispose();
                completed?.Dispose();
                retry?.Dispose();
                if (ownsJournal)
                    Remove(path, journal.Token);
            }
        }
    }

    internal bool Healthy
    {
        get
        {
            try { return !process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal bool Restored(bool complete, bool wait = true)
    {
        if (complete)
        {
            Remove(path, journal.Token);
            completed.Set();
            return true;
        }

        retry.Set();
        return wait && process.WaitForExit(2600) && process.ExitCode == 0;
    }

    internal static int Run(Guid token, string path, ITaskbarShell shell, int timeout = Timeout.Infinite)
    {
        if (Read(path) is not { } journal || journal.Token != token)
            return 2;
        using Process? parent = ReadParent(journal);
        if (parent is null)
            return Recover(journal, path, shell) ? 0 : 1;

        try
        {
            using var ready = OpenEvent(journal, "ready");
            using var done = OpenEvent(journal, "done");
            using var retry = OpenEvent(journal, "retry");
            using var exited = new EventWaitHandle(false, EventResetMode.ManualReset);
            exited.SafeWaitHandle = new SafeWaitHandle(parent.SafeHandle.DangerousGetHandle(), ownsHandle: false);
            ready.Set();
            int signal = WaitHandle.WaitAny([done, exited, retry], timeout);
            return signal == 0 || Recover(journal, path, shell) ? 0 : 1;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return Recover(journal, path, shell) ? 0 : 1;
        }
    }

    internal static bool RecoverAbandoned(string path, ITaskbarShell shell, bool ownLeaseEnded = false)
    {
        if (!File.Exists(path))
            return true;
        if (Read(path) is not { } journal)
            return RemoveUnreadable(path, shell);
        using Process? owner = ReadParent(journal);
        // Our own journal may only be claimed by the controller, which knows
        // that it holds no lease and that the old recovery process has ended.
        return (owner is null || ownLeaseEnded && owner.Id == Environment.ProcessId) && Recover(journal, path, shell);
    }

    // A damaged record cannot say what to restore. If the bar carries none of
    // our changes, keeping the record would only block the fade for good.
    private static bool RemoveUnreadable(string path, ITaskbarShell shell)
    {
        try
        {
            if (shell.Read() is not { CanLease: true } || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(10))
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Recover(TaskbarJournal journal, string path, ITaskbarShell shell)
    {
        // Keep the original snapshot if a layout or shell change makes
        // restoration ambiguous. A later startup can check it again.
        if (Read(path)?.Token != journal.Token)
            return !File.Exists(path);
        var lease = new TaskbarLease(shell, journal.Original);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (lease.Restore(legacyAutoHide: !journal.PreservedAutoHide))
            {
                Remove(path, journal.Token);
                return true;
            }
            Thread.Sleep(140);
        }
        return false;
    }

    private static TaskbarJournal? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 16000)
                return null;
            var journal = JsonSerializer.Deserialize<TaskbarJournal>(File.ReadAllText(path));
            using Process self = Process.GetCurrentProcess();
            return journal is { Parent: > 0, ParentStartedUtc: > 0, Original.Displays: { Length: > 0 and <= 16 } } &&
                journal.Token != Guid.Empty && journal.Original.Window.Session == self.SessionId &&
                journal.Original.Displays.Count(display => display.Primary) == 1 && journal.Original.CanLease ? journal : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void WriteJournal(string path, TaskbarJournal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + journal.Token.ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, journal);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void Remove(string path, Guid token)
    {
        try
        {
            if (Read(path)?.Token == token)
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unremoved journal blocks another lease until recovery.
        }
    }

    private static Process? ReadParent(TaskbarJournal journal)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(journal.Parent);
            if (!process.HasExited && process.SessionId == journal.Original.Window.Session &&
                process.StartTime.ToUniversalTime().Ticks == journal.ParentStartedUtc)
                return process;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        process?.Dispose();
        return null;
    }

    private static EventWaitHandle NewEvent(TaskbarJournal journal, string name) =>
        new(false, EventResetMode.ManualReset, Name(journal, name));
    private static EventWaitHandle OpenEvent(TaskbarJournal journal, string name) =>
        EventWaitHandle.OpenExisting(Name(journal, name));
    private static string Name(TaskbarJournal journal, string name) =>
        $"Local\\DesktopIconHider.NativeTaskbar.{journal.Token:N}.{name}";

    public void Dispose()
    {
        process.Dispose();
        completed.Dispose();
        retry.Dispose();
    }
}
