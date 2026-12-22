namespace DesktopIconHider;

internal readonly record struct TaskbarInput(Point? Pointer, bool Hold, bool Fullscreen, bool OverApp = false);

internal sealed class TaskbarFadeController(ITaskbarShell shell, string journalPath, string guardArgument,
    Func<TaskbarSnapshot, TaskbarInput> readInput) : IDisposable
{
    private FrameClock? timer;
    private TaskbarLease? lease;
    private TaskbarLease? suspended;
    private TaskbarSnapshot? starting;
    private TaskbarWatchdog? watchdog;
    private long warmupDeadline;
    private long recheck;
    private long resumeAt;
    private long resumeDeadline;
    private long lastShellRetry;
    private long lastPointerMotion;
    private Point? lastPointer;
    private byte alpha = 255;
    private FadePreferences preferences = new(1);
    private TaskbarGradient? gradient;
    private TaskbarArtworkCache? cachedArtwork;
    private readonly TaskbarFadeMap map = new();

    internal void Configure(FadePreferences value)
    {
        if (preferences != value)
            map.Reset();
        preferences = value;
        if (!preferences.CacheIconArtwork)
        {
            cachedArtwork?.Dispose();
            cachedArtwork = null;
        }
        if (!preferences.LocalTaskbarFade || preferences.CacheIconArtwork)
        {
            gradient?.Dispose();
            gradient = null;
        }
    }

    internal TaskbarFadeController() : this(new NativeTaskbar(), TaskbarWatchdog.JournalPath, "--restore-taskbar", DesktopReader())
    {
    }

    internal static Func<TaskbarSnapshot, TaskbarInput> DesktopReader()
    {
        var coverage = new DesktopCoverage(includeMaximized: false);
        return snapshot =>
        {
            nint foreground = Native.GetForegroundWindow();
            bool covered = coverage.IsCovered(snapshot.Primary.Bounds, foreground, Environment.TickCount64);
            Point? pointer = Native.GetCursorPos(out Point position) ? position : null;
            bool overApp = pointer.HasValue && NativeTaskbar.PointerOverApp(snapshot, position, foreground);
            bool taskbarClick = pointer is Point point && snapshot.Dock.Contains(point) &&
                (Native.GetAsyncKeyState(1) < 0 || Native.GetAsyncKeyState(2) < 0) && ShellCoverage.IsOverPrimaryTaskbar(point);
            return new(pointer, taskbarClick || NativeTaskbar.HoldVisible(snapshot.Window, foreground), covered, overApp);
        };
    }

    internal bool Active => lease is not null || starting is not null || Suspended;
    internal bool HasCachedArtwork => cachedArtwork?.HasArtwork == true;
    internal bool Suspended => suspended is not null;
    internal event Action<string>? Stopped;
    internal event Action? SuspensionChanged;

    internal bool Recover() => TaskbarWatchdog.RecoverAbandoned(journalPath, shell);

    internal string? Toggle(bool enabled) => enabled ? Start() : Stop();

    private string? Start()
    {
        if (Active)
            return null;
        if (!Recover())
            return "A previous taskbar change still needs recovery. Windows taskbar fading is unavailable.";
        if (shell.Read() is not { CanLease: true } original)
            return "Taskbar fading requires the native bottom taskbar with no conflicting appbar or secondary taskbar.";
        if (readInput(original).Fullscreen)
        {
            suspended = new TaskbarLease(shell, original);
            WarmArtwork(original, Environment.TickCount64, canCapture: true);
        }
        else if (preferences.CacheIconArtwork && shell is NativeTaskbar)
        {
            // Capture Explorer at its native brightness, before leasing and
            // dimming it. The first hover never triggers initialization.
            long now = Environment.TickCount64;
            starting = original;
            warmupDeadline = now + 1000;
            WarmArtwork(original, now, canCapture: true);
        }
        else if (Acquire(original) is { } error)
            return error;

        timer = new FrameClock { Interval = Suspended ? 150 : 16 };
        timer.Tick += (_, _) => Update();
        timer.Start();
        return null;
    }

    private string? Acquire(TaskbarSnapshot original)
    {
        watchdog = TaskbarWatchdog.Start(original, journalPath, guardArgument);
        if (watchdog is null)
            return "Windows could not start the taskbar recovery process.";

        lease = new TaskbarLease(shell, original);
        if (lease.Acquire(() => watchdog.Healthy) is { } error)
            return Release() ?? error;

        alpha = 0;
        recheck = 0;
        return null;
    }

    private void Update()
    {
        long now = Environment.TickCount64;
        if (starting is { } preparing)
        {
            WarmArtwork(preparing, now, canCapture: true);
            if (preferences.CacheIconArtwork && !HasCachedArtwork && now < warmupDeadline)
                return;
            starting = null;
            if (readInput(preparing).Fullscreen)
            {
                suspended = new TaskbarLease(shell, preparing);
                timer!.Interval = 150;
                SuspensionChanged?.Invoke();
                return;
            }
            if (Acquire(preparing) is { } error)
            {
                StopWithStatus(error);
                return;
            }
        }
        if (suspended is { } waiting)
        {
            // A covering app keeps the effect suspended, but does not prevent
            // reading Explorer's unmodified taskbar for the next desktop visit.
            WarmArtwork(waiting.Original, now, canCapture: !HasCachedArtwork);
            if (readInput(waiting.Original).Fullscreen)
            {
                resumeAt = resumeDeadline = 0;
                return;
            }
            // Explorer can hide or move the appbar briefly during Win+D.
            // Keep Windows in control until the original lease is safe again.
            if (resumeAt == 0)
            {
                resumeAt = now + 300;
                resumeDeadline = now + 2100;
            }
            if (now < resumeAt)
                return;
            if (shell.Read() is not { } snapshot || !waiting.CanResume(snapshot))
            {
                if (now >= resumeDeadline)
                    StopWithStatus("Windows changed the taskbar or display layout. Re-enable fading in Settings.");
                return;
            }
            suspended = null;
            if (Acquire(snapshot) is { } error)
            {
                if (now < resumeDeadline && !File.Exists(journalPath))
                {
                    suspended = waiting;
                    resumeAt = now + 150;
                }
                else
                {
                    StopWithStatus(error);
                }
                return;
            }
            resumeAt = resumeDeadline = 0;
            SuspensionChanged?.Invoke();
        }

        if (lease is not { } current)
            return;
        TaskbarSnapshot original = current.Original;
        TaskbarInput input = readInput(original);
        // A native auto-hidden bar already leaves the full screen available.
        // Give it back during fullscreen use without losing the session opt-in.
        if (input.Fullscreen && (original.AppBarState & TaskbarSnapshot.AutoHide) != 0)
        {
            Suspend(current);
            return;
        }
        if (alpha != 0 && !current.EnsureDocked())
        {
            RetryShell("Windows could not keep the taskbar in its display area.");
            return;
        }
        if (now >= recheck)
        {
            recheck = now + 300;
            if (watchdog?.Healthy != true)
            {
                StopWithStatus("The taskbar recovery process stopped.");
                return;
            }
            if (!current.Validate(alpha))
            {
                RetryShell("Windows changed the taskbar or screen layout.");
                return;
            }
        }

        if (input.Pointer != lastPointer)
        {
            lastPointer = input.Pointer;
            lastPointerMotion = now;
        }

        byte target;
        if (input.OverApp || input.Fullscreen)
        {
            map.Reset();
            target = 0;
        }
        else if (input.Hold)
        {
            map.Reset();
            target = 255;
        }
        else
        {
            var radius = FadeSettings.Radius(preferences.Multiplier, original.Primary.Bounds.Size, preferences.FullyVisibleReach);
            map.Sample(original.Dock, input.Pointer, radius, preferences.LocalTaskbarFade, preferences.TailMilliseconds,
                preferences.IdleFadeMilliseconds, now, preferences.SmoothingMilliseconds);
            target = map.Peak;
        }
        // Keep the startup capture. Maintenance is only useful while the bar
        // is visible, and should not ask Explorer to paint during a sweep.
        bool refresh = target != 0 && now - lastPointerMotion >= 250;
        WarmArtwork(original, now, canCapture: alpha == 255 && refresh, refreshWhileDimmed: refresh);
        bool local = preferences.LocalTaskbarFade && target != 0 && !input.Hold && !input.Fullscreen;
        timer!.Interval = local || target is > 0 and < 255 ? 8 : 16;
        if (preferences.LocalTaskbarFade && !preferences.CacheIconArtwork && shell is NativeTaskbar && !input.Fullscreen)
            gradient ??= new TaskbarGradient(original);
        if (target == 0)
        {
            cachedArtwork?.Hide();
            if (gradient?.Update(null) == false)
            {
                StopWithStatus("Taskbar gradient unavailable. Select Whole bar to fade the entire taskbar.");
                return;
            }
            ApplyOpacity(0);
            return;
        }
        if (input.Hold || (!preferences.LocalTaskbarFade && target == 255))
        {
            if (ApplyOpacity(target))
            {
                cachedArtwork?.Hide();
                gradient?.Hide();
            }
            return;
        }
        if (preferences.CacheIconArtwork && shell is NativeTaskbar)
        {
            if (cachedArtwork?.Present(map.Brightness, now) == true)
            {
                // One alpha step keeps Explorer hit-testable through the
                // artwork. Windows resumes native painting during interaction.
                ApplyOpacity(1);
                return;
            }
            // Until a complete native frame is available, use Windows'
            // uniform fade. Copying the desktop would change its HDR colors.
            cachedArtwork?.Hide();
            ApplyOpacity(target);
            return;
        }
        if (gradient is not null)
        {
            if (!gradient.Update(local ? map : null))
            {
                StopWithStatus("Taskbar gradient unavailable. Select Whole bar to fade the entire taskbar.");
                return;
            }
            // Avoid flashing a full-width taskbar as the profile loads. Keep
            // shell menus and direct visits to the dock immediately usable.
            if (local && !gradient.Ready && input.Pointer?.Y < original.Dock.Top)
                target = 0;
        }
        ApplyOpacity(target);
    }

    private void WarmArtwork(TaskbarSnapshot snapshot, long now, bool canCapture, bool refreshWhileDimmed = false)
    {
        if (!preferences.CacheIconArtwork || shell is not NativeTaskbar)
            return;
        if (cachedArtwork?.Matches(snapshot) != true)
        {
            cachedArtwork?.Dispose();
            cachedArtwork = new TaskbarArtworkCache(snapshot);
        }
        cachedArtwork.Warm(now, canCapture, refreshWhileDimmed);
    }

    private bool ApplyOpacity(byte target)
    {
        if (target == alpha)
            return true;
        if (lease?.Apply(target) != true)
        {
            RetryShell("Windows stopped accepting taskbar opacity changes.");
            return false;
        }
        alpha = target;
        return true;
    }

    private void RetryShell(string reason)
    {
        long now = Environment.TickCount64;
        if (lease is not { } current || (lastShellRetry != 0 && now - lastShellRetry < 4000))
        {
            StopWithStatus(reason);
            return;
        }
        lastShellRetry = now;
        Suspend(current);
    }

    private void Suspend(TaskbarLease current)
    {
        if (Release(suspend: true) is { } error)
        {
            StopWithStatus(error);
            return;
        }
        suspended = current;
        resumeAt = resumeDeadline = 0;
        timer!.Interval = 150;
        SuspensionChanged?.Invoke();
    }

    private void StopWithStatus(string reason)
    {
        string? recoveryError = Stop();
        Stopped?.Invoke(recoveryError ?? reason);
    }

    private string? Stop()
    {
        timer?.Dispose();
        timer = null;
        starting = null;
        suspended = null;
        recheck = resumeAt = resumeDeadline = lastShellRetry = 0;
        return Release();
    }

    private string? Release(bool suspend = false)
    {
        map.Reset();
        if (suspend)
        {
            cachedArtwork?.Hide();
            gradient?.Hide();
        }
        else
        {
            cachedArtwork?.Dispose();
            cachedArtwork = null;
            gradient?.Dispose();
            gradient = null;
        }
        if (lease is not { } current)
            return null;

        lease = null;
        bool restored = current.Restore();
        if (watchdog is { } guard)
        {
            restored = guard.Restored(restored);
            guard.Dispose();
            watchdog = null;
        }
        return restored ? null : "Windows changed the taskbar during recovery. The rollback record was kept.";
    }

    public void Dispose() => Stop();
}
