using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopIconHider;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--exit"])
            return AppExit.Request(20000);
        ApplicationConfiguration.Initialize();
#if NATIVE_TASKBAR_FADE
        if (args is ["--restore-taskbar", var token] && Guid.TryParseExact(token, "N", out Guid guardToken))
            return TaskbarWatchdog.Run(guardToken, TaskbarWatchdog.JournalPath, new NativeTaskbar());
#endif
        if (args is ["--wallpaper-diagnostic", var output])
            return WallpaperDiagnostic.Save(output);
        if (args is ["--preview"])
        {
            using var preview = new PreviewForm();
            Application.Run(preview);
            return 0;
        }

        bool fadeTaskbarOnStartup = args is ["--fade-taskbar"];
#if !NATIVE_TASKBAR_FADE
        if (fadeTaskbarOnStartup)
            return 2;
#endif

        using var instance = new Mutex(true, AppExit.InstanceName, out bool firstInstance);
        if (!firstInstance)
            return fadeTaskbarOnStartup ? 3 : 0;

        using var trace = args is ["--trace-icons", var tracePath] ? File.CreateText(tracePath) : null;
        if (trace is not null)
            trace.AutoFlush = true;
#if NATIVE_TASKBAR_FADE
        TaskbarLog.Start(TaskbarLog.DefaultPath);
        TaskbarLog.Write($"started {Application.ProductVersion}");
#endif
        using var application = new HiderContext(fadeTaskbarOnStartup: fadeTaskbarOnStartup, iconTrace: trace);
        using var exit = new AppExit(application.ExitThread);
        Application.Run(application);
        return 0;
    }
}

internal sealed class HiderContext : ApplicationContext
{
    private const int ReadInterval = 950;
    private const int RetryInterval = 120;
    private const int LayoutResync = 15000;
    private const int MaxReadTime = 2500;
    private readonly DesktopLayoutCache layoutCache = new();
    private readonly FadeEffect effect = new();
#if NATIVE_TASKBAR_FADE
    private readonly TaskbarFadeController taskbar;
    private bool fadeTaskbarOnStartup;
    private string? taskbarError;
    private readonly ShellEvents events;
    private nint lastForeground;
    private string? TaskbarWaiting => taskbar.Suspended ? taskbar.Status : null;
#endif
    private readonly FrameClock timer = new();
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem status = new("Looking for desktop icons") { Enabled = false };
    private readonly ToolStripMenuItem pause = new("Show all icons");
    private readonly ToolStripMenuItem themes = new("Theme");
    private readonly RevealHotkey hotkey;
    private readonly TrayStatus trayStatus = new();
    private readonly string settingsPath;
    private FadePreferences preferences;
    private readonly DesktopDrag desktopDrag = new();
    private SettingsForm? settings;
    private Task<DesktopItems>? pending;
    private DesktopItems? snapshot;
    private Task<DesktopArtwork>? pendingArtwork;
    private DesktopItems? requestedArtworkLayout;
    private uint requestedArtworkDpi;
    private uint cachedArtworkDpi;
    private DesktopArtwork? cachedArtwork;
    private long hiddenSince, failedSince, stoppedSince; // the icon list, reads of it, and the live wallpaper
    private string? lastProblem;
    private long lastProblemAt;
    private long clearedAt = long.MinValue / 2;
    private long readStartedAt;
    private long nextRead;
    private int readGeneration;
    private uint readDpi;
    private uint snapshotDpi;
    private int generation;
    private bool paused;
    private bool covered, resting; // resting: the graphics memory is released
    private long coveredSince;
    private readonly DesktopCoverage coverage = new(includeMaximized: true);
    private readonly TextWriter? iconTrace;
    private readonly Func<Rectangle, bool, DesktopItems?, DesktopItems> readDesktop;
    private string? lastIconTrace;

    internal HiderContext(string? settingsFile = null, bool registerHotkey = true, bool fadeTaskbarOnStartup = false,
        TextWriter? iconTrace = null, Func<Rectangle, bool, DesktopItems?, DesktopItems>? readDesktop = null
#if NATIVE_TASKBAR_FADE
        , TaskbarFadeController? taskbarController = null
#endif
        )
    {
        this.iconTrace = iconTrace;
        this.readDesktop = readDesktop ?? DesktopItems.ReadPrimary;
        effect.Report = LogIcons;
        _ = Task.Run(HdrBlend.Prepare);
        settingsPath = settingsFile ?? FadeSettings.DefaultPath;
        Size initialDisplay = Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080);
        uint dpi = Native.GetDpiForSystem();
        preferences = FadeSettings.Load(settingsPath, initialDisplay, dpi == 0 ? 1.0 : dpi / 96.0);
        menu.Items.Add(new ToolStripMenuItem($"Desktop Icon Hider {Application.ProductVersion.Split('+')[0]}") { Enabled = false });
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add(pause);
        foreach (var (choice, name) in new[] { (ThemeChoice.Windows, "Use Windows setting"), (ThemeChoice.Light, "Light"), (ThemeChoice.Dark, "Dark") })
            themes.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => ChooseTheme(choice)) { Tag = choice });
        menu.Items.Add(themes);
        ShowTheme();
        SystemEvents.UserPreferenceChanged += WindowsPreferenceChanged;
#if NATIVE_TASKBAR_FADE
        menu.Items.Add("Copy taskbar diagnostics", null, (_, _) => CopyDiagnostics());
#endif
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        pause.Click += (_, _) => ToggleReveal();
        hotkey = new RevealHotkey(ToggleReveal, registerHotkey);
        if (hotkey.Registered)
            pause.ShortcutKeyDisplayString = RevealHotkey.DisplayName;

        tray = new NotifyIcon
        {
            Text = $"Desktop Icon Hider {Application.ProductVersion.Split('+')[0]}",
            Icon = LoadIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseDoubleClick += (_, click) =>
        {
            if (click.Button == MouseButtons.Left)
                OpenSettings();
        };
#if NATIVE_TASKBAR_FADE
        taskbar = taskbarController ?? new TaskbarFadeController();
        taskbar.Configure(preferences);
        this.fadeTaskbarOnStartup = fadeTaskbarOnStartup || preferences.FadeTaskbar;
        taskbar.StatusChanged += () => settings?.ShowTaskbarState(TaskbarWaiting);
        events = new ShellEvents(taskbar.Recheck, taskbar.LookChanged);
        if (!taskbar.Recover())
        {
            taskbarError = "Previous taskbar change needs recovery.";
            ShowStatus(taskbarError, immediate: true);
        }
#endif
        timer.Tick += (_, _) => Tick();
        timer.Start();
    }

    private static Icon LoadIcon()
    {
        using Stream? icon = typeof(HiderContext).Assembly.GetManifestResourceStream("DesktopIconHider.ico");
        return icon is null ? SystemIcons.Application : new Icon(icon, SystemInformation.SmallIconSize);
    }

    private void ToggleReveal()
    {
        paused = !paused;
        pause.Text = paused ? "Resume fading" : "Show all icons";
        ClearSnapshot(paused ? "paused" : "resumed");
        desktopDrag.Reset();
        nextRead = 0;
        ShowStatus(paused ? "Showing all icons" : "Looking for desktop icons", immediate: true);
    }

    private void ChooseTheme(ThemeChoice choice)
    {
        preferences = preferences with { Theme = choice };
        if (!FadeSettings.Save(settingsPath, preferences, Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080)))
            ShowStatus("Windows could not save these settings.", immediate: true);
        ShowTheme();
    }

    private void ShowTheme()
    {
        foreach (ToolStripMenuItem item in themes.DropDownItems)
            item.Checked = item.Tag is ThemeChoice choice && choice == preferences.Theme;
        AppTheme.Apply(menu, AppTheme.IsDark(preferences.Theme));
        settings?.ShowTheme(preferences.Theme);
    }

    private void WindowsPreferenceChanged(object sender, UserPreferenceChangedEventArgs change)
    {
        if (change.Category is UserPreferenceCategory.General or UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)
            ShowTheme();
    }

    private void OpenSettings()
    {
        if (settings is null)
        {
            Size display = Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080);
            settings = new SettingsForm(preferences, display, updated =>
            {
                if (preferences.CacheIconArtwork != updated.CacheIconArtwork)
                {
                    generation++;
                    nextRead = 0;
                    if (!updated.CacheIconArtwork)
                    {
                        cachedArtwork = null;
                        effect.SetArtwork(null);
                        requestedArtworkLayout = null;
                    }
                }
                bool restyle = preferences.Theme != updated.Theme;
                preferences = updated;
                if (restyle)
                    ShowTheme();
#if NATIVE_TASKBAR_FADE
                taskbar.Configure(updated);
#endif
                return FadeSettings.Save(settingsPath, updated, Screen.PrimaryScreen?.Bounds.Size ?? display);
            }
#if NATIVE_TASKBAR_FADE
            , taskbar.Active, ToggleTaskbarFade
#endif
            );
#if NATIVE_TASKBAR_FADE
            if (taskbarError is not null)
                settings.TaskbarStopped(taskbarError);
            else
                settings.ShowTaskbarState(TaskbarWaiting);
#endif
            settings.FormClosed += (_, _) => settings = null;
            settings.Show();
        }
        else
        {
            settings.Activate();
        }
    }

#if NATIVE_TASKBAR_FADE
    private void CopyDiagnostics()
    {
        string text = $"Desktop Icon Hider {Application.ProductVersion}{Environment.NewLine}{taskbar.Diagnose()}{Environment.NewLine}{TaskbarLog.Recent()}";
        try { Clipboard.SetText(text); }
        catch (ExternalException) { ShowStatus("The clipboard is in use. Try again.", immediate: true); }
    }

    private string? ToggleTaskbarFade(bool enable)
    {
        taskbarError = taskbar.Toggle(enable);
        if (taskbarError is not null)
            ShowStatus(taskbarError, immediate: true);
        else
            settings?.ShowTaskbarState(TaskbarWaiting);
        return taskbarError;
    }
#endif

    private void Tick()
    {
#if NATIVE_TASKBAR_FADE
        if (fadeTaskbarOnStartup)
        {
            fadeTaskbarOnStartup = false;
            ToggleTaskbarFade(true);
        }
        if (Native.GetForegroundWindow() is var active && active != lastForeground)
        {
            lastForeground = active;
            taskbar.Recheck();
        }
#endif
        if (paused)
            return;

        Screen? screen = Screen.PrimaryScreen;
        if (screen is null)
        {
            ClearSnapshot("no primary display");
            ShowStatus("Primary display unavailable");
            return;
        }

        Rectangle monitor = screen.Bounds;
        settings?.UpdateDisplay(monitor.Size);
        Rectangle scope = screen.WorkingArea;
        uint dpi = Native.DesktopDpi(snapshot?.List ?? 0);
        double scale = dpi == 0 ? 1.0 : dpi / 96.0;
        long now = Environment.TickCount64;
        nint foreground = Native.GetForegroundWindow();
        bool desktopCovered = coverage.IsCovered(scope, foreground, now);
        bool desktopReturned = covered && !desktopCovered;
        if (desktopCovered)
        {
            TraceIcons("suspended for a covering window");
            if (!covered)
            {
                coveredSince = now;
                resting = false;
                desktopDrag.Reset();
                settling.Clear();
                wasDragging = false;
                generation++;
                nextRead = 0;
                if (!effect.MaskAll())
                    ClearSnapshot("could not mask a covered desktop");
            }
            covered = true;
            timer.Interval = 30;
            if (!effect.FollowWallpaper())
                TraceIcons("wallpaper view not available");
            // Not for a quick look at another window.
            if (!resting && now - coveredSince >= 1000)
            {
                effect.Rest();
                resting = true;
            }
            ShowStatus("Icon fade paused while the desktop is covered");
            if (!preferences.CacheIconArtwork)
                return;
        }

        if (snapshot is { } current)
        {
            string? changed = current.Monitor != monitor || snapshotDpi != dpi ? "display changed" :
                !Native.IsWindow(current.List) ? "Explorer window closed" : null;
            if (Native.IsWindowVisible(current.List))
                hiddenSince = 0;
            else if (!Tolerate(ref hiddenSince, "icon list hidden", now))
                changed ??= "icon list hidden";
            // The covers for a live wallpaper copy the screen, so they stay right while
            // Wallpaper Engine changes its window. The next reads find the new one.
            if (hiddenSince != 0 || !(desktopCovered && resting) && current.Live?.StillAvailable() == false)
                nextRead = Math.Min(nextRead, now + (hiddenSince == 0 && current.Live!.HostAvailable() ? ReadInterval : RetryInterval));
            if (changed is not null)
            {
                ClearSnapshot(changed);
                nextRead = 0;
            }
        }

        if (desktopReturned)
        {
            covered = false;
            effect.PlaceMasks();
            nextRead = 0;
            // Nothing was tried in the meantime, so an old failure does not count.
            hiddenSince = failedSince = stoppedSince = 0;
        }

        // Behind an app the new scope is not applied yet, and the icons are read again afterwards.
        if (snapshot is not null && scope != lastScope && !desktopCovered)
            layoutCache.Invalidate(now);

        bool updated = false;
        if (pending is { IsCompleted: true } read)
        {
            pending = null;
            bool relevant = readGeneration == generation && readDpi == dpi && now - readStartedAt <= MaxReadTime;
            if (read.IsCompletedSuccessfully && relevant && read.Result.Monitor == monitor)
            {
                if (read.Result.Unavailable is { } reason)
                {
                    if (Tolerate(ref failedSince, reason, now) || snapshot is not null && layoutCache.Editing && reason == DesktopItems.DetailsUnavailable)
                        nextRead = now + RetryInterval;
                    else
                    {
                        TraceIcons($"snapshot unavailable: {reason}");
                        ClearSnapshot(reason);
                        if (!desktopCovered)
                            ShowStatus(reason, immediate: read.Result.WallpaperBlocked);
                    }
                }
                else if (read.Result.Live is null && snapshot?.Live is not null &&
                    Tolerate(ref stoppedSince, "live wallpaper not found", now))
                {
                    failedSince = 0;
                    nextRead = now + RetryInterval;
                }
                else if (Native.IsWindowVisible(read.Result.List))
                {
                    snapshot = read.Result;
                    if (readStartedAt > settleFrom)
                        settling.Clear();
                    snapshotDpi = dpi;
                    failedSince = stoppedSince = 0;
                    layoutCache.Bind(snapshot.List, snapshot.Selected);
                    nextRead = now + (desktopCovered && resting || layoutCache.Watching && snapshot.Live is not null ?
                        LayoutResync : ReadInterval);
                    updated = true;
                }
            }
            else if (read.IsFaulted && relevant)
            {
                if (Tolerate(ref failedSince, "icon read failed", now))
                    nextRead = now + RetryInterval;
                else
                {
                    ClearSnapshot("icon read failed");
                    if (!desktopCovered)
                        ShowStatus(DesktopItems.DetailsUnavailable);
                }
            }
            _ = read.Exception;
        }

        if (pending is null && (now >= nextRead || layoutCache.RefreshDue(now)))
        {
            layoutCache.Reading();
            readStartedAt = now;
            readGeneration = generation;
            readDpi = dpi;
            nextRead = now + ReadInterval;
            bool includeNames = preferences.CacheIconArtwork;
            DesktopItems? previous = snapshot;
            pending = Task.Run(() => readDesktop(monitor, includeNames, previous));
        }

        if (snapshot is null)
        {
            if (!desktopCovered)
                timer.Interval = 75;
            return;
        }

        if (desktopCovered)
        {
            UpdateArtwork(snapshot, dpi == 0 ? 96 : dpi, layoutUpdated: false, applyArtwork: false);
            return;
        }

        bool layoutUpdated = updated || desktopReturned || lastScope != scope || lastScale != scale;
        if (layoutUpdated)
        {
            if (!effect.Update(snapshot, scope, scale))
            {
                TraceIcons($"layout update failed: {effect.Failure}");
                ClearSnapshot($"layout update failed: {effect.Failure}");
                nextRead = now + ReadInterval;
                ShowStatus("Desktop wallpaper cover unavailable");
                return;
            }
            lastScope = scope;
            lastScale = scale;
        }
        UpdateArtwork(snapshot, dpi == 0 ? 96 : dpi, layoutUpdated);

        Point? cursor = ReadPointer();
        bool held = Native.GetAsyncKeyState(0x01) < 0 || Native.GetAsyncKeyState(0x02) < 0;
        bool onDesktop = cursor is Point over && effect.IsExposedDesktop(scope, over);
        var threshold = new Size(Native.GetSystemMetrics(68), Native.GetSystemMetrics(69)); // SM_CXDRAG/CYDRAG
        bool dragging = desktopDrag.Sample(held, cursor, held && onDesktop, threshold);
        bool menuOpen = Native.InMenuMode(snapshot.Desktop);
        if ((pointerHeld && !held && (desktopPress || onDesktop)) || (menuWasOpen && !menuOpen))
            layoutCache.Follow(now);
        desktopPress = held && (desktopPress || desktopDrag.Origin is not null);
        pointerHeld = held;
        menuWasOpen = menuOpen;
        bool wasEditing = layoutCache.Editing;
        layoutCache.WatchMetrics(snapshot, now);
        layoutCache.Observe(snapshot, foreground == snapshot.Desktop || foreground == Native.GetShellWindow(), now);
        bool dropped = wasDragging && !held;
        if (dropped || wasEditing && !layoutCache.Editing)
        {
            // Explorer moves or renames the icons a moment later. Leave them
            // to it until the first layout that was read after this.
            settling = [.. drawn];
            if (dropped)
                settling.UnionWith(layoutCache.Selection);
            settleFrom = now;
        }
        wasDragging = dragging;
        effect.SetSelection(layoutCache.Selection);
        effect.PointerHeld = held;
        drawn = DrawnByExplorer(snapshot, cursor, held && onDesktop, dragging);
        if (now - settleFrom < 300)
            drawn.UnionWith(settling);
        else
            settling.Clear();
        effect.SetNative(drawn);

        if (!effect.Apply(scope, cursor, out bool overDesktop, FadeSettings.Radius(preferences.Multiplier, monitor.Size, preferences.FullyVisibleReach),
                preferences.TailMilliseconds, ReadPointer, preferences.IdleFadeMilliseconds, preferences.SmoothingMilliseconds))
        {
            TraceIcons($"icon frame failed: {effect.Failure}");
            ClearSnapshot($"icon frame failed: {effect.Failure}");
            ShowStatus("Unable to place covers safely");
            return;
        }

        timer.Interval = snapshot.Live is not null || overDesktop ? 8 : 40;
        TraceIcons(effect.RetryingWallpaperFilter ? "keeping icon covers while retrying the wallpaper filter" : "active");
        ShowStatus(effect.Count == 0 ? "No icons on the primary display" : effect.CachedArtworkCount > 0 ?
            $"Cached artwork active for {effect.CachedArtworkCount} icons" :
            snapshot.Live is null ? "Active on the primary display" : "Active with Wallpaper Engine");
    }

    private bool pointerHeld, desktopPress, menuWasOpen, wasDragging;
    private HashSet<Rectangle> drawn = [], settling = [];
    private long settleFrom = long.MinValue / 2;

    // Explorer has to draw a rename field, a marquee and a drop target itself.
    // Uncover only the icons those touch.
    private HashSet<Rectangle> DrawnByExplorer(DesktopItems items, Point? cursor, bool heldOverDesktop, bool dragging)
    {
        Rectangle area = Rectangle.Empty;
        if (layoutCache.Editing)
            area = Rectangle.Inflate(layoutCache.EditBounds, 2, 2);
        else if (dragging && desktopDrag.Origin is Point from && cursor is Point to && Native.HasCapture(items.List))
            area = Rectangle.FromLTRB(Math.Min(from.X, to.X) - 3, Math.Min(from.Y, to.Y) - 3,
                Math.Max(from.X, to.X) + 4, Math.Max(from.Y, to.Y) + 4);
        else if (heldOverDesktop && (dragging || desktopDrag.Origin is null) && cursor is Point target)
            area = new Rectangle(target, new Size(1, 1));
        return area.IsEmpty ? [] : [.. items.Items.Where(area.IntersectsWith)];
    }

    private static Point? ReadPointer() => Native.GetCursorPos(out Point point) ? point : null;

    private void UpdateArtwork(DesktopItems items, uint dpi, bool layoutUpdated, bool applyArtwork = true)
    {
        if (pendingArtwork is { IsCompleted: true } result)
        {
            // Pictures go by title and size, so a result stays useful after a move.
            if (preferences.CacheIconArtwork && result.IsCompletedSuccessfully && requestedArtworkDpi == dpi &&
                result.Result.Failure is null)
            {
                cachedArtwork = result.Result;
                cachedArtworkDpi = dpi;
                layoutUpdated = true;
            }
            _ = result.Exception;
            pendingArtwork = null;
        }

        if (!preferences.CacheIconArtwork)
            return;
        if (layoutUpdated && applyArtwork)
            effect.SetArtwork(cachedArtworkDpi == dpi ? cachedArtwork?.TilesFor(items) : null);
        long now = Environment.TickCount64;
        if (items.Names is not null && pendingArtwork is null &&
            (requestedArtworkDpi != dpi || !SamePictures(requestedArtworkLayout, items) ||
                applyArtwork && now - requestedArtworkAt > 15000)) // nobody sees a refresh while covered
        {
            requestedArtworkLayout = items;
            requestedArtworkDpi = dpi;
            requestedArtworkAt = now;
            pendingArtwork = DesktopArtwork.ReadAsync(items, dpi, cachedArtwork);
        }
    }

    private long requestedArtworkAt;

    private static bool SamePictures(DesktopItems? left, DesktopItems right) =>
        left?.Names is not null && right.Names is not null && left.List == right.List &&
        left.Names.AsSpan().SequenceEqual(right.Names) && left.Items.Select(item => item.Size).SequenceEqual(right.Items.Select(item => item.Size));

    private void TraceIcons(string state)
    {
        if (iconTrace is null || state == lastIconTrace)
            return;
        lastIconTrace = state;
        iconTrace.WriteLine($"{Environment.TickCount64} {state}");
    }

    private void ShowStatus(string text, bool immediate = false)
    {
#if NATIVE_TASKBAR_FADE
        text = taskbarError ?? (TaskbarWaiting is { } reason ? $"Taskbar fade: {reason}" : text);
#endif
        if (trayStatus.Observe(text, Environment.TickCount64, immediate))
            status.Text = text;
    }

    private Rectangle lastScope;
    private double lastScale;

    // The covers stay while Explorer rearranges itself. Clearing them bares every
    // icon until the next read, so only a lasting problem may do that.
    private bool Tolerate(ref long since, string problem, long now)
    {
        if (snapshot is null)
            return false;
        if (since == 0)
        {
            since = now;
            // Some failures come back at every read.
            if (problem != lastProblem || now - lastProblemAt > 60000)
                LogIcons($"covers kept despite: {problem}");
            lastProblem = problem;
            lastProblemAt = now;
        }
        return now - since < FadeEffect.Patience;
    }

    private static void LogIcons(string text)
    {
#if NATIVE_TASKBAR_FADE
        TaskbarLog.Write($"icons: {text}");
#endif
    }

    private void ClearSnapshot(string reason)
    {
        long now = Environment.TickCount64;
        if (snapshot is not null)
            LogIcons($"covers dropped: {reason}");
        nextRead = Math.Min(nextRead, now + (now - clearedAt > 5000 ? RetryInterval : ReadInterval));
        clearedAt = now;
        generation++;
        hiddenSince = failedSince = stoppedSince = 0;
        layoutCache.Dispose();
        snapshot = null;
        settling.Clear();
        wasDragging = false;
        effect.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= WindowsPreferenceChanged;
            timer.Dispose();
#if NATIVE_TASKBAR_FADE
            events.Dispose();
            taskbar.Dispose();
            TaskbarLog.Stop();
#endif
            hotkey.Dispose();
            layoutCache.Dispose();
            effect.Dispose();
            settings?.Dispose();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class PreviewForm : Form
{
    private readonly ImageList images = new() { ImageSize = new Size(32, 32), ColorDepth = ColorDepth.Depth32Bit };
    private readonly ListView items = new()
    {
        Dock = DockStyle.Fill,
        View = View.LargeIcon,
        BackColor = Color.FromArgb(24, 28, 36),
        ForeColor = Color.White,
        BorderStyle = BorderStyle.None
    };
    private readonly Label hint = new()
    {
        Dock = DockStyle.Bottom,
        Height = 36,
        TextAlign = ContentAlignment.MiddleLeft,
        Text = "Move near the top-left icons. Double-click one to try it."
    };
    private readonly FadeEffect effect = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 25 };
    private long nextRead;
    private Rectangle lastScope;
    private bool closing;

    internal PreviewForm()
    {
        Text = "Desktop Icon Hider Preview";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 310);
        MinimumSize = new Size(400, 240);
        images.Images.Add(SystemIcons.Application);
        images.Images.Add(SystemIcons.Information);
        images.Images.Add(SystemIcons.Question);
        items.LargeImageList = images;
        items.Items.Add("Sample app", 0);
        items.Items.Add("Sample folder", 1);
        items.Items.Add("Sample shortcut", 2);
        Controls.Add(items);
        Controls.Add(hint);
        items.ItemActivate += (_, _) =>
        {
            if (items.SelectedItems.Count > 0)
                hint.Text = $"Opened {items.SelectedItems[0].Text}";
        };
        timer.Tick += (_, _) => Tick();
        Shown += (_, _) => timer.Start();
        FormClosed += (_, _) => closing = true;
    }

    private void Tick()
    {
        if (closing || WindowState == FormWindowState.Minimized)
        {
            effect.Dispose();
            nextRead = 0;
            return;
        }

        Rectangle scope = items.RectangleToScreen(items.ClientRectangle);
        long now = Environment.TickCount64;
        double scale = DeviceDpi / 96.0;
        if (scope != lastScope || now >= nextRead)
        {
            try
            {
                var snapshot = new DesktopItems(Handle, items.Handle, scope, items.BackColor,
                    DesktopItems.ReadBounds(items.Handle));
                effect.Update(snapshot, scope, scale);
            }
            catch (COMException)
            {
                effect.Dispose();
            }
            lastScope = scope;
            nextRead = now + 950;
        }

        if (!effect.Apply(scope, Native.GetCursorPos(out Point point) ? point : null, out _, FadeSettings.Radius(1, Screen.PrimaryScreen?.Bounds.Size ?? scope.Size)))
            effect.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            effect.Dispose();
            images.Dispose();
        }
        base.Dispose(disposing);
    }
}
