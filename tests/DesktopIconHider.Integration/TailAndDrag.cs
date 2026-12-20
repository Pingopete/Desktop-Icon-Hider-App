using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void CheckTailAndDrag(StringBuilder report)
    {
        var idle = new IdleFade();
        var station = new Point(90, 150);
        Check(idle.Sample(station, 3000, 0) == 255 && idle.Sample(station, 3000, 2000) == 255 &&
            idle.Sample(station, 3000, 3500) == 128 && idle.Sample(station, 3000, 5000) == 0,
            "Idle timing did not follow the hold, midpoint and deadline.");
        station.X++;
        Check(idle.Sample(station, 3000, 5001) == 255 && idle.Sample(station, 3000, 10001) == 0 &&
            idle.Sample(station, 0, 10002) == 255 && idle.Sample(station, 0, 40000) == 255,
            "A one-pixel move or Off failed to restore proximity fading.");
        Check(idle.Sample(station, 100, 40001) == 255 && idle.Sample(station, 100, 42101) == 0,
            "Re-enabling a short fade reused the idle time from Off.");
        report.AppendLine("PASS: idle pause, timed fade, one-pixel wake and disabled mode.");
        var icon = new Rectangle(15, 15, 30, 30);
        var smooth = new VisibilityTail();
        var sparse = new VisibilityTail();
        Check(smooth.Sample(icon, 255, 2000, 0) == 255 && sparse.Sample(icon, 255, 2000, 0) == 255,
            "Initial reveal was delayed by the tail.");
        for (int now = 15; now < 1000; now += 15)
            smooth.Sample(icon, 0, 2000, now);
        Check(smooth.Sample(icon, 0, 2000, 1000) == 128 && sparse.Sample(icon, 0, 2000, 1000) == 128,
            "Different frame cadences changed elapsed-time fade.");
        Check(smooth.Sample(icon, 0, 2000, 2000) == 0 && !smooth.HasHistory, "A full tail exceeded two seconds.");
        Check(sparse.Sample(icon, 0, 0, 1100) == 0 && !sparse.HasHistory, "Off retained visibility.");
        Check(sparse.Sample(icon, 40, 2000, 2000) == 40 && sparse.Sample(icon, 0, 2000, 2400) == 0,
            "A dim icon did not expire sooner.");
        sparse.Sample(icon, 200, 1200, 3000);
        byte crossed = sparse.Sample(icon, 0, 1200, 3200);
        Check(crossed is > 0 and < 200, "Quick pointer sweep did not leave a decreasing tail.");
        Check(sparse.Sample(icon, 230, 1200, 3210) == 230, "Re-entry failed to brighten immediately.");
        sparse.Clear();
        Check(sparse.Sample(icon, 0, 1200, 3300) == 0, "Clearing effect state resurrected a tail.");

        var drag = new DesktopDrag();
        var threshold = new Size(4, 4);
        var here = new Point(25, 25);
        Check(!drag.Sample(true, here, true, threshold), "A button already held on startup armed a drag.");
        Check(!drag.Sample(true, new Point(40, 40), true, threshold), "An unobserved down event armed a drag.");
        Check(!drag.Sample(false, here, false, threshold), "A release armed a drag.");
        Check(!drag.Sample(true, here, true, threshold) && !drag.Sample(true, new Point(28, 27), true, threshold),
            "A click or movement below threshold became a drag.");
        Check(!drag.Sample(false, here, true, threshold), "A click release became a drag.");
        Check(!drag.Sample(true, here, false, threshold) && !drag.Sample(true, new Point(42, 45), true, threshold),
            "A press that began on an app or secondary display armed a desktop drag.");
        drag.Sample(false, here, true, threshold);
        Check(!drag.Sample(true, here, true, threshold) && drag.Sample(true, new Point(30, 27), true, threshold),
            "An eligible primary-button drag did not cross its threshold.");
        Check(drag.Sample(true, null, false, threshold), "The drag ended when the pointer left the display.");
        Check(!drag.Sample(false, here, true, threshold), "A released primary-button drag stayed active.");
        Check(ShellCoverage.IsSurface("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost") &&
            ShellCoverage.IsSurface("Windows.UI.Core.CoreWindow", "ShellExperienceHost") &&
            !ShellCoverage.IsSurface("Windows.UI.Core.CoreWindow", "FullscreenGame") &&
            !ShellCoverage.IsSurface("UnrelatedClass", "StartMenuExperienceHost"),
            "Shell-only fullscreen classification accepted unrelated windows.");
        report.AppendLine("PASS: monotonic-time fade, frame cadence, Off, two-second maximum, short dim release, re-entry, and click/drag state.");
    }

    private static void RunIdleFade(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Screen screen = Screen.FromRectangle(scope);
        Check(screen.Primary, "Idle fade must be tested on the primary display.");
        report.AppendLine($"Idle fade on primary {screen.Bounds}, {CurrentDisplayFrequency(screen.DeviceName)} Hz.");
        Color icon = Color.FromArgb(236, 15, 141);
        Color paper = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, icon);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, paper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Idle backdrop setup failed.");
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle, Native.WindowProcess(backdrop.Handle), scope);
        var cursor = new Point(scope.Left + 19, scope.Top + 35);
        Rectangle[] icons = [TraceTile(cursor, 0, 0), TraceTile(cursor, 54, 0)];
        var radius = new FadeRadius(110);
        foreach (bool live in new[] { false, true })
        {
            using var effect = new FadeEffect(() => host.Handle);
            var snapshot = new DesktopItems(host.Handle, 0, scope, live ? Color.Empty : paper, icons, Live: live ? layer : null);
            Check(effect.Update(snapshot, scope, 1), "Idle fixture could not set up the layout.");
            int tail = live ? 2000 : 0;
            const int duration = 1500;
            Frame(effect, scope, null, radius);
            var sw = Stopwatch.StartNew();
            var values = new List<int>();
            int near = -1, far = -1;
            while (sw.ElapsedMilliseconds < IdleFade.DelayMilliseconds + duration + 350)
            {
                Check(effect.Apply(scope, cursor, out bool over, radius, tail, () => cursor, duration) && over,
                    "The idle pointer did not reach the fixture.");
                Pump();
                near = 255 - ReadAlpha(cursor, icon, paper);
                far = 255 - ReadAlpha(TileCenter(icons[1]), icon, paper);
                if (sw.ElapsedMilliseconds is > 850 and < 1800)
                    Check(near >= 251 && far is > 80 and < 215, "The idle pause lost distance contrast.");
                if (sw.ElapsedMilliseconds > 1750)
                    values.Add(near);
            }
            Check(near <= 3 && far <= 3 && values.Distinct().Count() >= 6 &&
                values.Zip(values.Skip(1)).All(pair => pair.Second <= pair.First + 3),
                "Idle dimming did not reach zero smoothly.");
            Point wake = new(cursor.X + 1, cursor.Y);
            Check(effect.Apply(scope, wake, out _, radius, tail, () => wake, duration), "Idle wake failed.");
            Pump();
            AssertColor("Tiny movement reveals the center", Pixels(cursor), icon, report);
            report.AppendLine($"PASS: live wallpaper {live}, tail {tail} ms, {values.Distinct().Count()} idle shades, final {near}/255 and {far}/255.");
        }
    }

    private static void RunTailAndMarquee(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color marker = Color.FromArgb(236, 15, 141);
        Color wallpaper = Color.FromArgb(24, 124, 220);
        Color selection = Color.FromArgb(38, 178, 246);
        using var host = new FixtureWindow(scope, marker) { TopMost = true };
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, wallpaper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Tail fixture backdrop setup failed.");
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope);
        Rectangle first = new(scope.X + 15, scope.Y + 19, 24, 24);
        Rectangle second = new(scope.X + 106, scope.Y + 19, 24, 24);
        Point icon = TileCenter(first);
        Point untouched = TileCenter(second);
        Point gap = new(scope.X + 64, scope.Y + 31);
        Point secondary = new(scope.Right + 20, scope.Top);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, [first, second], Live: layer),
            scope, 1), "Tail fixture icon layout failed.");
        FadeRadius radius = new(42);
        Frame(effect, scope, null, radius);
        nint root = Native.GetAncestor(Native.WindowFromPoint(icon), 2);
        report.AppendLine($"Idle sample root '{Native.WindowClass(root)}', owned host: {root == host.Handle}.");
        AssertColor("tail fixture idle", Pixels(icon), wallpaper, report);
        Check(effect.Apply(scope, icon, out bool exposed, radius, 2000) && exposed, "Pointer was not over fixture icon.");
        Pump();
        AssertColor("tail reveal is immediate", Pixels(icon), marker, report);

        var clock = Stopwatch.StartNew();
        int previous = 255;
        var intermediateShades = new HashSet<int>();
        bool ended = false;
        for (int frame = 0; frame < 24; frame++)
        {
            Check(effect.Apply(scope, secondary, out exposed, radius, 2000) && !exposed,
                "The secondary pointer incorrectly reached the desktop.");
            Pump();
            int brightness = 255 - ReadAlpha(icon, marker, wallpaper);
            report.AppendLine($"Elapsed {clock.ElapsedMilliseconds} ms, visible icon brightness {brightness}/255.");
            Check(brightness <= previous + 4, "A releasing icon brightened during its tail.");
            previous = brightness;
            if (brightness is > 5 and < 247)
                intermediateShades.Add(brightness);
            AssertColor("unvisited icon stays masked", Pixels(untouched), wallpaper, report);
            if (brightness <= 4)
            {
                ended = true;
                break;
            }
            Thread.Sleep(55);
        }
        Check(intermediateShades.Count >= 4 && ended,
            $"The on-screen tail only showed {intermediateShades.Count} intermediate shades before it finished.");
        Check(effect.Apply(scope, icon, out _, radius, 2000), "Tail re-entry failed.");
        Pump();
        Check(effect.Apply(scope, secondary, out _, radius, 0), "Disabling the tail failed.");
        Pump();
        AssertColor("Off hides immediately", Pixels(icon), wallpaper, report);

        var drag = new DesktopDrag();
        var threshold = new Size(4, 4);
        Check(effect.IsExposedBackground(scope, gap), "The owned background was not eligible for selection.");
        Check(!effect.IsExposedBackground(scope, icon), "A press on an icon should not start a desktop marquee.");
        drag.Sample(false, gap, true, threshold);
        Check(!drag.Sample(true, gap, true, threshold), "A click suspended the icon covers.");
        AssertColor("click leaves covers active", Pixels(icon), wallpaper, report);
        host.Marquee = new Rectangle(5, 8, scope.Width - 10, 61);
        host.MarqueeColor = selection;
        host.Invalidate();
        Check(drag.Sample(true, new Point(gap.X + 6, gap.Y + 6), true, threshold), "A desktop drag did not start.");
        Check(effect.SuspendForSelection(), "Could not suspend covers for the marquee.");
        Pump();
        AssertColor("marquee across icon", Pixels(icon), selection, report);
        AssertColor("marquee across gap", Pixels(gap), selection, report);
        host.Marquee = Rectangle.Empty;
        host.Invalidate();
        Check(!drag.Sample(false, gap, true, threshold), "Selection did not release.");
        Frame(effect, scope, null, radius);
        AssertColor("wallpaper restored after selection", Pixels(icon), wallpaper, report);
        AssertColor("no stale marquee pixel", Pixels(gap), marker, report);
        report.AppendLine("PASS: visible temporal release, secondary scope, Off, and owned selection marquee.");
    }
}

