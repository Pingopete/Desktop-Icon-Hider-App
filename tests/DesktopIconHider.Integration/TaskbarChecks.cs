using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DesktopIconHider;

internal static partial class Integration
{
    private const string TaskbarFixtureHome = "DESKTOPICONHIDER_TEST_TASKBAR_DIRECTORY";

    private static void RunTaskbarLeaseChecks(StringBuilder report, string path)
    {
        CheckTaskbarSetting(report, path + ".settings.json");
        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "taskbar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using Process process = Process.GetCurrentProcess();
        var primary = new TaskbarDisplay(100, new Rectangle(0, 0, 3840, 2160), new Rectangle(0, 0, 3840, 2160), true);
        var secondary = new TaskbarDisplay(200, new Rectangle(3840, 486, 2560, 1440), new Rectangle(3840, 486, 2560, 1440), false);
        var original = new TaskbarSnapshot(new TaskbarWindow(1000, process.Id, process.StartTime.ToUniversalTime().Ticks, process.SessionId, 96),
            new Rectangle(0, 2158, 3840, 40), new Rectangle(0, 2120, 3840, 40), 0x88, 1, [primary, secondary], false);
        var shell = new FixtureTaskbar(Path.Combine(directory, "native.json"));
        shell.Write(new(original, 255, 0));
        string journal = Path.Combine(directory, "lease.json");

        Check(TaskbarWatchdog.RecoverAbandoned(journal, shell) && shell.State().Changes == 0,
            "An off-by-default launch changed the taskbar.");
        var lease = new TaskbarLease(shell, original);
        Check(lease.Acquire() is null && lease.Validate(0), "The fixture lease did not start hidden.");
        var radius = FadeSettings.Radius(6.7915933126400665, primary.Bounds.Size, 0.06);
        var local = new TaskbarFadeMap();
        var whole = new TaskbarFadeMap();
        var control = new VisibilityTail();
        var controlIdle = new IdleFade();
        int[] columns = [0, 33, 700, 720, 843, 1300, 1400, 1789, 2000, 2100, 3123, 3839];
        var samples = new List<byte>();
        long clock = 0;
        void Step(Point? pointer, int tail, int idle, int delta)
        {
            clock += delta;
            local.Sample(original.Dock, pointer, radius, true, tail, idle, clock);
            whole.Sample(original.Dock, pointer, radius, false, tail, idle, clock);
            if (pointer is Point outside && (outside.X < 0 || outside.X >= original.Dock.Width || outside.Y >= original.Dock.Bottom))
                pointer = null;
            byte strength = controlIdle.Sample(pointer, idle, clock);
            foreach (int x in columns.Append(-1))
            {
                int column = x == -1 ? pointer?.X ?? 0 : x;
                var rect = new Rectangle(column - 10, original.Dock.Top - 20, 20, 40);
                byte target = pointer is Point pos
                    ? (byte)(255 - radius.CoverOpacity(rect, new Point(pos.X, Math.Min(pos.Y, original.Dock.Top)))) : (byte)0;
                byte expected = control.Sample(new Rectangle(x, 0, 1, 1), FadeRadius.WithStrength(target, strength),
                    tail, clock, strength == 255);
                byte observed = x < 0 ? whole.Peak : local.Brightness[x];
                Check(expected == observed, $"Taskbar mismatch at {x}, {clock} ms: expected {expected}, got {observed}.");
                if (x >= 0 && local.Peak > 0)
                    Check(Math.Abs(local.Peak * (255 - local.Covers[x]) / 255d - expected) <= 0.51,
                        "Local peak and per-column cover did not reconstruct the shared curve.");
            }
            Check(whole.Brightness.Length == 1, "Whole bar created local regions.");
            samples.Add(whole.Peak);
        }
        for (int distance = (int)Math.Ceiling(radius.Outer) + 1; distance >= 0; distance--)
            Step(new Point(1400, original.Dock.Top - distance), 0, 0, 8);
        byte[] seen = samples.Distinct().ToArray();
        Check(seen.Length == 256 && seen.SequenceEqual(seen.Order()), "Shared fade range lost levels.");
        Step(new Point(0, original.Dock.Top + 12), 800, 3000, 20);
        Step(new Point(3123, original.Dock.Top), 800, 3000, 20);
        Check(local.Brightness[0] > 200 && local.Brightness[3123] == 255, "Moving lost the local tail.");
        Step(null, 800, 3000, 200);
        Step(new Point(3840, original.Dock.Top), 800, 3000, 650);
        Check(local.Peak == 0 && whole.Peak == 0, "Tail persisted outside the primary display.");
        for (int n = 0; n <= 56; n++)
            Step(new Point(700, original.Dock.Top - 20), 800, 3000, 100);
        Check(local.Peak == 0 && whole.Peak == 0, "Idle fade did not finish.");
        Step(new Point(701, original.Dock.Top - 20), 800, 3000, 1);
        Step(null, 0, 0, 1);
        Check(whole.Peak == 0 && local.Peak == 0, "Turning off the tail did not clear it.");
        int revision = local.Revision;
        Step(null, 0, 0, 100);
        Check(local.Revision == revision, "A stationary frame invalidated the taskbar masks.");
        CheckTaskbarSmoothing(original.Dock);
        report.AppendLine("PASS: both taskbar modes matched the icon curve, 256 levels, moving tail, idle fade, wake and cache reuse.");
        foreach (byte alpha in seen)
            Check(lease.Apply(alpha) && lease.Validate(alpha) && shell.State().Snapshot.Displays[1] == secondary,
                "Changing taskbar opacity also changed an owned work area.");
        Check(lease.Restore() && shell.State().Snapshot.Original == original.Original && shell.State().Snapshot.Primary == primary,
            "Graceful disable did not restore the original fixture work area and taskbar location.");

        shell.Write(new(original, 255, 0));
        Check(lease.Acquire() is null && lease.Apply(0), "Could not start the Explorer style-change fixture.");
        FixtureTaskbar.Record fullscreen = shell.State();
        shell.Write(fullscreen with { Snapshot = fullscreen.Snapshot with
        {
            ExtendedStyle = fullscreen.Snapshot.ExtendedStyle & ~Native.WsExTopmost
        } });
        Check(lease.Validate(0), "A z-order change alone should not disable the taskbar fade.");
        shell.Write(fullscreen with { Snapshot = fullscreen.Snapshot with
        {
            ExtendedStyle = fullscreen.Snapshot.ExtendedStyle & ~Native.WsExTopmost,
            AppBarState = original.AppBarState & ~TaskbarSnapshot.AutoHide,
            Original = original.Original
        } });
        Check(!lease.Validate(0) && lease.Restore(legacyAutoHide: true), "Legacy recovery stranded a transparent native taskbar.");
        Check(shell.State().Alpha == 255 &&
            shell.State().Snapshot.ExtendedStyle == (original.ExtendedStyle & ~Native.WsExTopmost) &&
            shell.State().Snapshot.AppBarState == original.AppBarState && shell.State().Snapshot.Primary == primary,
            "Rollback did not remove just the lease's layered style and preserve Explorer's updated style.");
        report.AppendLine("PASS: recovery restored visibility when Explorer changed auto-hide and the taskbar topmost bit during the lease.");

        shell.Write(new(original, 255, 0));
        Check(lease.Acquire() is null && lease.Apply(127) && shell.State().Snapshot.AppBarState == original.AppBarState &&
            shell.State().Snapshot.Primary.Work == primary.Work, "A fade altered the desktop grid reservation.");
        Check(shell.SetAutoHide(original.Window, 0) && !lease.Validate(127) && lease.Restore() &&
            shell.State().Snapshot.AppBarState == 0 && shell.State().Snapshot.Primary.Work == original.Reserved,
            "Recovery overrode a manual auto-hide change.");
        CheckTaskbarResume(report, shell, original, directory, journal);

        shell.Write(new(original with { Conflict = true }, 255, 0));
        Check(lease.Acquire() is not null && shell.State().Changes == 0,
            "A foreign bar was affected by lease startup.");

        shell.Write(new(original, 255, 0));
        Check(lease.Acquire() is null, "Could not set up the shell restart regression.");
        FixtureTaskbar.Record changed = shell.State();
        var replacement = original.Window with { Handle = 1005, StartedUtc = original.Window.StartedUtc + 1 };
        shell.Write(changed with { Snapshot = changed.Snapshot with { Window = replacement, ExtendedStyle = original.ExtendedStyle } });
        Check(!lease.Validate(255) && lease.Restore() && shell.State().Snapshot.Window == replacement &&
            shell.State().Snapshot.Primary == primary && shell.State().Snapshot.AppBarState == original.AppBarState,
            "A replacement Explorer instance did not return to the original global mode.");

        shell.Write(new(original, 255, 0));
        Check(lease.Acquire() is null, "Could not set up the display-change regression.");
        changed = shell.State();
        var relocated = secondary with { Bounds = secondary.Bounds with { Y = secondary.Bounds.Y + 10 } };
        shell.Write(changed with { Snapshot = changed.Snapshot with { Displays = [changed.Snapshot.Primary, relocated] } });
        int atChange = shell.State().Changes;
        Check(!lease.Validate(0) && lease.Restore() && shell.State().Snapshot.Displays[1] == relocated &&
            shell.State().Snapshot.ExtendedStyle == original.ExtendedStyle &&
            shell.State().Changes == atChange + 2,
            "A display change attempted to apply saved geometry to the new layout.");

        shell.Write(new(original, 255, 0));
        ProcessStartInfo command = new()
        {
            FileName = Environment.ProcessPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--taskbar-owner-fixture", directory }
        };
        command.Environment[TaskbarFixtureHome] = directory;
        using Process owner = Process.Start(command) ?? throw new InvalidOperationException("Test parent could not start.");
        try
        {
            Check(WaitForFixture(() => File.Exists(Path.Combine(directory, "owned-ready")), 4500) && !owner.HasExited,
                "The watchdog did not lease the isolated taskbar before the crash test.");
            Check(shell.State().Alpha == 38 && File.Exists(journal), "There was no live owned lease to recover.");
            owner.Kill();
            Check(owner.WaitForExit(2500), "The owned test parent did not exit.");
            Check(WaitForFixture(() => !File.Exists(journal), 5000), "The independent watchdog did not complete recovery.");
            FixtureTaskbar.Record final = shell.State();
            Check(final.Snapshot.Original == original.Original && final.Snapshot.Primary == primary &&
                final.Snapshot.Displays[1] == secondary && final.Snapshot.AppBarState == original.AppBarState &&
                final.Snapshot.ExtendedStyle == original.ExtendedStyle,
                "Watchdog restore did not match the original snapshot.");
        }
        finally
        {
            if (!owner.HasExited)
            {
                owner.Kill();
                owner.WaitForExit(2500);
            }
        }
        report.AppendLine("PASS: taskbar opacity curve and full-opacity dock, opt-in isolation, secondary display invariance, conflict rejection, " +
            "graceful disable, replacement Explorer handling, topology fail-closed, and separate-process recovery after forced owner termination.");
    }

    private static void CheckTaskbarSmoothing(Rectangle dock)
    {
        var radius = new FadeRadius(160);
        var near = new Point(dock.Left + 800, dock.Top);
        var next = new Point(near.X + 200, near.Y);
        foreach (bool local in new[] { false, true })
        {
            var map = new TaskbarFadeMap();
            int column = local ? near.X - dock.Left : 0;
            void Sample(Point? pointer, long now, int smoothing = 1000) =>
                map.Sample(dock, pointer, radius, local, 0, 0, now, smoothing);
            Sample(null, 0);
            Sample(near, 250);
            Check(map.Brightness[column] == 64, "Fade-in smoothing should begin immediately at the selected rate.");
            Sample(near, 1000);
            Check(map.Peak == 255, "A stationary pointer did not finish the fade-in.");
            Sample(local ? next : null, 1500);
            Check(map.Brightness[column] == 128 && (!local || map.Brightness[next.X - dock.Left] == 128),
                "Local columns did not track their own fade, or the whole bar did not fade out gradually.");
            Sample(null, 1510, smoothing: 0);
            Check(map.Peak == 0, "Disabling smoothing should apply the requested opacity immediately.");
        }
    }

    private static void CheckTaskbarResume(StringBuilder report, FixtureTaskbar shell, TaskbarSnapshot original, string directory, string journal)
    {
        string? previous = Environment.GetEnvironmentVariable(TaskbarFixtureHome);
        Environment.SetEnvironmentVariable(TaskbarFixtureHome, directory);
        try
        {
#if NATIVE_TASKBAR_FADE
            if (Native.GetShellWindow() == 0)
                CheckSavedTaskbarStartup(report, shell, original, directory, journal);
#endif
            shell.Write(new(original, 255, 0));
            var input = new TaskbarInput(null, false, false);
            using var controller = new TaskbarFadeController(shell, journal, "--taskbar-guard-fixture", _ => input);
            Check(controller.Toggle(true) is null && PumpUntil(() => shell.State().Alpha == 0),
                "The enabled taskbar was not hidden away from the edge.");
            var near = new Point(300, original.Dock.Top - 96);
            byte half = (byte)(255 - new FadeRadius(180).CoverAtDistance(96));
            foreach (bool local in new[] { false, true })
            {
                controller.Configure(new(1, TailMilliseconds: 2000, LocalTaskbarFade: local));
                input = new(near, false, false);
                Check(PumpUntil(() => shell.State().Alpha == half), "An exposed pointer did not fade in the bar.");
                input = input with { Hold = true, OverApp = true };
                Check(PumpUntil(() => shell.State().Alpha == 255), "An open menu was hidden by the window under the pointer.");
                input = input with { Hold = false, FocusedIdle = 0 };
                Check(PumpUntil(() => shell.State().Alpha == 0), "Hovering an app left the taskbar visible.");
                input = new(null, false, false);
                Thread.Sleep(25);
                Application.DoEvents();
                Check(shell.State().Alpha == 0, "Leaving the app brought back an old taskbar tail.");
                input = new(new Point(near.X, original.Dock.Bottom - 1), false, false);
                Check(PumpUntil(() => shell.State().Alpha == 255), "The bottom edge did not reopen the taskbar.");
            }
            report.AppendLine("PASS: both taskbar modes hide over apps, clear their tails and reopen at the edge.");
            foreach (bool local in new[] { false, true })
            {
                controller.Configure(new(1, IdleFadeMilliseconds: 1000, LocalTaskbarFade: local));
                input = new(null, false, false, FocusedIdle: 0);
                Check(PumpUntil(() => shell.State().Alpha == 255), "A newly focused taskbar was not shown.");
                input = input with { FocusedIdle = IdleFade.DelayMilliseconds + 500 };
                Check(PumpUntil(() => shell.State().Alpha == 128), "A focused taskbar skipped its idle fade.");
                input = input with { FocusedIdle = IdleFade.DelayMilliseconds + 1000 };
                Check(PumpUntil(() => shell.State().Alpha == 0), "A focused taskbar stayed lit without input.");
                input = input with { Hold = true };
                Check(PumpUntil(() => shell.State().Alpha == 255), "An open menu did not keep the taskbar visible.");
                input = input with { Hold = false };
                Check(PumpUntil(() => shell.State().Alpha == 0), "Closing the menu left an idle taskbar lit.");
                input = input with { FocusedIdle = 0 };
                Check(PumpUntil(() => shell.State().Alpha == 255), "New input did not wake the focused taskbar.");
                controller.Configure(new(1, IdleFadeMilliseconds: 0, LocalTaskbarFade: local));
                input = input with { FocusedIdle = 60000 };
                Thread.Sleep(60);
                Application.DoEvents();
                Check(shell.State().Alpha == 255, "Turning idle fade off did not keep the focused taskbar visible.");
            }
            report.AppendLine("PASS: a focused taskbar fades without input, wakes on input and stays open for menus in both modes.");
            controller.Configure(new(1));
            input = new(new Point(near.X, original.Dock.Bottom - 1), false, false);
            Check(PumpUntil(() => shell.State().Alpha == 255), "The taskbar did not return to pointer control.");
            input = input with { Fullscreen = true };
            Check(PumpUntil(() => shell.State().Alpha == 0 && shell.State().Snapshot.Original == original.Hidden) && !controller.Suspended &&
                File.Exists(journal), "Fullscreen did not put the leased bar out of the way.");
            int parked = shell.State().Changes;
            Thread.Sleep(200); Application.DoEvents();
            Check(shell.State().Changes == parked, "The bar was touched again during fullscreen.");
            input = new(new Point(300, original.Dock.Top - 96), false, false);
            Check(PumpUntil(() => shell.State().Alpha == half && shell.State().Snapshot.Original == original.Dock), "Returning from fullscreen did not reapply the fade.");
            shell.Write(shell.State() with { Alpha = 77 });
            Check(PumpUntil(() => shell.State().Alpha == half) && !controller.Suspended, "A shell opacity reset was not repaired in place.");
            report.AppendLine("PASS: taskbar resumes after a delayed appbar transition and a transient Explorer opacity reset.");
            input = input with { Fullscreen = true };
            Check(PumpUntil(() => shell.State().Alpha == 0) && controller.Toggle(false) is null && !controller.Active && !File.Exists(journal) &&
                shell.State().Alpha == 255, "Disabling during fullscreen left a lease.");
            shell.Write(new(original, 255, 0));
            Check(controller.Toggle(true) is null && controller.Suspended && !File.Exists(journal),
                "Starting during fullscreen changed the native taskbar.");
            shell.Write(new(original with { Conflict = true }, 255, 0));
            input = input with { Fullscreen = false };
            Thread.Sleep(400); Application.DoEvents();
            Check(controller.Active && controller.Suspended && !File.Exists(journal) && shell.State().Changes == 0,
                "An incompatible taskbar was modified on resume.");
            shell.Write(new(original, 255, 0));
            Check(PumpUntil(() => !controller.Suspended && File.Exists(journal)), "The fade did not return by itself.");
            report.AppendLine("PASS: topmost changes, fullscreen suspension, automatic fade resumption, manual disable and ownership changes.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(TaskbarFixtureHome, previous);
        }
    }

#if NATIVE_TASKBAR_FADE
    private static void CheckSavedTaskbarStartup(StringBuilder report, FixtureTaskbar shell, TaskbarSnapshot original,
        string directory, string journal)
    {
        string path = Path.Combine(directory, "startup.json");
        Check(FadeSettings.Save(path, new FadePreferences(1, FadeTaskbar: true), original.Primary.Bounds.Size),
            "Could not save the startup preference.");
        foreach (bool fullscreen in new[] { false, true })
        {
            shell.Write(new(original, 255, 0));
            var input = new TaskbarInput(new Point(300, original.Dock.Top - 96), false, fullscreen);
            var taskbar = new TaskbarFadeController(shell, journal, "--taskbar-guard-fixture", _ => input);
            using (var context = new HiderContext(path, registerHotkey: false, taskbarController: taskbar))
            {
                if (fullscreen)
                {
                    Thread.Sleep(300);
                    Check(PumpUntil(() => taskbar.Suspended) && shell.State().Changes == 0 && !File.Exists(journal),
                        "A normal launch over fullscreen touched the taskbar.");
                    input = input with { Fullscreen = false };
                }
                Check(PumpUntil(() => shell.State().Alpha == 255 - new FadeRadius(180).CoverAtDistance(96)) && taskbar.Active && File.Exists(journal),
                    "A normal launch with saved opt-in did not apply the gradient.");
            }
            Check(shell.State().Snapshot.AppBarState == original.AppBarState && !File.Exists(journal),
                "Closing the tray context left the taskbar modified.");
        }
        report.AppendLine("PASS: saved taskbar fade on two ordinary tray launches, including launch during fullscreen, resume at half opacity and exit.");
    }
#endif

    private static bool PumpUntil(Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < 3000)
        {
            Application.DoEvents();
            if (ready())
                return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static void CheckTaskbarSetting(StringBuilder report, string path)
    {
        var changes = new List<bool>();
        bool allow = true;
        Size display = new(3840, 2160);
        var profile = new FadePreferences(4.5, 500, 0.12, 2400);
        File.WriteAllText(path, """{"Multiplier":4.5,"TailMilliseconds":500,"FullyVisibleReach":0.12,"IdleFadeMilliseconds":2400,"FadeTaskbar":true,"TaskbarReach":744,"LocalTaskbarFade":true}""");
        var legacy = FadeSettings.Load(path, display, 1);
        Check(legacy == (profile with { FadeTaskbar = true }) && legacy.Mode == TaskbarMode.FollowCursor,
            "The old taskbar settings did not migrate to the shared profile.");
        SettingsForm Open(FadePreferences saved) => new(saved, display,
            updated => FadeSettings.Save(path, updated, display), toggleTaskbar: requested =>
            {
                changes.Add(requested);
                return allow ? null : "Isolated toggle refused.";
            });
        static ComboBox ModeFor(SettingsForm form) =>
            form.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ComboBox>().Single(list => list.AccessibleName == "Taskbar");
        using (var settings = Open(profile))
        {
            var mode = ModeFor(settings);
            var panel = settings.Controls.OfType<TableLayoutPanel>().Single();
            Check(mode.SelectedIndex == 0 && changes.Count == 0 && mode.Items.Count == 3 &&
                panel.Controls.OfType<TrackBar>().Count() == 5 && panel.Controls.OfType<CheckBox>().Count() == 1,
                "Expected one taskbar mode picker and five shared sliders.");
            mode.SelectedIndex = 1;
            Check(!File.ReadAllText(path).Contains("TaskbarReach"), "Obsolete taskbar distance persisted.");
            Check(FadeSettings.Load(path, display, 1) == (profile with { FadeTaskbar = true }),
                "Follow cursor did not persist independently of the icon controls.");
            panel.Controls.OfType<TrackBar>().Single(slider => slider.AccessibleName == "Fade-out tail").Value = 8;
            mode.SelectedIndex = 2;
            profile = profile with { TailMilliseconds = 800, LocalTaskbarFade = false };
            Check(FadeSettings.Load(path, display, 1) == (profile with { FadeTaskbar = true }) &&
                !File.ReadAllText(path).Contains("TaskbarReach"), "Whole bar or shared settings lost.");
        }
        using var reopened = Open(FadeSettings.Load(path, display, 1));
        var toggle = ModeFor(reopened);
        Check(toggle.SelectedIndex == 2 && changes.Count == 2, "Reopening Settings lost the taskbar mode.");
        toggle.SelectedIndex = 0;
        Check(FadeSettings.Load(path, display, 1) == profile, "Disabling was lost after a reload.");
        allow = false;
        toggle.SelectedIndex = 1;
        Check(toggle.SelectedIndex == 0 && changes.SequenceEqual(new[] { true, true, false, true }) &&
            FadeSettings.Load(path, display, 1) == profile, "A refused activation became a saved opt-in.");
        File.WriteAllText(path, """{"Multiplier":2.5,"TaskbarReach":32,"FadeTaskbar":true,"LocalTaskbarFade":false}""");
        Check(FadeSettings.Load(path, display, 1).Mode == TaskbarMode.WholeBar, "Legacy whole-bar setting was lost.");
        using var desktop = new FixtureWindow(new Rectangle(-100, -100, 20, 20), Color.Blue);
        Check(!ShellCoverage.IsShellPopup(desktop.Handle) &&
            !ShellCoverage.IsSurface("WorkerW", "explorer") &&
            ShellCoverage.IsOverlaySurface("CEF-OSC-WIDGET", "NVIDIA Overlay") &&
            !ShellCoverage.IsOverlaySurface("CEF-OSC-WIDGET", "OtherApp") &&
            !ShellCoverage.IsOverlaySurface("Chrome_WidgetWin_1", "NVIDIA Overlay") &&
            ShellCoverage.IsSurface("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost"),
            "The shell popup hold included a desktop window or lost Start.");
        report.AppendLine("PASS: taskbar opt-in, slider edit, profile reload, disable, refused activation and shell popup classification.");
    }

    private static bool WaitForFixture(Func<bool> condition, int ms)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < ms)
        {
            if (condition())
                return true;
            Thread.Sleep(30);
        }
        return false;
    }

    private static int TaskbarOwnerFixture(string directory)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(TaskbarFixtureHome), directory, StringComparison.Ordinal))
            return 2;
        var shell = new FixtureTaskbar(Path.Combine(directory, "native.json"));
        TaskbarSnapshot original = shell.State().Snapshot;
        string journal = Path.Combine(directory, "lease.json");
        using TaskbarWatchdog? guard = TaskbarWatchdog.Start(original, journal, "--taskbar-guard-fixture");
        if (guard is null)
            return 3;
        var lease = new TaskbarLease(shell, original);
        if (lease.Acquire() is not null || !lease.Apply(38))
        {
            guard.Restored(lease.Restore());
            return 4;
        }
        File.WriteAllText(Path.Combine(directory, "owned-ready"), "ready");
        Thread.Sleep(12000);
        guard.Restored(lease.Restore());
        return 0;
    }

    private static int TaskbarGuardFixture(string token)
    {
        string? directory = Environment.GetEnvironmentVariable(TaskbarFixtureHome);
        if (directory is null || !Guid.TryParseExact(token, "N", out Guid id))
            return 2;
        return TaskbarWatchdog.Run(id, Path.Combine(directory, "lease.json"), new FixtureTaskbar(Path.Combine(directory, "native.json")));
    }

    private sealed class FixtureTaskbar(string path) : ITaskbarShell
    {
        internal sealed record Record(TaskbarSnapshot Snapshot, byte Alpha, int Changes);
        internal Record State() => JsonSerializer.Deserialize<Record>(File.ReadAllText(path))!;
        internal void Write(Record record)
        {
            string temporary = path + "." + Environment.ProcessId;
            File.WriteAllText(temporary, JsonSerializer.Serialize(record));
            File.Move(temporary, path, overwrite: true);
        }
        public TaskbarSnapshot Read() => State().Snapshot;
        public bool SetAutoHide(TaskbarWindow window, uint mode)
        {
            Record current = State();
            TaskbarSnapshot old = current.Snapshot;
            if (window != old.Window)
                return false;
            bool auto = (mode & TaskbarSnapshot.AutoHide) != 0;
            Rectangle position = auto ? old.Dock with { Y = old.Primary.Bounds.Bottom - 2 } : old.Dock;
            Put(current, old with { AppBarState = mode, Original = position, Displays = WithWork(old, auto ? old.Primary.Bounds : old.Reserved) });
            return true;
        }
        public bool SetWorkArea(Rectangle work)
        {
            Record current = State();
            Put(current, current.Snapshot with { Displays = WithWork(current.Snapshot, work) });
            return true;
        }
        public bool SetLayered(TaskbarWindow window, int style, bool enabled)
        {
            Record current = State();
            if (window != current.Snapshot.Window || style != current.Snapshot.ExtendedStyle)
                return false;
            int updated = enabled ? style | Native.WsExLayered : style & ~Native.WsExLayered;
            Put(current, current.Snapshot with { ExtendedStyle = updated });
            return true;
        }
        public bool SetAlpha(TaskbarWindow window, byte alpha)
        {
            Record current = State();
            if (window != current.Snapshot.Window)
                return false;
            Write(current with { Alpha = alpha, Changes = current.Changes + 1 });
            return true;
        }
        public bool ReadAlpha(TaskbarWindow window, out byte alpha)
        {
            Record current = State();
            alpha = current.Alpha;
            return current.Snapshot.Window == window;
        }
        public bool EnsureDocked(TaskbarWindow window, Rectangle dock)
        {
            RestorePosition(window, dock);
            return State().Snapshot.Original == dock;
        }
        public void RestorePosition(TaskbarWindow window, Rectangle original, bool wait = true)
        {
            Record current = State();
            if (current.Snapshot.Window == window && current.Snapshot.Original != original)
                Put(current, current.Snapshot with { Original = original });
        }
        private void Put(Record current, TaskbarSnapshot snapshot) => Write(current with { Snapshot = snapshot, Changes = current.Changes + 1 });
        private static TaskbarDisplay[] WithWork(TaskbarSnapshot snapshot, Rectangle work) => snapshot.Displays.Select(display =>
            display.Primary ? display with { Work = work } : display).ToArray();
    }
}
