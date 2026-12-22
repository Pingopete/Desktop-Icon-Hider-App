namespace DesktopIconHider;

// FocusedIdle is the time since the last click or key while the bar is in use, and null otherwise.
internal readonly record struct TaskbarInput(Point? Pointer, bool Hold, bool Fullscreen, bool OverApp = false,
    long? FocusedIdle = null);

// Off: the user turned it off. Waiting: Windows owns an untouched bar, and we
// try again on a schedule. Leased: every tick makes the bar match what we want.
// Only the user can leave this for Off. Trouble always ends in Waiting.
internal sealed class TaskbarFadeController(ITaskbarShell shell, string journalPath, string guardArgument,
    Func<TaskbarSnapshot, TaskbarInput> readInput) : IDisposable
{
    private enum State { Off, Waiting, Leased }
    private static readonly int[] Backoff = [300, 600, 1200, 2500, 5000];
    private const int StripGrace = 100, NativeRamp = 150;

    private readonly TaskbarFadeMap map = new();
    private FadePreferences preferences = new(1);
    private FrameClock? timer;
    private State state;

    // Waiting
    private TaskbarSnapshot? candidate;
    private long nextTry, warmupDeadline;
    private int attempt;
    private TaskbarWatchdog? failedGuard;
    private long guardRetry;
    private TaskbarSnapshot? fullscreenFor;

    // Leased
    private TaskbarLease? lease;
    private TaskbarWatchdog? watchdog;
    private byte alpha;
    private bool covered, parked, stripLit;
    private long leasedAt, nextLayout;
    private Retry styleRetry, alphaRetry, dockRetry, raiseRetry;
    private Task<TaskbarSnapshot?>? layout;
    private int layoutMisses;
    private ITaskbarStrip? strip;
    private TaskbarSnapshot? stripFor;
    private ITaskbarGradient? gradient;
    private TaskbarSnapshot? gradientFor;
    private int gradientFailures;
    private long gradientRetry, uncoveredAt;
    private long lookChangedAt;
    private bool renewAgain;
    private long lastPointerMotion;
    private Point? lastPointer;
    private long usedAt;
    private long refusedAt;
    private string traced = "";
    private long badSince;
    private bool badReported;

    internal string Status { get; private set; } = "";
    internal bool Active => state != State.Off;
    internal bool Suspended => state == State.Waiting;
    internal bool HasCachedArtwork => strip?.HasArtwork == true;
    internal event Action? StatusChanged;

    internal TaskbarFadeController() :
        this(new NativeTaskbar(), TaskbarWatchdog.JournalPath, "--restore-taskbar", TaskbarInputReader.ForDesktop()) { }

    internal void Configure(FadePreferences value)
    {
        if (preferences != value)
            map.Reset();
        preferences = value;
        if (!preferences.CacheIconArtwork)
            DropStrip();
        if (preferences.CacheIconArtwork || !preferences.LocalTaskbarFade)
            DropGradient();
    }

    internal bool Recover() => TaskbarWatchdog.RecoverAbandoned(journalPath, shell);

    internal string? Toggle(bool enabled)
    {
        if (enabled == Active)
            return null;
        if (!enabled)
            return Stop();
        attempt = 0;
        guardRetry = 0;
        fullscreenFor = null;
        Wait("Starting", Environment.TickCount64, delay: 0);
        timer = new FrameClock { Interval = 16 };
        timer.Tick += (_, _) => Update();
        timer.Start();
        return null;
    }

    // Explorer restart, display, power and foreground events call this. It
    // only brings the next check forward and never acts by itself.
    internal void Recheck()
    {
        nextLayout = 0;
        fullscreenFor = null;
        if (state != State.Waiting)
            return;
        attempt = Math.Min(attempt, 1);
        nextTry = Math.Min(nextTry, Environment.TickCount64 + 150);
    }

    // The theme or accent changed. Take a new picture once Explorer has repainted.
    internal void LookChanged()
    {
        lookChangedAt = Environment.TickCount64;
        renewAgain = true;
    }

    internal string Diagnose()
    {
        TaskbarSnapshot? snapshot = lease?.Original ?? shell.Read();
        return $"{state}: {Status}; alpha {alpha}; artwork {HasCachedArtwork}; covered {covered}; attempt {attempt}" +
            (snapshot is null ? "; no taskbar" : Environment.NewLine + shell.Describe(snapshot));
    }

    private void Update()
    {
        long now = Environment.TickCount64;
        if (lookChangedAt != 0 && now - lookChangedAt > 1500)
        {
            // Once more later, in case Explorer was not finished yet.
            lookChangedAt = renewAgain ? now + 2500 : 0;
            renewAgain = false;
            strip?.Renew();
        }
        if (state == State.Waiting && now >= nextTry)
            TryLease(now);
        else if (state == State.Leased)
            Maintain(now);
    }

    private void TryLease(long now)
    {
        // A covering app needs only the cheap check. The full read asks Explorer.
        if (fullscreenFor is { } paused)
        {
            if (readInput(paused).Fullscreen)
            {
                WarmStrip(paused, now, true, false);
                nextTry = now + 150;
                return;
            }
            fullscreenFor = null;
        }
        if (failedGuard is { Healthy: true })
        {
            Wait("Restoring the taskbar", now, 150);
            return;
        }
        // Without a taskbar, recovery cannot succeed either.
        if (shell.Read() is null)
        {
            Wait("Explorer's taskbar is not ready", now);
            return;
        }
        // No lease is held here, so a record of this process is a finished one.
        if (!TaskbarWatchdog.RecoverAbandoned(journalPath, shell, ownLeaseEnded: true))
        {
            Wait("A previous taskbar change still needs recovery", Environment.TickCount64);
            return;
        }
        failedGuard?.Dispose();
        failedGuard = null;
        if (shell.Read() is not { } next)
        {
            Wait("Explorer's taskbar is not ready", now);
            return;
        }
        if (!next.CanLease)
        {
            candidate = null;
            Wait(next.Conflict ? "Another taskbar or appbar is active" : "Waiting for a bottom taskbar on the primary display", now);
            return;
        }
        if (readInput(next).Fullscreen)
        {
            fullscreenFor = next;
            WarmStrip(next, now, true, false);
            Wait("Paused for a fullscreen app", now, 150);
            return;
        }
        if (candidate?.SameLayout(next) != true)
        {
            candidate = next;
            warmupDeadline = now + 1000;
            Wait("Checking the taskbar", now, 150);
            WarmStrip(next, now, true, false);
            return;
        }
        // Capture Explorer at its native brightness before dimming it.
        WarmStrip(next, now, true, false);
        if (strip is { HasArtwork: false } && now < warmupDeadline)
        {
            nextTry = now + 16;
            return;
        }
        if (now < guardRetry)
        {
            nextTry = guardRetry; // Recheck must not bring a blocking start forward.
            return;
        }
        watchdog = TaskbarWatchdog.Start(next, journalPath, guardArgument);
        if (watchdog is null)
        {
            guardRetry = Environment.TickCount64 + 10000;
            Wait("The taskbar recovery process did not start", Environment.TickCount64, 10000);
            return;
        }
        lease = new TaskbarLease(shell, next);
        if (lease.Acquire(() => watchdog.Healthy) is { } error)
        {
            Lose(error);
            return;
        }
        now = Environment.TickCount64;
        state = State.Leased;
        alpha = 0;
        covered = parked = stripLit = false;
        layout = null;
        layoutMisses = 0;
        leasedAt = now;
        nextLayout = now + 2000;
        styleRetry = alphaRetry = dockRetry = raiseRetry = default;
        badSince = refusedAt = 0;
        badReported = false;
        TaskbarLog.Write($"leased {next.Window.Handle:X} pid {next.Window.ProcessId} dock {next.Dock} autohide {next.AppBarState} " +
            string.Join(' ', next.Displays.Select(d => $"display {d.Handle:X} {d.Bounds}")));
        SetStatus("Active");
    }

    private void Maintain(long now)
    {
        TaskbarSnapshot original = lease!.Original;
        if (now - leasedAt > 5000)
            attempt = 0;
        if (shell.Observe(original.Window) is not { } bar)
        {
            Lose("Explorer replaced the taskbar");
            return;
        }
        if (watchdog?.Healthy != true)
        {
            Lose("The taskbar recovery process stopped");
            return;
        }
        if (LayoutChanged(original, now) is { } change)
        {
            Lose(change);
            return;
        }

        TaskbarInput input = readInput(original);
        if (input.Pointer != lastPointer)
        {
            lastPointer = input.Pointer;
            lastPointerMotion = now;
        }
        // At opacity 0 Windows finds the window below the bar, although the user sees the bar there.
        if (stripLit && alpha == 0 && input.Pointer is { } spot && original.Dock.Contains(spot))
            input = input with { OverApp = false };
        covered = input.Fullscreen;
        var (target, local) = Target(input, original, now);
        if (!covered || target != 0)
            parked = false;
        else if (!parked && alpha == 0)
        {
            shell.RestorePosition(original.Window, original.Hidden, wait: false); // where Windows keeps it. Once.
            parked = true;
        }

        // 1. Our layered style and our alpha are on the bar.
        if (!bar.Layered || bar.Alpha is null)
        {
            if (styleRetry.Due(now))
            {
                Trace($"repair layered style (ex={bar.ExtendedStyle:X})");
                if (bar.Layered || shell.SetLayered(original.Window, bar.ExtendedStyle, true))
                    shell.SetAlpha(original.Window, alpha);
            }
            if (styleRetry.Since != 0 && now - styleRetry.Since > 5000)
                Lose("Explorer keeps removing the taskbar opacity");
            return;
        }
        styleRetry.Good(now);
        if (bar.Alpha != alpha)
        {
            if (alphaRetry.Due(now))
            {
                Trace($"repair alpha {bar.Alpha} -> {alpha}");
                shell.SetAlpha(original.Window, alpha);
            }
        }
        else
            alphaRetry.Good(now);

        // 2. A bar that should be seen is in its dock and in front. The artwork
        // does not move with Explorer's slide, so only the front matters to it.
        bool placed = true;
        if (target != 0)
        {
            if (original.Hidden != original.Dock && bar.Bounds != original.Dock)
            {
                if (dockRetry.Due(now))
                    shell.EnsureDocked(original.Window, original.Dock);
            }
            else
                dockRetry.Good(now);
            if (!bar.InFront)
            {
                placed = false;
                if (raiseRetry.Due(now))
                {
                    if (raiseRetry.Attempts <= 3)
                        Trace($"raise bar (ex={bar.ExtendedStyle:X}, attempt {raiseRetry.Attempts})");
                    shell.Raise(original.Window);
                }
            }
            else
                raiseRetry.Good(now);
        }

        // 3. The bar is only made transparent while its artwork is confirmed over it.
        bool refresh = target != 0 && now - lastPointerMotion >= 250;
        WarmStrip(original, now, alpha == 255 && refresh, refresh);
        if (target != 0)
            strip?.Follow(now, now - lastPointerMotion < 500 && input.Pointer is { } pointer && original.Dock.Contains(pointer));
        timer!.Interval = target == 0 ? 16 : 8;
        bool wanted = target != 0 && local;
        bool artwork = wanted && placed && strip?.Present(map.Levels, now) == true;
        // Windows passes clicks through at 0. But at 1, HDR already lets bright icons shimmer
        // through along the whole bar, so not before the pointer is about to reach it.
        byte below = input.Pointer is { } at &&
            Rectangle.Inflate(original.Dock, original.Dock.Height, original.Dock.Height).Contains(at) ? (byte)1 : (byte)0;
        byte shown = artwork ? below : WithGradient(original, target, local && placed, input, now);
        if (!wanted || artwork || strip?.HasArtwork != true || refusedAt == 0 && alpha > 1)
            refusedAt = 0;
        else
        {
            // Lighting the whole bar for a moment is worse than showing the
            // last picture a little longer. Then blend over to the native bar.
            if (refusedAt == 0)
                refusedAt = now;
            long late = now - refusedAt - StripGrace;
            shown = late <= 0 ? Math.Max(alpha, below) : (byte)Math.Clamp(late * 255 / NativeRamp, Math.Min(alpha, target), target);
        }
        bool blending = refusedAt != 0 && shown < target;
        Apply(original, shown);
        stripLit = artwork || blending;
        if (!artwork && !blending)
            strip?.Hide(); // after the native bar took over, so neither is missing for a frame
        if (preferences.CacheIconArtwork && alpha > 1)
            map.ContinueFrom(alpha);
        Report(original, now, target != 0 && !blending && !(placed && alpha == shown && (artwork || bar.Bounds == original.Dock)));
        string picture = target == 0 ? "hidden" : artwork ? "strip" : blending ? "strip kept" : "native";
        string why = target == 0 || artwork || !preferences.CacheIconArtwork ? "" :
            wanted ? $": strip {(placed ? strip?.Refusal : "waits for the bar")}" : input.Hold ? "" : input.FocusedIdle is null ? ": fading" : ": bar in use";
        string state = $"{(covered ? "covered " : "")}{(input.Hold ? "hold " : "")}{(input.OverApp ? "overapp " : "")}{picture}";
        string after = target != 0 && !placed ? " UNPLACED" : "";
        // The reason alone can change on every frame, because the clock does not advance on each one.
        TraceState($"{state}{(input.FocusedIdle is null ? "" : "+")}{after}", state + why + after);
    }

    // Explorer has one opacity for the whole bar. Without cached artwork, live
    // layers dim its sides. If they fail, the whole bar fades evenly instead.
    private byte WithGradient(TaskbarSnapshot original, byte target, bool local, TaskbarInput input, long now)
    {
        if (preferences.CacheIconArtwork || !preferences.LocalTaskbarFade || state != State.Leased)
            return target;
        if (gradient is not null && (gradientFor!.Window != original.Window || gradientFor.Dock != original.Dock))
            DropGradient();
        // Hiding the layers would not release their graphics memory.
        if (!input.Fullscreen || target != 0)
            uncoveredAt = now;
        else if (now - uncoveredAt >= 1000)
            DropGradient();
        if (gradient is null && now >= gradientRetry && !input.Fullscreen)
        {
            gradient = shell.OpenGradient(original);
            gradientFor = original;
        }
        if (gradient is null)
            return target;
        if (!gradient.Update(local && target != 0 ? map : null))
        {
            DropGradient();
            gradientRetry = now + Math.Min(60000, 1000 << Math.Min(gradientFailures++, 6));
            Trace($"gradient failed {gradientFailures} times");
            return target;
        }
        if (!gradient.Ready)
            // Avoid flashing the full width while the layers load, except on the bar itself.
            return local && input.Pointer?.Y < original.Dock.Top ? (byte)0 : target;
        if (target != 0)
            gradientFailures = 0;
        return target;
    }

    // Every correction has had time to work and the bar is still wrong. Record
    // once what is on the screen, so the cause can be found afterwards.
    private void Report(TaskbarSnapshot original, long now, bool bad)
    {
        if (!bad)
        {
            if (badReported)
                Trace($"picture correct again after {now - badSince} ms");
            badSince = 0;
            badReported = false;
        }
        else if (badSince == 0)
            badSince = now;
        else if (!badReported && now - badSince > 500)
        {
            badReported = true;
            Trace("BAD PICTURE " + shell.Describe(original));
        }
    }

    // The one place that decides brightness. Local means the artwork may show it.
    private (byte Target, bool Artwork) Target(TaskbarInput input, TaskbarSnapshot original, long now)
    {
        if (!input.Hold && (input.Fullscreen || input.OverApp))
        {
            map.Reset();
            return (0, false);
        }
        // Keep sampling during clicks and menus, so the bar does not restart from black afterwards.
        var radius = FadeSettings.Radius(preferences.Multiplier, original.Primary.Bounds.Size, preferences.FullyVisibleReach);
        long? rested = SinceUse(input, original.Dock, now);
        byte whole = input.Hold ? (byte)255 : rested is { } idle
            ? IdleFade.Strength(idle, preferences.IdleFadeMilliseconds) : (byte)0;
        map.Sample(original.Dock, input.Pointer, radius, preferences.LocalTaskbarFade, preferences.TailMilliseconds,
            preferences.IdleFadeMilliseconds, now, preferences.SmoothingMilliseconds, whole);
        // Windows shows a bar in use itself, once the artwork has faded up to one brightness.
        // In HDR it would show a partial brightness differently from the artwork, so only the full one.
        bool native = map.Uniform && (whole != 0 || preferences.LocalTaskbarFade && alpha > 1) &&
            (map.Peak == 255 || !preferences.CacheIconArtwork || !HdrBlend.Active);
        return (map.Peak, !native && (preferences.LocalTaskbarFade || map.Peak < 255));
    }

    // Moving the pointer on a bar in use keeps it up, but does not wake one that has faded out.
    private long? SinceUse(TaskbarInput input, Rectangle dock, long now)
    {
        if (input.FocusedIdle is not { } idle)
        {
            usedAt = 0;
            return null;
        }
        if (lastPointerMotion == now && input.Pointer is { } at && dock.Contains(at) &&
            IdleFade.Strength(now - usedAt, preferences.IdleFadeMilliseconds) != 0)
            usedAt = now;
        usedAt = Math.Max(usedAt, now - idle);
        return now - usedAt;
    }

    // The full read asks Explorer and can take tens of milliseconds, so it runs elsewhere.
    private string? LayoutChanged(TaskbarSnapshot original, long now)
    {
        if (layout is { IsCompleted: true } read)
        {
            layout = null;
            TaskbarSnapshot? next = read.IsCompletedSuccessfully ? read.Result : null;
            _ = read.Exception;
            bool same = next?.SameLayout(original.WhileLeased) == true;
            // An unanswered read says nothing about the layout. Give it about five seconds.
            layoutMisses = same ? 0 : layoutMisses + (next is null ? 1 : 7);
            nextLayout = now + (same ? 2000 : 250);
            if (layoutMisses >= 20)
                return "Windows changed the taskbar or display layout";
        }
        if (layout is null && now >= nextLayout)
            layout = Task.Run(shell.Read);
        return null;
    }

    private void Apply(TaskbarSnapshot original, byte value)
    {
        if (value != alpha && shell.SetAlpha(original.Window, value))
            alpha = value;
    }

    private void WarmStrip(TaskbarSnapshot snapshot, long now, bool opaque, bool dimmed)
    {
        if (!preferences.CacheIconArtwork)
            return;
        if (stripFor is null || stripFor.Window != snapshot.Window || stripFor.Dock != snapshot.Dock)
        {
            DropStrip();
            strip = shell.OpenStrip(snapshot);
            stripFor = snapshot;
        }
        strip?.Warm(now, opaque, dimmed);
    }

    private void DropStrip()
    {
        strip?.Dispose();
        strip = null;
        stripFor = null;
    }

    private void DropGradient()
    {
        gradient?.Dispose();
        gradient = null;
        gradientFor = null;
    }

    private void Wait(string reason, long now, int? delay = null)
    {
        state = State.Waiting;
        nextTry = now + (delay ?? Backoff[Math.Min(attempt++, Backoff.Length - 1)]);
        if (timer is not null)
            timer.Interval = 16;
        SetStatus(reason);
    }

    private void Lose(string reason)
    {
        Trace("LOST: " + reason);
        Release(wait: false);
        candidate = null;
        Wait(reason, Environment.TickCount64);
    }

    private bool Release(bool wait)
    {
        map.Reset();
        strip?.Hide();
        gradient?.Hide();
        if (lease is not { } current)
            return true;
        lease = null;
        bool restored = current.Restore();
        if (watchdog is { } guard)
        {
            watchdog = null;
            restored = guard.Restored(restored, wait);
            if (restored)
                guard.Dispose();
            else
                failedGuard = guard;
        }
        Trace($"released restored={restored}");
        return restored;
    }

    private string? Stop()
    {
        timer?.Dispose();
        timer = null;
        state = State.Off;
        candidate = null;
        bool restored = Release(wait: true);
        DropStrip();
        DropGradient();
        SetStatus("Off");
        return restored ? null : "Windows changed the taskbar during recovery. The rollback record was kept.";
    }

    private void SetStatus(string text)
    {
        if (Status == text)
            return;
        Status = text;
        Trace($"{state}: {text}");
        StatusChanged?.Invoke();
    }

    private void TraceState(string state, string text)
    {
        if (traced == state)
            return;
        traced = state;
        Trace(text);
    }

    private static void Trace(string text) => TaskbarLog.Write(text);

    public void Dispose()
    {
        if (state != State.Off || lease is not null)
            Stop();
    }
}
