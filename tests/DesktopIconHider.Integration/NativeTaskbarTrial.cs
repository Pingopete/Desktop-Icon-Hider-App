using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private const string NativeTrialDirectory = "DESKTOPICONHIDER_TEST_NATIVE_TRIAL_DIRECTORY";

    private static void RunGradientFixture(StringBuilder report)
    {
        Rectangle screen = Screen.PrimaryScreen!.Bounds;
        Check(!PrimaryFullscreen(screen), "Primary display busy.");
        var strip = new Rectangle(screen.Left, screen.Top + 130, screen.Width, 40);
        using var background = new FixtureWindow(Rectangle.Inflate(strip, 0, 12), Color.FromArgb(53, 91, 164));
        using var bar = new FixtureWindow(strip, Color.FromArgb(238, 174, 55));
        background.Show();
        bar.Show();
        bool privateDesktop = Native.GetShellWindow() == 0;
        // The private desktop has no physical composition target. DwmFlush
        // can wait for the interactive game to exit on such a desktop.
        if (privateDesktop) Application.DoEvents();
        else Pump();
        var display = new TaskbarDisplay(1, screen, screen, true);
        var window = new TaskbarWindow(bar.Handle, Environment.ProcessId, 0, 0, 96);
        using var effect = new TaskbarGradient(new TaskbarSnapshot(window, strip, strip, 0, 1, [display], false));
        var radius = FadeSettings.Radius(6.7915933126400665, screen.Size, 0.06);
        var map = new TaskbarFadeMap();
        int center = strip.Left + strip.Width / 2;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 30 && !effect.Ready; i++)
        {
            Check(effect.Update(null), "Could not prepare taskbar gradient.");
            Application.DoEvents();
        }
        Check(effect.Ready && ReadOwnCovers(strip).Count == 0, "Hidden preparation left visible covers or did not finish.");
        report.AppendLine($"Preparation {watch.ElapsedMilliseconds} ms");
        foreach ((int x, double height) in new[] { (center, 0d), (center, 0.5), (center, 0.75),
            (strip.Left + 10, 0d), (strip.Right - 20, 0d), (center + 150, 0.5), (center, 0d) })
        {
            int rise = (int)Math.Round(height * radius.Outer);
            double halfWidth = Math.Sqrt(radius.Outer * radius.Outer - rise * rise);
            map.Sample(strip, new Point(x, strip.Top - rise), radius, true, 0, 0, Environment.TickCount64);
            if (x == strip.Right - 20)
                background.BackColor = Color.FromArgb(40, 181, 112);
            watch.Restart();
            Check(effect.Update(map), "Could not set up taskbar gradient.");
            var first = watch.Elapsed.TotalMilliseconds;
            // Sample after a complete refresh cycle and composition of the
            // last invalidation. A cursor-only change needs no new wallpaper.
            int frames = x == strip.Right - 20 ? FadeBands.Layers.Length + 3 : 4;
            for (int frame = 0; !privateDesktop && frame < frames; frame++)
            {
                Pump();
                Check(effect.Update(map), "Could not update gradient.");
            }
            report.AppendLine($"Profile update {first:F2} ms.");
            var covers = ReadOwnCovers(strip);
            Check(covers.Count == FadeBands.Layers.Length + 1, "Unexpected taskbar cover count.");
            for (int px = strip.Left; px < strip.Right; px += 3)
            {
                var point = new Point(px, strip.Top + 20);
                double transmission = 255;
                foreach (Tile tile in covers)
                    if (ContainsRegion(tile, point))
                        transmission *= (255 - tile.Alpha) / 255d;
                int target = 255 - map.Covers[px - strip.Left];
                Check(Math.Abs(Math.Round(transmission) - target) <= 1,
                    $"Incorrect mask at x={px}, center={x}, actual {transmission}, expected {target}.");
            }
            if (privateDesktop)
                continue;
            double maxError = 0;
            using var line = new Bitmap(strip.Width, 1, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(line))
            {
                nint dc = graphics.GetHdc();
                nint source = GetDC(0);
                try
                {
                    Check(BitBlt(dc, 0, 0, strip.Width, 1, source, strip.Left, strip.Top + 20, 0x40CC0020),
                        "Could not measure taskbar strip.");
                }
                finally
                {
                    ReleaseDC(0, source);
                    graphics.ReleaseHdc(dc);
                }
            }
            var shades = new HashSet<int>();
            int step = 0;
            int worstX = 0;
            for (int px = strip.Left; px < strip.Right; px++)
            {
                int dx = px - x;
                Color desired = Blend(bar.BackColor, background.BackColor, map.Covers[px - strip.Left]);
                Color actual = line.GetPixel(px - strip.Left, 0);
                shades.Add(actual.R);
                if (px != strip.Left)
                    step = Math.Max(step, Math.Abs(actual.R - line.GetPixel(px - strip.Left - 1, 0).R));
                if (Difference(actual, desired) > maxError)
                {
                    maxError = Difference(actual, desired);
                    worstX = px;
                }
            }
            report.AppendLine($"x={x}, height {height:P0}, half-width {halfWidth:N0}: max error {maxError:N1}, {shades.Count} red levels, largest step {step}.");
            if (maxError > 6)
            {
                var probe = new Point(worstX, strip.Top + 20);
                var layers = covers.Where(tile => ContainsRegion(tile, probe)).Select(tile => tile.Alpha);
                var desired = Blend(bar.BackColor, background.BackColor, map.Covers[worstX - strip.Left]);
                report.AppendLine($"Worst pixel at {worstX}, colors {line.GetPixel(worstX - strip.Left, 0)} vs {desired}, active layers {string.Join(",", layers)}.");
            }
            // A pointer well above the bar reveals only part of the range. Every level it has must appear.
            int levels = Math.Min(100, map.Covers.ToArray().Distinct().Count());
            Check(maxError <= 6 && shades.Count >= levels && step <= 6, "Gradient failed the color check.");
        }
        Check(effect.Update(null) && ReadOwnCovers(strip).Count == 0, "Gradient left a cover visible after hiding.");
        report.AppendLine("PASS: center, both edges and hide, " +
            (privateDesktop ? "native regions and alpha only." : "screen colors and native regions over changing content."));
    }

    private static void ReadNativeTaskbarReadiness(StringBuilder report)
    {
        nint foreground = Native.GetForegroundWindow();
        Rectangle display = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        Native.TryGetVisibleFrame(foreground, out Rectangle frame);
        uint pid = Native.WindowProcess(foreground);
        string owner = "";
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            owner = process.ProcessName;
        }
        catch (ArgumentException) { }
        report.AppendLine($"Foreground process '{owner}'.");
        report.AppendLine($"Foreground class '{Native.WindowClass(foreground)}', frame {frame}, maximized {IsOwnedMaximized(foreground)}; " +
            $"fills primary under fullscreen rule: {NativeTaskbar.Fullscreen(display, foreground)}.");
        bool fullscreen = PrimaryFullscreen(display, report);
        report.AppendLine($"Fullscreen window on primary, including behind the foreground: {fullscreen}.");
        var desktop = DesktopItems.FindExplorerList().Desktop;
        var visited = new HashSet<nint>();
        for (nint hwnd = Native.GetTopWindow(0); hwnd != 0 && hwnd != desktop && visited.Add(hwnd);
            hwnd = Native.GetWindow(hwnd, Native.GwNext))
        {
            if (FadeEffect.WindowCovers(display, hwnd, desktop, 0))
                report.AppendLine($"Icon fade occluder PID {Native.WindowProcess(hwnd)}, class '{Native.WindowClass(hwnd)}'.");
        }
        var shell = new NativeTaskbar();
        if (shell.Read() is { } snapshot)
        {
            report.AppendLine($"Production taskbar fullscreen detection: {TaskbarInputReader.ForDesktop()(snapshot).Fullscreen}.");
            report.AppendLine($"Native bottom taskbar ready {snapshot.CanLease}, auto-hide {(snapshot.AppBarState & 1) != 0}, " +
                $"primary {snapshot.Primary.Bounds}, work area {snapshot.Primary.Work}, other displays {snapshot.Displays.Length - 1}.");
            string alpha = shell.ReadAlpha(snapshot.Window, out byte actual) ? $"{actual}/255" : "unlayered";
            report.AppendLine($"Taskbar {snapshot.Original}, opacity {alpha}, DPI {snapshot.Window.Dpi}.");
        }
    }

    private static void RunNativeTaskbarTrial(StringBuilder report, string path)
    {
        var shell = new NativeTaskbar();
        Check(shell.Read() is { CanLease: true }, "The native bottom taskbar, clean monitor work areas, or supported styles were unavailable.");
        TaskbarSnapshot original = shell.Read()!;
        Check((original.AppBarState & TaskbarSnapshot.AutoHide) != 0 && original.Primary.Work == original.Primary.Bounds,
            "The prior scoped test's native auto-hide and full work area baseline changed.");
        nint foreground = Native.GetForegroundWindow();
        Check(!PrimaryFullscreen(original.Primary.Bounds),
            "A fullscreen application is over the primary display.");
        foreach (TaskbarDisplay display in original.Displays)
            report.AppendLine($"Before: monitor {display.Bounds}, work area {display.Work}.");
        var list = DesktopItems.FindExplorerList().List;
        var layout = DesktopItems.ReadBounds(list).OrderBy(r => r.Y).ThenBy(r => r.X).ToArray();
        Check(layout.Length > 0, "Could not verify original desktop layout.");
        void CheckLayout()
        {
            var actual = DesktopItems.ReadBounds(list).OrderBy(r => r.Y).ThenBy(r => r.X);
            Check(layout.SequenceEqual(actual), "Explorer moved desktop icons.");
            report.AppendLine($"All {layout.Length} desktop icon rectangles unchanged.");
        }

        // An owned maximized window gives the same maximize behavior without
        // resizing or moving any other application's windows.
        using var owned = new MaximizedTaskbarFixture(original.Primary.Bounds);
        owned.Show();
        Pump();
        Check(Native.GetForegroundWindow() == foreground, "The owned maximized window changed the foreground.");
        Rectangle baseline = MaximizedFrame(owned.Handle, original.Primary.Bounds);
        report.AppendLine($"Owned maximized frame before the lease: {baseline}.");

        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string journal = Path.Combine(directory, "native-test-lease.json");
        string? value = Environment.GetEnvironmentVariable(NativeTrialDirectory);
        var input = new TaskbarInput(null, false, false);
        using var controller = new TaskbarFadeController(shell, journal, "--native-taskbar-guard", _ => input);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        controller.StatusChanged += () => report.AppendLine($"Taskbar fade: {controller.Status}");
        report.AppendLine($"Original bar {original.Original}, native dock {original.Dock}.");
        try
        {
            Environment.SetEnvironmentVariable(NativeTrialDirectory, directory);
            var settings = new FadePreferences(6.7915933126400665, FullyVisibleReach: 0.06, IdleFadeMilliseconds: 0);
            var radius = FadeSettings.Radius(settings.Multiplier, original.Primary.Bounds.Size, settings.FullyVisibleReach);
            controller.Configure(settings);
            string? error = controller.Toggle(true);
            Check(error is null, error ?? "The taskbar could not be activated.");
            var lease = new TaskbarLease(shell, original);
            Point hitPoint = new(original.Dock.Left + original.Dock.Width / 2, original.Dock.Top + original.Dock.Height / 2);
            var colors = new List<Color>();
            foreach (double fraction in new[] { 1d, 0.75, 0.5, 0.25, 0, 0.5, 1 })
            {
                int distance = fraction == 0 ? 0 : (int)Math.Ceiling(radius.Full + (radius.Outer - radius.Full) * fraction);
                Point sample = new(hitPoint.X, original.Dock.Top - distance);
                input = new(sample, false, false);
                byte opacity = (byte)(255 - radius.CoverAtDistance(distance));
                bool reached = PumpUntil(() => !controller.Active || (shell.ReadAlpha(original.Window, out byte actual) && actual == opacity));
                Check(reached && controller.Active, $"Controller did not reach opacity {opacity}, position {shell.Read()?.Original}.");
                Pump();
                Check(shell.Read() is { } live && live.AppBarState == original.AppBarState &&
                    live.Primary.Work == original.Primary.Work, "Auto-hide mode or primary work area changed.");
                Check(lease.Validate(opacity), "Explorer changed the active taskbar or a monitor work area.");
                Rectangle frame = MaximizedFrame(owned.Handle, original.Primary.Bounds);
                Check(frame == baseline && Native.GetForegroundWindow() == foreground,
                    $"The maximized frame or foreground changed at alpha {opacity}.");
                nint hit = Native.GetAncestor(Native.WindowFromPoint(hitPoint), 2);
                Check(hit == (opacity == 0 ? owned.Handle : original.Window.Hwnd),
                    $"The native taskbar hit target did not match alpha {opacity}.");
                Color color = Pixels(hitPoint);
                colors.Add(color);
                report.AppendLine($"{elapsed.ElapsedMilliseconds} ms: {distance} px, alpha {opacity}/255, " +
                    $"native bar hit {hit == original.Window.Hwnd}, RGB {color.R},{color.G},{color.B}.");
            }
            Check(Difference(colors[0], colors[4]) > 6 && Difference(colors[0], colors[2]) > 2 &&
                Difference(colors[2], colors[4]) > 2 && Difference(colors[0], colors[^1]) < 4,
                "Native taskbar pixels did not show the hidden, intermediate and visible states.");
            controller.Configure(settings with { LocalTaskbarFade = false });
            int centerDistance = (int)Math.Round((radius.Outer + radius.Full) / 2);
            byte centerPeak = (byte)(255 - radius.CoverAtDistance(centerDistance));
            input = new(new Point(hitPoint.X, original.Dock.Top - centerDistance), false, false);
            Check(PumpUntil(() => lease.Validate(centerPeak)), "Whole bar mode missed the shared midpoint.");
            input = input with { Pointer = new Point(hitPoint.X + (int)radius.Outer + 8, original.Dock.Top - centerDistance) };
            Pump();
            Check(Difference(Pixels(hitPoint), colors[2]) < 6, "Whole bar varied horizontally.");
            controller.Configure(settings);
            int half = (int)Math.Round((radius.Full + radius.Outer) / 2);
            var samples = new List<Color>();
            foreach (int dx in new[] { 0, half, (int)radius.Outer + 50, -half, 0 })
            {
                input = new(new Point(hitPoint.X + dx, hitPoint.Y), false, false);
                Check(PumpUntil(() => ReadOwnCovers(original.Dock).Count == FadeBands.Layers.Length + 1),
                    "Switching from Whole bar did not warm the local masks.");
                for (int frame = 0; frame < 5; frame++)
                    Pump();
                var rgb = Pixels(hitPoint);
                samples.Add(rgb);
                var active = ReadOwnCovers(original.Dock);
                report.AppendLine($"Covers above bar: {active.Count(c => IsAbove(c.Handle, original.Window.Hwnd))}/{active.Count}.");
                report.AppendLine($"X offset {dx}, native opacity 255, sampled RGB {rgb.R},{rgb.G},{rgb.B}.");
                Check(lease.Validate(255) && Native.GetAncestor(Native.WindowFromPoint(input.Pointer!.Value), 2) == original.Window.Hwnd,
                    "The local fade interfered with native taskbar input or opacity.");
            }
            var readings = new List<int>();
            double worstError = 0;
            for (int n = 0; n <= 16; n++)
            {
                int delta = (int)Math.Round(n * radius.Outer / 16);
                input = new(new Point(hitPoint.X + delta, hitPoint.Y), false, false);
                Pump();
                Pump();
                var measured = Pixels(hitPoint);
                readings.Add(measured.B);
                var desired = Blend(colors[4], colors[0], radius.CoverAtDistance(delta));
                worstError = Math.Max(worstError, Difference(measured, desired));
            }
            report.AppendLine($"Sweep (blue channel): {string.Join(", ", readings)}, max error {worstError:F1}.");
            Check(worstError < 6 && Difference(samples[0], colors[4]) < 5 && Difference(samples[2], colors[0]) < 5 &&
                Difference(samples[1], colors[2]) < 6 && Difference(samples[3], colors[2]) < 6 &&
                Difference(samples[4], colors[4]) < 5, "Local taskbar gradient did not match the icon curve.");
            report.AppendLine("PASS: shared vertical range and horizontal fade on both sides of the native taskbar.");
            int offset = (int)Math.Round(radius.Outer * 0.6);
            foreach (int rise in new[] { 0, 186, 372, 558, 744, (int)Math.Ceiling(radius.Outer) })
            {
                input = new(new Point(hitPoint.X + offset, original.Dock.Top - rise), false, false);
                byte peak = (byte)(255 - radius.CoverAtDistance(rise));
                Check(PumpUntil(() => lease.Validate(peak)), "Vertical fade failed to reach the expected peak.");
                Pump();
                Pump();
                var color = Pixels(hitPoint);
                byte local = (byte)(255 - radius.CoverAtDistance(Math.Sqrt(offset * offset + rise * rise)));
                Color expected = Blend(colors[0], colors[4], local);
                report.AppendLine($"Rise {rise}, peak {peak}, side blue {color.B} expected {expected.B}.");
                Check(Difference(color, expected) < 6, "The rendered side did not follow the icon fade.");
            }
            controller.Configure(settings with { TailMilliseconds = 1300 });
            input = new(hitPoint, false, false);
            Check(PumpUntil(() => lease.Validate(255)), "The center did not reach full opacity.");
            input = new(new Point(hitPoint.X + (int)radius.Outer + 50, hitPoint.Y), false, false);
            Pump();
            Pump();
            Color trail = Pixels(hitPoint);
            Check(Difference(trail, colors[0]) > 5 && lease.Validate(255), "Horizontal movement lost the previous local peak.");
            input = new(null, false, false);
            Check(PumpUntil(() => shell.ReadAlpha(original.Window, out byte a) && a is > 0 and < 255) &&
                PumpUntil(() => lease.Validate(0)), "The taskbar tail did not finish.");
            report.AppendLine("PASS: independent horizontal tail and full release.");
            var appPoint = new Point(hitPoint.X, original.Dock.Top - 16);
            var bottomEdge = new Point(hitPoint.X, original.Dock.Bottom - 1);
            nint foregroundNow = Native.GetForegroundWindow();
            Check(Native.GetAncestor(Native.WindowFromPoint(appPoint), 2) == owned.Handle &&
                NativeTaskbar.PointerOverApp(original, appPoint, foregroundNow),
                "The pointer over the maximized app was incorrectly treated as desktop.");
            Check(!NativeTaskbar.PointerOverApp(original, bottomEdge, foregroundNow),
                "The bottom pixel did not allow a reveal over the maximized app.");
            foreach (bool local in new[] { false, true })
            {
                controller.Configure(settings with { LocalTaskbarFade = local, TailMilliseconds = 2000 });
                input = new(bottomEdge, false, false);
                Check(PumpUntil(() => lease.Validate(255)), "The bottom edge did not reveal the native taskbar.");
                Check(Native.GetAncestor(Native.WindowFromPoint(hitPoint), 2) == original.Window.Hwnd &&
                    !NativeTaskbar.PointerOverApp(original, hitPoint, foregroundNow),
                    "The open taskbar did not accept the pointer.");
                input = new(appPoint, true, false, NativeTaskbar.PointerOverApp(original, appPoint, foregroundNow));
                Check(PumpUntil(() => lease.Validate(0)) && ReadOwnCovers(original.Dock).Count == 0 &&
                    Native.GetAncestor(Native.WindowFromPoint(hitPoint), 2) == owned.Handle,
                    "The taskbar or its masks stayed over the app.");
            }
            report.AppendLine("PASS: maximized-app hit test, both modes hide over the app, and edge reveal retains native taskbar input.");
            controller.Configure(settings);
            CheckLayout();
            input = input with { Fullscreen = true };
            Check(PumpUntil(() => controller.Suspended) && !File.Exists(journal) &&
                shell.Read() is { } paused && paused.AppBarState == original.AppBarState &&
                paused.ExtendedStyle == original.ExtendedStyle, "Fullscreen did not return control to Explorer.");
            input = new(new Point(hitPoint.X, original.Dock.Top - centerDistance), false, false);
            Check(PumpUntil(() => !controller.Suspended && lease.Validate(centerPeak)), "Fade failed to resume on fullscreen exit.");
            report.AppendLine("Simulated fullscreen and return restored the live gradient at half opacity.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativeTrialDirectory, value);
            string? error = controller.Toggle(false);
            bool restored = error is null && !File.Exists(journal) && shell.Read() is { } final &&
                final.Window == original.Window && final.AppBarState == original.AppBarState &&
                final.ExtendedStyle == original.ExtendedStyle && final.Primary.Work == original.Primary.Work &&
                original.SameSecondaryWork(final) && final.Original == original.Original;
            report.AppendLine($"Original state, style, taskbar position and both work areas confirmed: {restored} after {elapsed.ElapsedMilliseconds} ms.");
            Check(restored, error ?? "Native taskbar rollback could not be fully verified.");
            CheckLayout();
        }
        report.AppendLine("PASS: real taskbar pixels, production timer, maximized window, native hit testing and rollback.");
    }

    private static int RunNativeTaskbarGuard(string value)
    {
        string? directory = Environment.GetEnvironmentVariable(NativeTrialDirectory);
        if (directory is null || !Guid.TryParseExact(value, "N", out Guid id))
            return 2;
        return TaskbarWatchdog.Run(id, Path.Combine(directory, "native-test-lease.json"), new NativeTaskbar(), timeout: 20000);
    }

    private static bool PrimaryFullscreen(Rectangle display, StringBuilder? report = null)
    {
        var visited = new HashSet<nint>();
        nint desktop = DesktopItems.FindExplorerList().Desktop;
        for (nint window = Native.GetTopWindow(0); window != 0 && window != desktop && visited.Add(window);
            window = Native.GetWindow(window, Native.GwNext))
        {
            if (!NativeTaskbar.Fullscreen(display, window))
                continue;
            report?.AppendLine($"Fullscreen candidate PID {Native.WindowProcess(window)}, class '{Native.WindowClass(window)}'.");
            return true;
        }
        return false;
    }

    private static Rectangle MaximizedFrame(nint handle, Rectangle monitor)
    {
        Check(IsOwnedMaximized(handle) && Native.TryGetVisibleFrame(handle, out _), "The owned native window was not maximized.");
        Native.TryGetVisibleFrame(handle, out Rectangle actual);
        // Extended frame bounds exclude the invisible resize margins.
        Check(Math.Abs(actual.Left - monitor.Left) <= 8 && Math.Abs(actual.Top - monitor.Top) <= 8 &&
            Math.Abs(actual.Right - monitor.Right) <= 8 && Math.Abs(actual.Bottom - monitor.Bottom) <= 8,
            $"The maximized window frame {actual} did not fill monitor {monitor}.");
        return actual;
    }

    private sealed class MaximizedTaskbarFixture : Form
    {
        internal MaximizedTaskbarFixture(Rectangle display)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(display.Left + 150, display.Top + 150, 320, 180);
            Text = "Desktop Icon Hider taskbar layout test";
            BackColor = Color.FromArgb(57, 85, 140);
            ShowInTaskbar = false;
            WindowState = FormWindowState.Maximized;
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

    [DllImport("user32.dll", EntryPoint = "IsZoomed")]
    private static extern bool IsOwnedMaximized(nint handle);
}
