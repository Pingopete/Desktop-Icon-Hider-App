using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunChecks(StringBuilder report, string reportPath)
    {
        var tray = new TrayStatus();
        const string warning = "Wallpaper Engine backdrop unavailable";
        const string temporary = "Windows desktop details unavailable";
        Check(tray.Observe(warning, 0, immediate: true), "Missing initial status.");
        Check(!tray.Observe(temporary, 250), "An intermittent refresh replaced the status.");
        Check(!tray.Observe(warning, 500, immediate: true), "Identical status should not republish.");
        Check(!tray.Observe(temporary, 750) && tray.Observe(temporary, 1550),
            "Persistent errors should eventually be reported.");

        string path = reportPath + ".settings.json";
        if (File.Exists(path))
            File.Delete(path);
        Size display = new(3840, 2160);
        Check(FadeSettings.Load(path, display, 1) == new FadePreferences(2.696761087763891, 500), "Missing settings did not load the default multiplier.");
        Check(FadeSettings.Radius(1, display).Outer == 180 &&
            FadeSettings.Radius(1, new Size(1920, 1080)).Outer == 90, "Radius was not proportional to resolution.");
        Check(FadeSettings.Radius(FadeSettings.MinimumMultiplier, display).Outer < 10, "Minimum radius was not small.");
        double maximum = FadeSettings.MaximumMultiplier(display);
        Check(FadeSettings.Radius(maximum, display).Outer > Math.Sqrt(3840d * 3840 + 2160d * 2160),
            "Maximum slider radius cannot reach every primary icon.");
        for (int notch = 1; notch <= FadeSettings.MaximumSlider; ++notch)
            Check(FadeSettings.FromSlider(notch, display) > FadeSettings.FromSlider(notch - 1, display), "Slider must be monotone.");

        File.WriteAllText(path, "{\"Begin\":100,\"Full\":31}");
        FadePreferences migrated = FadeSettings.Load(path, display, 1.5);
        Check(Math.Abs(FadeSettings.Radius(migrated.Multiplier, display).Outer - 150) < 0.001,
            "Legacy setting did not preserve its physical outer radius.");
        Check(Math.Abs(FadeSettings.Radius(migrated.Multiplier, display).Full - 10) < 0.001,
            "Legacy full-opacity setting should become the proportional plateau.");
        Check(FadeSettings.Load(path, new Size(1920, 1080), 1) == migrated, "Migrated multiplier was not saved across resolutions.");

        var changed = new List<FadePreferences>();
        using var ui = new SettingsForm(migrated, display, setting =>
        {
            changed.Add(setting);
            return FadeSettings.Save(path, setting, display);
        });
        TableLayoutPanel table = ui.Controls.OfType<TableLayoutPanel>().Single();
        TrackBar slider = table.Controls.OfType<TrackBar>().Single(entry => entry.AccessibleName == "Fade radius");
        TrackBar tailSlider = table.Controls.OfType<TrackBar>().Single(entry => entry.AccessibleName == "Fade-out tail");
        TrackBar fullSlider = table.Controls.OfType<TrackBar>().Single(entry => entry.AccessibleName == "Fully visible distance");
        Check(fullSlider.Value == 0 && migrated.FullyVisibleReach == 0, "Existing profile did not use the original inner radius.");
        slider.Value = FadeSettings.DefaultSlider;
        slider.Value = FadeSettings.MaximumSlider;
        Check(changed.Count == 2 && changed[0].Multiplier == 1 && Math.Abs(changed[^1].Multiplier - maximum) < 0.001,
            "Slider edits did not publish live.");
        Check(FadeSettings.Load(path, display, 1) == changed[^1], "Multiplier did not survive reloading.");
        Check(migrated.TailMilliseconds == 0 && tailSlider.Value == 0, "Migration did not start with the tail Off.");
        tailSlider.Value = tailSlider.Maximum;
        Check(changed.Count == 3 && changed[^1].TailMilliseconds == 2000 &&
            FadeSettings.Load(path, display, 1) == changed[^1], "Tail setting did not publish and persist.");
        tailSlider.Value = 0;
        Check(changed.Count == 4 && FadeSettings.Load(path, display, 1).TailMilliseconds == 0, "Off was not saved.");
        fullSlider.Value = 29;
        Check(changed.Count == 5 && changed[^1].FullyVisibleReach == 0.29 &&
            FadeSettings.Load(path, display, 1) == changed[^1], "Fully visible distance did not publish and persist.");
        var actual = FadeSettings.Radius(2.696761087763891, display, changed[^1].FullyVisibleReach);
        Check(actual.Outer is > 485 and < 486 && actual.Full is > 149 and < 150,
            "The inner slider did not produce the expected reach inside the saved radius.");
        var smallDisplay = FadeSettings.Radius(2.696761087763891, new Size(1920, 1080), 0.29);
        Check(Math.Abs(actual.Full - 2 * smallDisplay.Full) < 0.001 &&
            Math.Abs(actual.Outer - 2 * smallDisplay.Outer) < 0.001, "Inner and outer radii did not scale together.");
        FadeRadius maxReach = FadeSettings.Radius(1, display, 1);
        Check(maxReach.Full < maxReach.Outer &&
            FadeSettings.Radius(1, display, 0) == new FadeRadius(180), "The inner slider collapsed the gradient or changed its zero default.");
        Rectangle centerIcon = new(0, 0, 40, 40);
        Check(actual.CoverOpacity(centerIcon, new Point(169, 20)) == 0 &&
            actual.CoverOpacity(centerIcon, new Point(310, 20)) is > 0 and < 255 &&
            actual.CoverOpacity(centerIcon, new Point(506, 20)) == 255,
            "Brightness did not saturate at the inner radius and fade across the fixed outer boundary.");
        ui.UpdateDisplay(new Size(2560, 1440));
        Check(changed.Count == 5, "A display mode change wrote a new setting.");
        TrackBar idle = table.Controls.OfType<TrackBar>().Single(entry => entry.AccessibleName == "Idle fade");
        Check(migrated.IdleFadeMilliseconds == 3000 && idle.Value * FadeSettings.IdleFadeStep == 3000,
            "Legacy profiles should start with a three-second idle fade.");
        idle.Value = idle.Maximum;
        Check(changed[^1].IdleFadeMilliseconds == 10000 && FadeSettings.Load(path, display, 1) == changed[^1],
            "The idle slider failed to publish or persist its maximum.");
        idle.Value = 0;
        Check(changed[^1].IdleFadeMilliseconds == 0 && FadeSettings.Load(path, display, 1) == changed[^1],
            "An explicit disabled idle fade was lost.");
        TrackBar smooth = table.Controls.OfType<TrackBar>().Single(entry => entry.AccessibleName == "Fade smoothing");
        Check(migrated.SmoothingMilliseconds == 0 && smooth.Value == 0, "Old profiles should keep an immediate fade response.");
        smooth.Value = smooth.Maximum;
        Check(changed[^1].SmoothingMilliseconds == 1000 && FadeSettings.Load(path, display, 1) == changed[^1],
            "One-second smoothing did not save.");
        smooth.Value = 0;
        Check(FadeSettings.Load(path, display, 1).SmoothingMilliseconds == 0, "Disabling smoothing did not save.");
        File.WriteAllText(path, """{"Multiplier":2.4,"TailMilliseconds":600,"FullyVisibleReach":0.12}""");
        Check(FadeSettings.Load(path, display, 1) == new FadePreferences(2.4, 600, 0.12, 3000),
            "Existing icon controls were lost when adding idle fade.");
        File.WriteAllText(path, "{broken");
        Check(FadeSettings.Load(path, display, 1) == new FadePreferences(2.696761087763891, 500), "Invalid JSON did not recover to defaults.");
        File.Delete(path);

        var radius = new FadeRadius(100);
        Rectangle shortLabel = new(20, 30, 40, 44);
        Rectangle longLabel = new(10, 30, 60, 75);
        Check(radius.CoverOpacity(shortLabel, new Point(40, 50)) == 0, "The icon center should be fully revealed.");
        Check(radius.CoverOpacity(shortLabel, new Point(81, 50)) == radius.CoverOpacity(longLabel, new Point(81, 50)),
            "Label size changed the same icon point's reveal.");
        Check(radius.CoverOpacity(shortLabel, new Point(68, 50)) < radius.CoverOpacity(shortLabel, new Point(99, 50)),
            "Nearer icon should be clearer.");
        byte[] narrow = [1, 30, 94, 129, 173, 221, 253, 254];
        byte[] exact = BuildPalette(narrow);
        Check(narrow.All(alpha => exact[alpha] == alpha), "An uncrowded group did not preserve native byte alpha.");
        byte[] crowded = Enumerable.Range(1, 254).Select(alpha => (byte)alpha).ToArray();
        byte[] mapped = BuildPalette(crowded);
        byte[] results = crowded.Select(alpha => mapped[alpha]).ToArray();
        Check(results.All(alpha => alpha is > 0 and < 255) && results.SequenceEqual(results.Order()),
            "A crowded group lost an eligible icon or inverted distance order.");
        Check(results.Distinct().Count() >= 180 && crowded.Zip(results).Max(pair => Math.Abs(pair.First - pair.Second)) <= 1,
            "The full blend palette lost precision.");
        var warming = new byte[256];
        FadeBands.Group(crowded, new byte[256], FadeBands.PartialCapacity, warming);
        Check(crowded.Select(alpha => warming[alpha]).Distinct().Count() <= FadeBands.PartialCapacity &&
            crowded.Max(alpha => Math.Abs(warming[alpha] - alpha)) <= 24, "Warmup grouping exceeded its budget.");
        byte[] floors = new byte[256];
        floors[100] = 98;
        byte[] clamped = new byte[256];
        FadeBands.Group([84, 100], floors, 1, clamped);
        Check(clamped[100] >= 98, "Grouping made a releasing icon brighter than its last visible shade.");
        CheckTailAndDrag(report);
        var motion = new VisibilityTail();
        motion.Sample(centerIcon, 255, 1000, 1);
        motion.AdvanceUnchanged(5000);
        Check(motion.Sample(centerIcon, 0, 1000, 5200) == 204, "A stationary period consumed the next fade-out tail.");
        report.AppendLine("PASS: tray status, slider limits and monotonicity, resolution scaling, legacy migration, save/reload, and fade ordering.");
        CheckStaticWallpaper(report);

        // Start the same tray context with a test settings path in the private desktop.
        if (Native.GetShellWindow() != 0)
            return;
        CheckDesktopInteraction(report);
        CheckArtworkSettings(report, path);
#if NATIVE_TASKBAR_FADE
        RunStripSteps(report);
#endif
        CheckDesktopCoverage(report);
        using var context = new HiderContext(path, registerHotkey: false);
        var binding = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var menuAction = (ToolStripMenuItem)typeof(HiderContext).GetField("pause", binding)!.GetValue(context)!;
        var hotkey = (RevealHotkey)typeof(HiderContext).GetField("hotkey", binding)!.GetValue(context)!;
        Check(menuAction.Text == "Show all icons" && string.IsNullOrEmpty(menuAction.ShortcutKeyDisplayString),
            "An unregistered shortcut was displayed.");
        nint combination = (nint)((RevealHotkey.Key << 16) | RevealHotkey.Modifiers);
        SendMessage(hotkey.Handle, RevealHotkey.MessageId, RevealHotkey.Id, (nint)0x5B0000);
        Check(menuAction.Text == "Show all icons", "A Windows-key message activated the panic action.");
        SendMessage(hotkey.Handle, RevealHotkey.MessageId, RevealHotkey.Id, combination);
        Check(menuAction.Text == "Resume fading", "Owned hotkey dispatch did not reveal all icons.");
        menuAction.PerformClick();
        Check(menuAction.Text == "Show all icons", "Tray action did not resume the shared fade state.");
        menuAction.PerformClick();
        SendMessage(hotkey.Handle, RevealHotkey.MessageId, RevealHotkey.Id, combination);
        Check(menuAction.Text == "Show all icons", "Hotkey did not resume from the tray's reveal state.");
        report.AppendLine("PASS: dedicated hotkey dispatch and tray action share one state; Windows key is ignored.");
        using var finish = new System.Windows.Forms.Timer { Interval = 325 };
        finish.Tick += (_, _) => context.ExitThread();
        finish.Start();
        Application.Run(context);
        Check(!File.Exists(path), "Startup persisted settings before a user change.");
        report.AppendLine("PASS: production tray context started and exited in the private desktop.");
    }

    private static void RunFixture(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color marker = Color.FromArgb(236, 15, 141);
        Color blue = Color.FromArgb(24, 124, 220);
        Color green = Color.FromArgb(12, 208, 91);
        Color yellow = Color.FromArgb(222, 178, 18);
        using var host = new FixtureWindow(scope, marker);
        host.Show();
        Pump();
        using var blueBackdrop = new IconCover(scope, blue);
        using var greenBackdrop = new IconCover(scope, green);
        using var yellowBackdrop = new IconCover(scope, yellow);
        Check(blueBackdrop.SetOpacity(255) && blueBackdrop.PlaceAfter(host.Handle), "Blue fixture setup failed.");
        Check(greenBackdrop.SetOpacity(0) && greenBackdrop.PlaceAfter(host.Handle), "Green fixture setup failed.");
        Check(yellowBackdrop.SetOpacity(0) && yellowBackdrop.PlaceAfter(host.Handle), "Yellow fixture setup failed.");

        Rectangle first = new(scope.X + 15, scope.Y + 15, 26, 30);
        Rectangle second = new(scope.X + 112, scope.Y + 15, 26, 30);
        Point icon = new(first.X + 12, first.Y + 12);
        Point gap = new(scope.X + 76, scope.Y + 30);
        var backdrop = new WallpaperEngineLayer(blueBackdrop.Handle, blueBackdrop.Handle,
            Native.WindowProcess(blueBackdrop.Handle), scope);
        DesktopItems snapshot = new(host.Handle, 0, scope, Color.Empty, [first, second], Live: backdrop);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(snapshot, scope, 1), "Production batched fixture setup failed.");

        Frame(effect, scope, null);
        AssertColor("blue source", Pixels(icon), blue, report);
        AssertColor("gap outside regions", Pixels(gap), marker, report);

        Check(greenBackdrop.SetOpacity(255), "Green fixture transition failed.");
        Frame(effect, scope, null);
        AssertColor("moving source changed to green", Pixels(icon), green, report);
        Check(yellowBackdrop.SetOpacity(255), "Yellow fixture transition failed.");
        Frame(effect, scope, null);
        AssertColor("moving source changed to yellow", Pixels(icon), yellow, report);
        Check(yellowBackdrop.SetOpacity(0) && greenBackdrop.SetOpacity(0), "Blue fixture restoration failed.");
        Frame(effect, scope, null);
        AssertColor("moving source cycled back to blue", Pixels(icon), blue, report);

        Point near = new(first.Right + 33, first.Y + 12);
        FadeRadius radius = new(84);
        Frame(effect, scope, near, radius);
        byte opacity = radius.CoverOpacity(first, near);
        Check(opacity is > 0 and < 255, "Fixture pointer did not enter the transition band.");
        AssertColor("partial alpha blend", Pixels(icon), Blend(marker, blue, opacity), report);
        Frame(effect, scope, icon, radius);
        AssertColor("native icon fully revealed", Pixels(icon), marker, report);
        Check(Native.GetAncestor(Native.WindowFromPoint(icon), 2) == host.Handle,
            "The magnifier group intercepted the icon's hit test.");

        Check(greenBackdrop.SetOpacity(255), "Dormant-band test could not change the source.");
        Pump();
        Check(effect.Apply(scope, near, out _, radius), "Dormant transition band could not resume.");
        Pump();
        var layers = ReadOwnCovers(scope)
            .Where(tile => tile.Alpha != 0 && IsAbove(tile.Handle, host.Handle) && ContainsRegion(tile, icon)).ToArray();
        Check(layers.Length == 1, "Reactivating a band exposed the native icon or overlapped another cover.");
        AssertColor($"first reused frame at cover alpha {layers[0].Alpha}", Pixels(icon), Blend(marker, green, layers[0].Alpha), report);
        Frame(effect, scope, near, radius);
        AssertColor("warm band settled with changed wallpaper", Pixels(icon), Blend(marker, green, opacity), report);
        Check(greenBackdrop.SetOpacity(0), "Dormant-band test could not restore the source.");
        Frame(effect, scope, null);
        Frame(effect, scope, near, radius);
        Color held = Blend(marker, blue, opacity);
        AssertColor("held shade before shell-like popup", Pixels(icon), held, report);
        var pane = new Rectangle(scope.X + 92, scope.Y + 7, 57, 60);
        using var popup = new FixtureWindow(pane, Color.White);
        popup.Show();
        Pump();
        Check(effect.Apply(scope, near, out bool stillExposed, radius) && stillExposed,
            "A localized shell-like window blocked an uncovered icon.");
        Pump();
        AssertColor("first exposed pixel with shell-like popup", Pixels(icon), held, report);
        AssertColor("popup stayed above covered icon", Pixels(TileCenter(second)), Color.White, report);
        popup.Hide();
        Check(effect.Apply(scope, near, out stillExposed, radius) && stillExposed, "Popup close hid the exposed desktop.");
        Pump();
        AssertColor("first exposed pixel after shell-like popup", Pixels(icon), held, report);
        Frame(effect, scope, null);
        using var blocker = new FixtureWindow(scope, Color.White);
        blocker.Show();
        Pump();
        Check(FadeEffect.WindowCovers(scope, blocker.Handle, host.Handle, backdrop.Source),
            "The owned fullscreen-coverage fixture was not detected.");
        Check(effect.Apply(scope, icon, out bool revealed, new FadeRadius(180)) && !revealed, "An app covering the pointer revealed icons.");
        AssertColor("occluding app stays above covers", Pixels(icon), Color.White, report);
        blocker.Hide();
        Check(effect.Apply(scope, null, out _, new FadeRadius(180)), "The first uncovered frame failed.");
        Pump();
        Color firstUncovered = Pixels(icon);
        report.AppendLine($"First uncovered frame: RGB {firstUncovered.R},{firstUncovered.G},{firstUncovered.B}");
        Check(Difference(firstUncovered, Color.White) > 25, "The first uncovered frame contained stale app pixels.");
        Frame(effect, scope, null);
        AssertColor("uncovered tile refreshes without app pixels", Pixels(icon), blue, report);

        // Run the solid-color renderer through the same host and hit-test path.
        effect.Dispose();
        Check(effect.Update(snapshot with { Background = green, Live = null }, scope, 1),
            "Earlier solid-color renderer failed to initialize.");
        Frame(effect, scope, null);
        AssertColor("solid-color tile at rest", Pixels(icon), green, report);
        Frame(effect, scope, icon);
        AssertColor("solid-color path reveals the icon", Pixels(icon), marker, report);
        Point changedPointer = new(first.Right + 46, first.Y + 12);
        Frame(effect, scope, changedPointer, new FadeRadius(60));
        Color narrow = Pixels(icon);
        Frame(effect, scope, changedPointer, new FadeRadius(200));
        Color wide = Pixels(icon);
        Check(Difference(narrow, wide) > 20, "Live settings did not change the opacity with a stationary pointer.");
        report.AppendLine("PASS: production live pixels over multiple source changes, exact clipping, alpha, click-through, occlusion, solid mode, and stationary-pointer settings.");
    }

    private static Rectangle FindFixtureSpace()
    {
        Screen primary = Screen.PrimaryScreen ?? throw new InvalidOperationException("Primary display unavailable.");
        var (desktop, list) = DesktopItems.FindExplorerList();
        if (list == 0)
            throw new InvalidOperationException("The private desktop does not supply a visible, composited Explorer fixture area.");
        var icons = DesktopItems.ReadBounds(list);
        Rectangle area = Rectangle.Inflate(primary.WorkingArea, -40, -40);
        for (int y = area.Top + 45; y + 100 < area.Bottom; y += 79)
        {
            for (int x = area.Right - 190; x > area.Left; x -= 131)
            {
                Rectangle bounds = new(x, y, 160, 94);
                if (icons.Any(icon => Rectangle.Inflate(icon, 12, 12).IntersectsWith(bounds)))
                    continue;
                if (Enumerable.Range(0, 4).All(row => Enumerable.Range(0, 4).All(col =>
                    Native.GetAncestor(Native.WindowFromPoint(new Point(x + 3 + col * 49, y + 3 + row * 28)), 2) == desktop)))
                    return bounds;
            }
        }
        // This fixture paints its own opaque contents and never reads wallpaper
        // or app pixels elsewhere. If a user app covers the desktop, use a small
        // nonactivating owned window out of the way of the physical pointer.
        Native.GetCursorPos(out Point cursor);
        Rectangle corner = new(area.Right - 190, area.Bottom - 122, 160, 94);
        if (Rectangle.Inflate(corner, 120, 120).Contains(cursor))
            corner.Offset(-225, 0);
        return corner;
    }

    private static Rectangle OwnedViewport(Size size, Point adjustment)
    {
        Rectangle corner = FindFixtureSpace();
        Rectangle area = Screen.FromRectangle(corner).WorkingArea;
        Check(area.Width >= size.Width + 16 && area.Height >= size.Height + 16, "Fixture monitor is too small.");
        Rectangle safe = Rectangle.Inflate(area, -8, -8);
        int right = safe.Right - size.Width;
        int bottom = safe.Bottom - size.Height;
        Rectangle preferred = new(new Point(Math.Clamp(corner.X + adjustment.X, safe.Left, right),
            Math.Clamp(corner.Y + adjustment.Y, safe.Top, bottom)), size);
        Native.GetCursorPos(out Point cursor);
        Rectangle[] options = [preferred, new(safe.Left, safe.Top, size.Width, size.Height),
            new(right, safe.Top, size.Width, size.Height), new(safe.Left, bottom, size.Width, size.Height),
            new(right, bottom, size.Width, size.Height)];
        return options.First(bounds => !Rectangle.Inflate(bounds, 30, 30).Contains(cursor));
    }

    private static void Frame(FadeEffect effect, Rectangle scope, Point? pointer, FadeRadius? radius = null)
    {
        for (int frame = 0; frame < 7; frame++)
        {
            Check(effect.Apply(scope, pointer, out _, radius ?? new FadeRadius(180)), "The production compositor rejected a fixture frame.");
            Pump();
        }
    }

    private static void Pump()
    {
        Application.DoEvents();
        DwmFlush();
        Thread.Sleep(18);
    }

    private static Color Pixels(Point point)
    {
        using var bitmap = new Bitmap(5, 5, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        nint canvas = graphics.GetHdc();
        nint screen = GetDC(0);
        try
        {
            Check(screen != 0 && BitBlt(canvas, 0, 0, 5, 5, screen, point.X - 2, point.Y - 2, 0x40CC0020),
                "Could not sample the owned fixture pixels.");
        }
        finally
        {
            if (screen != 0)
                ReleaseDC(0, screen);
            graphics.ReleaseHdc(canvas);
        }
        int red = 0, green = 0, blue = 0;
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 5; x++)
            {
                Color color = bitmap.GetPixel(x, y);
                red += color.R;
                green += color.G;
                blue += color.B;
            }
        }
        return Color.FromArgb(red / 25, green / 25, blue / 25);
    }

    private static Color Blend(Color underneath, Color above, byte alpha) =>
        Color.FromArgb((underneath.R * (255 - alpha) + above.R * alpha) / 255,
            (underneath.G * (255 - alpha) + above.G * alpha) / 255,
            (underneath.B * (255 - alpha) + above.B * alpha) / 255);

    private static double Difference(Color a, Color b) =>
        (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)) / 3.0;

    private static bool IsAbove(nint candidate, nint host)
    {
        var visited = new HashSet<nint>();
        for (nint window = Native.GetWindow(host, Native.GwPrevious); window != 0 && visited.Add(window);
             window = Native.GetWindow(window, Native.GwPrevious))
        {
            if (window == candidate)
                return true;
        }
        return false;
    }

    private static void AssertColor(string label, Color actual, Color expected, StringBuilder report)
    {
        double error = Difference(actual, expected);
        report.AppendLine($"{label}: RGB error {error:F2} ({actual.R},{actual.G},{actual.B})");
        Check(error < 17, $"Unexpected pixels in the owned fixture: {label}.");
    }

    private sealed class FixtureWindow : Form
    {
        internal FixtureWindow(Rectangle bounds, Color color)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Bounds = bounds;
            BackColor = color;
        }

        internal Rectangle Marquee { get; set; }
        internal Color MarqueeColor { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!Marquee.IsEmpty)
            {
                using var brush = new SolidBrush(MarqueeColor);
                e.Graphics.FillRectangle(brush, Marquee);
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= Native.WsExNoActivate | Native.WsExToolWindow;
                return parameters;
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source,
        int sourceX, int sourceY, uint operation);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}

