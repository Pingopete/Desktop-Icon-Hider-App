using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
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

        using var instance = new Mutex(true, @"Local\DesktopIconHider", out bool firstInstance);
        if (!firstInstance)
            return fadeTaskbarOnStartup ? 3 : 0;

        using var trace = args is ["--trace-icons", var tracePath] ? File.CreateText(tracePath) : null;
        if (trace is not null)
            trace.AutoFlush = true;
        using var application = new HiderContext(fadeTaskbarOnStartup: fadeTaskbarOnStartup, iconTrace: trace);
        Application.Run(application);
        return 0;
    }
}

internal sealed class HiderContext : ApplicationContext
{
    private const int ReadInterval = 950;
    private const int LayoutResync = 15000;
    private const int MaxReadTime = 2500;
    private readonly DesktopLayoutCache layoutCache = new();
    private readonly FadeEffect effect = new();
#if NATIVE_TASKBAR_FADE
    private readonly TaskbarFadeController taskbar;
    private bool fadeTaskbarOnStartup;
    private string? taskbarError;
#endif
    private readonly FrameClock timer = new();
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem status = new("Looking for desktop icons") { Enabled = false };
    private readonly ToolStripMenuItem pause = new("Show all icons");
    private readonly RevealHotkey hotkey;
    private readonly TrayStatus trayStatus = new();
    private readonly string settingsPath;
    private FadePreferences preferences;
    private readonly DesktopDrag desktopDrag = new();
    private bool selectionSuspended;
    private SettingsForm? settings;
    private Task<DesktopItems>? pending;
    private DesktopItems? snapshot;
    private Task<DesktopArtwork>? pendingArtwork;
    private DesktopItems? requestedArtworkLayout;
    private uint requestedArtworkDpi;
    private DesktopItems? cachedArtworkLayout;
    private uint cachedArtworkDpi;
    private DesktopArtwork? cachedArtwork;
    private bool retrying;
    private long readStartedAt;
    private long nextRead;
    private int readGeneration;
    private uint readDpi;
    private uint snapshotDpi;
    private int generation;
    private bool paused;
    private bool covered;
    private readonly DesktopCoverage coverage = new(includeMaximized: true);
    private readonly TextWriter? iconTrace;
    private string? lastIconTrace;

    internal HiderContext(string? settingsFile = null, bool registerHotkey = true, bool fadeTaskbarOnStartup = false,
        TextWriter? iconTrace = null
#if NATIVE_TASKBAR_FADE
        , TaskbarFadeController? taskbarController = null
#endif
        )
    {
        this.iconTrace = iconTrace;
        settingsPath = settingsFile ?? FadeSettings.DefaultPath;
        Size initialDisplay = Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080);
        uint dpi = Native.GetDpiForSystem();
        preferences = FadeSettings.Load(settingsPath, initialDisplay, dpi == 0 ? 1.0 : dpi / 96.0);
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add(pause);
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        pause.Click += (_, _) => ToggleReveal();
        hotkey = new RevealHotkey(ToggleReveal, registerHotkey);
        if (hotkey.Registered)
            pause.ShortcutKeyDisplayString = RevealHotkey.DisplayName;

        tray = new NotifyIcon
        {
            Text = "Desktop Icon Hider",
            Icon = SystemIcons.Application,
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
        taskbar.SuspensionChanged += () => settings?.ShowTaskbarState(taskbar.Suspended);
        taskbar.Stopped += reason =>
        {
            taskbarError = reason;
            settings?.TaskbarStopped(reason);
            ShowStatus(reason, immediate: true);
        };
        if (!taskbar.Recover())
        {
            taskbarError = "Previous taskbar change needs recovery.";
            ShowStatus(taskbarError, immediate: true);
        }
#endif
        timer.Tick += (_, _) => Tick();
        timer.Start();
    }

    private void ToggleReveal()
    {
        paused = !paused;
        pause.Text = paused ? "Resume fading" : "Show all icons";
        ClearSnapshot();
        desktopDrag.Reset();
        nextRead = 0;
        ShowStatus(paused ? "Showing all icons" : "Looking for desktop icons", immediate: true);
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
                        cachedArtworkLayout = null;
                        cachedArtwork = null;
                        effect.SetArtwork(null);
                    }
                }
                preferences = updated;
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
                settings.ShowTaskbarState(taskbar.Suspended);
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
    private string? ToggleTaskbarFade(bool enable)
    {
        taskbarError = taskbar.Toggle(enable);
        if (taskbarError is not null)
            ShowStatus(taskbarError, immediate: true);
        else
            settings?.ShowTaskbarState(taskbar.Suspended);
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
#endif
        if (paused)
            return;

        Screen? screen = Screen.PrimaryScreen;
        if (screen is null)
        {
            ClearSnapshot();
            ShowStatus("Primary display unavailable");
            return;
        }

        Rectangle monitor = screen.Bounds;
        settings?.UpdateDisplay(monitor.Size);
        Rectangle scope = screen.WorkingArea;
        uint dpi = Native.GetDpiForSystem();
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
                desktopDrag.Reset();
                selectionSuspended = false;
                generation++;
                nextRead = 0;
                if (!effect.SuspendForSelection())
                    ClearSnapshot();
            }
            covered = true;
            timer.Interval = 150;
            ShowStatus("Icon fade paused while the desktop is covered");
            if (!preferences.CacheIconArtwork)
                return;
        }

        if (snapshot is { } current &&
            (current.Monitor != monitor || snapshotDpi != dpi || !Native.IsWindowVisible(current.List) ||
                (current.Live is not null && !current.Live.StillAvailable())))
        {
            ClearSnapshot();
            nextRead = 0;
        }

        if (desktopReturned)
        {
            covered = false;
            nextRead = 0;
        }

        if (snapshot is not null && scope != lastScope)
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
                    if (snapshot is not null && !retrying && reason == DesktopItems.DetailsUnavailable)
                    {
                        retrying = true;
                        nextRead = now + 120;
                    }
                    else
                    {
                        TraceIcons($"snapshot unavailable: {reason}");
                        ClearSnapshot();
                        if (!desktopCovered)
                            ShowStatus(reason, immediate: read.Result.WallpaperBlocked);
                    }
                }
                else if (Native.IsWindowVisible(read.Result.List))
                {
                    snapshot = read.Result;
                    snapshotDpi = dpi;
                    retrying = false;
                    layoutCache.Bind(snapshot.List);
                    nextRead = now + (layoutCache.Watching && snapshot.Live is not null ? LayoutResync : ReadInterval);
                    updated = true;
                }
            }
            else if (read.IsFaulted && relevant)
            {
                ClearSnapshot();
                if (!desktopCovered)
                    ShowStatus(DesktopItems.DetailsUnavailable);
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
            StaticWallpaper? previousPicture = snapshot?.Picture;
            pending = Task.Run(() => DesktopItems.ReadPrimary(monitor, includeNames, previousPicture));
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
                ClearSnapshot();
                nextRead = now + ReadInterval;
                ShowStatus("Desktop wallpaper cover unavailable");
                return;
            }
            lastScope = scope;
            lastScale = scale;
        }
        UpdateArtwork(snapshot, dpi == 0 ? 96 : dpi, layoutUpdated);

        Point? cursor = ReadPointer();
        int button = Native.GetSystemMetrics(23) != 0 ? 0x02 : 0x01; // SM_SWAPBUTTON, VK_RBUTTON/LBUTTON
        bool primaryDown = Native.GetAsyncKeyState(button) < 0;
        bool canStartDrag = primaryDown && cursor is Point start && effect.IsExposedDesktop(scope, start);
        var threshold = new Size(Native.GetSystemMetrics(68), Native.GetSystemMetrics(69)); // SM_CXDRAG/CYDRAG
        bool dragging = desktopDrag.Sample(primaryDown, cursor, canStartDrag, threshold);
        if (!dragging)
        {
            if (selectionSuspended && !layoutCache.Editing)
                layoutCache.Invalidate(now);
            layoutCache.Observe(snapshot, foreground == snapshot.Desktop || foreground == Native.GetShellWindow(), now);
        }
        if (dragging || layoutCache.Editing)
        {
            TraceIcons(dragging ? "desktop drag" : "desktop rename");
            if (!selectionSuspended && !effect.SuspendForSelection())
                ClearSnapshot();
            selectionSuspended = true;
            timer.Interval = 25;
            return;
        }
        selectionSuspended = false;
        effect.SetSelection(layoutCache.Selection);

        if (!effect.Apply(scope, cursor, out bool overDesktop, FadeSettings.Radius(preferences.Multiplier, monitor.Size, preferences.FullyVisibleReach),
                preferences.TailMilliseconds, ReadPointer, preferences.IdleFadeMilliseconds, preferences.SmoothingMilliseconds))
        {
            TraceIcons($"icon frame failed: {effect.Failure}");
            ClearSnapshot();
            ShowStatus("Unable to place covers safely");
            return;
        }

        timer.Interval = snapshot.Live is not null || overDesktop ? 8 : 40;
        TraceIcons(effect.RetryingWallpaperFilter ? "keeping icon covers while retrying the wallpaper filter" : "active");
        ShowStatus(effect.Count == 0 ? "No icons on the primary display" : effect.CachedArtworkCount > 0 ?
            $"Cached artwork active for {effect.CachedArtworkCount} icons" :
            snapshot.Live is null ? "Active on the primary display" : "Active with Wallpaper Engine");
    }

    private static Point? ReadPointer() => Native.GetCursorPos(out Point point) ? point : null;

    private void UpdateArtwork(DesktopItems items, uint dpi, bool layoutUpdated, bool applyArtwork = true)
    {
        if (pendingArtwork is { IsCompleted: true } result)
        {
            if (preferences.CacheIconArtwork && result.IsCompletedSuccessfully &&
                requestedArtworkDpi == dpi && SameArtworkLayout(requestedArtworkLayout, items))
            {
                DesktopArtwork completed = result.Result;
                if (completed.Failure is null)
                {
                    cachedArtwork = completed;
                    cachedArtworkLayout = items;
                    cachedArtworkDpi = dpi;
                    layoutUpdated = true;
                }
            }
            _ = result.Exception;
            pendingArtwork = null;
        }

        if (!preferences.CacheIconArtwork)
            return;
        if (layoutUpdated && applyArtwork)
            effect.SetArtwork(cachedArtworkDpi == dpi && SameArtworkLayout(cachedArtworkLayout, items) ? cachedArtwork?.Tiles : null);
        if (items.Names is not null && pendingArtwork is null && !ReferenceEquals(requestedArtworkLayout, items))
        {
            requestedArtworkLayout = items;
            requestedArtworkDpi = dpi;
            pendingArtwork = DesktopArtwork.ReadAsync(items, dpi, cachedArtwork);
        }
    }

    private static bool SameArtworkLayout(DesktopItems? left, DesktopItems right) =>
        left is not null && left.List == right.List && left.Monitor == right.Monitor &&
        left.Names is not null && right.Names is not null &&
        left.Items.AsSpan().SequenceEqual(right.Items) && left.Names.AsSpan().SequenceEqual(right.Names);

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
        text = taskbarError ?? (taskbar.Suspended ? "Taskbar fade waiting for the desktop" : text);
#endif
        if (trayStatus.Observe(text, Environment.TickCount64, immediate))
            status.Text = text;
    }

    private Rectangle lastScope;
    private double lastScale;

    private void ClearSnapshot()
    {
        nextRead = Math.Min(nextRead, Environment.TickCount64 + ReadInterval);
        generation++;
        retrying = false;
        layoutCache.Dispose();
        snapshot = null;
        selectionSuspended = false;
        effect.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
#if NATIVE_TASKBAR_FADE
            taskbar.Dispose();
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
