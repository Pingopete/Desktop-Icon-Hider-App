using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args is ["--native-taskbar-guard", var nativeToken])
            return RunNativeTaskbarGuard(nativeToken);
        if (args is ["--taskbar-owner-fixture", var directory])
            return TaskbarOwnerFixture(directory);
#if NATIVE_TASKBAR_FADE
        if (args is ["--taskbar-sim-guard", var simToken])
            return TaskbarSim.Guard(simToken);
#endif
        if (args is ["--taskbar-guard-fixture", var token])
            return TaskbarGuardFixture(token);
        if (args is not [var mode, var path])
            return 2;
        var report = new StringBuilder();
        HdrBlend.Override = false; // the expected pixels do not depend on this display
        try
        {
            switch (mode)
            {
                case "--checks": RunChecks(report, path); break;
                case "--taskbar-lease": RunTaskbarLeaseChecks(report, path); break;
                case "--taskbar-gradient": RunGradientFixture(report); break;
                case "--native-taskbar-trial": RunNativeTaskbarTrial(report, path); break;
                case "--native-cached-taskbar": RunNativeCachedTaskbar(report, path); break;
                case "--taskbar-readiness": ReadNativeTaskbarReadiness(report); break;
                case "--fixture": RunFixture(report); break;
                case "--fade-trace": RunFadeTrace(report); break;
                case "--gradients": RunGradients(report, true); break;
                case "--crowded": RunCrowdedSweep(report); break;
                case "--gradients-baseline": RunGradients(report, false); break;
                case "--edge": RunOuterEdge(report); break;
                case "--flicker": RunMovingEdge(report, true); break;
                case "--flicker-baseline": RunMovingEdge(report, false); break;
                case "--tail-drag": RunTailAndMarquee(report); break;
                case "--idle": RunIdleFade(report); break;
                case "--live": RunLive(report); break;
                case "--observe-icons": ObserveRunningIconFades(report); break;
                case "--cover-order-probe": RunCoverOrderProbe(report); break;
                case "--artwork-catalog": RunArtworkCatalog(report); break;
                case "--artwork-pixels": RunArtworkPixels(report); break;
                case "--taskbar-artwork-capture": RunTaskbarArtworkCapture(report, path); break;
                case "--wide-owned": RunWideOwned(report); break;
#if NATIVE_TASKBAR_FADE
                case "--taskbar-states": TaskbarSim.Run(report, path, TaskbarSim.States); break;
                case "--taskbar-states-hdr": HdrBlend.Override = true; TaskbarSim.Run(report, path, TaskbarSim.States); break;
                case "--taskbar-windows": TaskbarSim.Run(report, path, TaskbarSim.Windows); break;
                case "--cover-memory": RunCoverMemory(report); break;
                case "--bar-probe": RunBarProbe(report); break;
                case "--theme": RunTheme(report, path); break;
                case "--hdr-fade": RunHdrFade(report); break;
                case "--strip-steps": RunStripSteps(report); break;
                case "--taskbar-coverage": TaskbarSim.Run(report, path, TaskbarSim.Coverage); break;
                case "--taskbar-hover": TaskbarSim.Run(report, path, TaskbarSim.Hover); break;
#endif
                case "--icon-transitions": RunIconTransitions(report); break;
                case "--desktop-return": RunDesktopReturn(report, path); break;
                case "--hover-plates": RunHoverPlates(report); break;
                case "--native-compare": RunNativeCompare(report, path); break;
                case "--tile-compare": RunTileCompare(report, path); break;
                case "--perf": RunPerformance(report); break;
                case "--latency": RunVisibleLatency(report); break;
                case "--latency-tail": RunVisibleLatency(report, FadeSettings.DefaultTailMilliseconds); break;
                case "--refresh-probe": RunRefreshProbe(report); break;
                default: return 2;
            }
            File.WriteAllText(path, report.ToString());
            return 0;
        }
        catch (Exception error)
        {
            report.AppendLine($"FAIL: {error.Message}");
            File.WriteAllText(path, report.ToString());
            return 1;
        }
    }

    private static void RunLive(StringBuilder report)
    {
        Screen main = Screen.PrimaryScreen ?? throw new InvalidOperationException("No primary display.");
        Rectangle scope = main.WorkingArea;
        DesktopItems items = Task.Run(() => DesktopItems.ReadPrimary(main.Bounds)).GetAwaiter().GetResult();
        Check(items.Live is not null, items.Unavailable ?? "Live wallpaper was expected.");
        Rectangle[] eligible = items.Items.Where(scope.Contains).ToArray();
        Check(eligible.Length > 0, "The production MSAA path yielded no whole primary icons.");
        report.AppendLine($"Production MSAA primary icon count: {eligible.Length}.");

        using var effect = new FadeEffect();
        FadeRadius radius = FadeSettings.Radius(1, main.Bounds.Size);
        uint dpi = Native.GetDpiForSystem();
        double scale = dpi == 0 ? 1 : dpi / 96.0;
        Check(effect.Update(items, scope, scale), "The production magnifier could not create the primary covers.");
        Check(effect.Count == eligible.Distinct().Count(), "Not every eligible primary icon got a cover.");
        var timings = new List<double>();
        for (int frame = 0; frame < 8; frame++)
        {
            long started = Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, null, out bool over, radius) && !over,
                "The production effect rejected an idle frame or incorrectly started a reveal.");
            timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Application.DoEvents();
            Thread.Sleep(33);
        }
        var rest = ReadOwnCovers(scope).Where(tile => tile.Alpha > 0).ToList();
        Check(rest.Count == 1 && rest[0].Alpha == 255, "Idle mode did not use one opaque wallpaper cover.");
        foreach (Rectangle icon in eligible)
        {
            var center = new Point(icon.X + icon.Width / 2, icon.Y + icon.Height / 2);
            Check(ContainsRegion(rest[0], center), "The batched cover region did not include every primary icon.");
        }
        bool foundGap = false;
        for (int x = scope.Left; x < scope.Right && !foundGap; x += 25)
        {
            for (int y = scope.Top; y < scope.Bottom && !foundGap; y += 25)
            {
                var pointInGap = new Point(x, y);
                if (rest[0].Bounds.Contains(pointInGap) && !eligible.Any(icon => Rectangle.Inflate(icon, 6, 6).Contains(pointInGap)))
                {
                    Check(!ContainsRegion(rest[0], pointInGap), "The batched region included wallpaper outside the icon tiles.");
                    foundGap = true;
                }
            }
        }
        Check(foundGap, "There was no gap between icons to validate the region.");
        report.AppendLine($"One opaque cover at rest, clipped to all {eligible.Length} primary icon bounds.");
        double[] ordered = timings.Order().ToArray();
        report.AppendLine($"Apply elapsed time for {rest.Count} covers over {timings.Count} frames: median {ordered[ordered.Length / 2]:F2} ms, max {ordered[^1]:F2} ms (UI pump excluded).");

        nint foreground = Native.GetForegroundWindow();
        bool foregroundIsApp = foreground != items.Desktop &&
            Native.WindowClass(foreground) is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
        Rectangle foregroundBounds = Rectangle.Empty;
        if (foregroundIsApp)
            Native.TryGetVisibleFrame(foreground, out foregroundBounds);

        Point[] exposedIcons = eligible.Select(icon => new Point(icon.Left + icon.Width / 2,
                icon.Top + Math.Min(icon.Height / 2, 20)))
            .Where(candidate => !foregroundBounds.Contains(candidate) &&
                Native.GetAncestor(Native.WindowFromPoint(candidate), 2) == items.Desktop).ToArray();
        Check(exposedIcons.Length > 0, "No exposed primary icon was available for the reveal check.");
        Point point = exposedIcons[0];
        var nearTimings = new List<double>();
        bool desktop = false;
        for (int frame = 0; frame < 14; frame++)
        {
            long started = Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, point, out desktop, radius), "The compositor rejected a reveal frame.");
            Check(desktop, "The selected native icon became occluded during the reveal check.");
            nearTimings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Application.DoEvents();
            Thread.Sleep(33);
        }

        var near = ReadOwnCovers(scope);
        Check(!near.Any(tile => tile.Alpha > 0 && ContainsRegion(tile, point)), "The near icon still has a visible cover.");
        Check(near.Any(tile => tile.Alpha is > 0 and < 255), "No neighboring tile received an intermediate opacity.");
        Check(near.Any(tile => tile.Alpha == 255), "Distant icons were revealed.");
        Check(Native.GetAncestor(Native.WindowFromPoint(point), 2) == items.Desktop,
            "A cover intercepted the desktop hit test.");
        report.AppendLine($"Near-pointer result: {near.Count(tile => tile.Alpha is > 0 and < 255)} partially covered windows " +
            $"and {near.Count(tile => tile.Alpha == 255)} batched opaque window. Desktop hit-test passed.");
        double[] nearOrdered = nearTimings.Order().ToArray();
        report.AppendLine($"Active fade Apply time: median {nearOrdered[nearOrdered.Length / 2]:F2} ms, max {nearOrdered[^1]:F2} ms (UI pump excluded).");

        var sweepTimes = new List<double>();
        var seen = new HashSet<int>();
        foreach (Rectangle bounds in eligible)
        {
            Point next = new(bounds.Left + bounds.Width / 2, bounds.Top + Math.Min(bounds.Height / 2, 20));
            if (!seen.Add(next.Y / 80) || Native.GetAncestor(Native.WindowFromPoint(next), 2) != items.Desktop)
                continue;
            long started = Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, next, out desktop, radius) && desktop, "A pointer sweep frame failed.");
            sweepTimes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Check(ReadOwnCovers(scope).Any(tile => tile.Alpha == 255), "The stable opaque region disappeared during movement.");
            Application.DoEvents();
            Thread.Sleep(30);
            if (sweepTimes.Count == 8)
                break;
        }
        Check(sweepTimes.Count >= 2, "Two exposed pointer sweep points could not be found.");
        double[] sweepOrdered = sweepTimes.Order().ToArray();
        using var process = Process.GetCurrentProcess();
        report.AppendLine($"Pointer sweep: {sweepTimes.Count} positions; median {sweepOrdered[sweepOrdered.Length / 2]:F2} ms, " +
            $"max {sweepOrdered[^1]:F2} ms; working set {process.WorkingSet64 / (1024 * 1024)} MiB.");
        Point offMonitor = new(scope.Right + 10, scope.Top + 20);
        Check(effect.Apply(scope, offMonitor, out desktop, radius) && !desktop, "The other display enabled a reveal.");
        FadeRadius maximum = FadeSettings.Radius(FadeSettings.MaximumMultiplier(main.Bounds.Size), main.Bounds.Size);
        var wide = Stopwatch.StartNew();
        bool allReach = false;
        int matched = 0;
        var wideTimes = new List<double>();
        for (int frame = 0; frame < 36; frame++)
        {
            long started = Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, point, out desktop, maximum), $"A maximum radius frame failed while updating {effect.Failure}.");
            if (!desktop)
            {
                nint root = Native.GetAncestor(Native.WindowFromPoint(point), 2);
                nint activeWindow = Native.GetForegroundWindow();
                report.AppendLine($"Maximum radius test point was interrupted by pointer class {Native.WindowClass(root)}, foreground class {Native.WindowClass(activeWindow)}.");
                Point? replacement = exposedIcons.Cast<Point?>().FirstOrDefault(candidate =>
                    candidate is Point value && Native.GetAncestor(Native.WindowFromPoint(value), 2) == items.Desktop);
                Check(replacement.HasValue && replacement.Value != point, "No alternate exposed primary icon was found.");
                point = replacement!.Value;
                continue;
            }
            wideTimes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Application.DoEvents();
            Thread.Sleep(18);
            var windows = ReadOwnCovers(scope);
            matched = 0;
            byte[] palette = BuildPalette(eligible.Select(icon => maximum.CoverOpacity(icon, point)));
            foreach (Rectangle icon in eligible)
            {
                Point center = new(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
                byte expected = palette[maximum.CoverOpacity(icon, point)];
                byte actual = ComposedOpacity(windows, center);
                if (actual == expected)
                    matched++;
            }
            if (matched != eligible.Length)
                continue;
            allReach = true;
            break;
        }
        report.AppendLine($"Maximum-radius native regions matched {matched} of {eligible.Length} geometric opacities.");
        double[] orderedWide = wideTimes.Order().ToArray();
        report.AppendLine($"Maximum-radius median update {orderedWide[orderedWide.Length / 2]:F2} ms over {wideTimes.Count} warm-up frames.");
        Check(allReach, "The maximum slider value never revealed every primary icon.");
        report.AppendLine($"Maximum radius reached all {eligible.Length} primary icons in {wide.ElapsedMilliseconds} ms.");
        report.AppendLine("PASS: live production bounds, layout, opacity falloff, hit-test, and off-screen gate.");
    }

    private static List<Tile> ReadOwnCovers(Rectangle scope)
    {
        var covers = new List<Tile>();
        uint own = (uint)Environment.ProcessId;
        const int styles = Native.WsExLayered | Native.WsExTransparent | Native.WsExNoActivate | Native.WsExToolWindow;
        var seen = new HashSet<nint>();
        for (nint window = Native.GetTopWindow(0); window != 0 && seen.Add(window); window = Native.GetWindow(window, Native.GwNext))
        {
            if (Native.WindowProcess(window) != own || !Native.IsWindowVisible(window) ||
                (Native.GetWindowLong(window, -20) & styles) != styles)
                continue;
            Check(Native.TryGetWindowBounds(window, out Rectangle bounds) && scope.Contains(bounds),
                "An owned cover left the primary work area.");
            if (Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out _))
                covers.Add(new Tile(window, bounds, alpha));
        }
        return covers;
    }

    private sealed record Tile(nint Handle, Rectangle Bounds, byte Alpha);

    private static bool ContainsRegion(Tile tile, Point point)
    {
        if (!tile.Bounds.Contains(point))
            return false;

        nint region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            int hasRegion = GetWindowRgn(tile.Handle, region);
            return hasRegion == 0 || PtInRegion(region, point.X - tile.Bounds.Left, point.Y - tile.Bounds.Top);
        }
        finally
        {
            DeleteObject(region);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(nint handle, nint region);

    [DllImport("gdi32.dll")]
    private static extern bool PtInRegion(nint region, int x, int y);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

