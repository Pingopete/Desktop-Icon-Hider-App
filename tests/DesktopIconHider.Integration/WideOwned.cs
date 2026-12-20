using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunWideOwned(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        using var host = new FixtureWindow(scope, Color.FromArgb(236, 15, 141));
        host.Show();
        Pump();
        using var wallpaper = new IconCover(scope, Color.FromArgb(24, 124, 220));
        Check(wallpaper.SetOpacity(255) && wallpaper.PlaceAfter(host.Handle), "Owned wide fixture backdrop was unavailable.");
        var layer = new WallpaperEngineLayer(wallpaper.Handle, wallpaper.Handle, Native.WindowProcess(wallpaper.Handle), scope);
        Rectangle[] icons = Enumerable.Range(0, 107).Select(index =>
            new Rectangle(scope.Left + 4 + index % 12 * 12, scope.Top + 4 + index / 12 * 10, 5, 4)).ToArray();
        var timings = new List<double>();
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, icons, Live: layer), scope, 1),
            "Owned wide fixture layout could not be initialized.");
        // Fit many distinct icon sites into a small owned viewport without
        // masking any of the user's real app content during this check.
        var radius = new FadeRadius(193);
        Point pointer = new(scope.Left + 10, scope.Top + 11);
        byte[] palette = BuildPalette(icons.Select(icon => radius.CoverOpacity(icon, pointer)));
        long started = Stopwatch.GetTimestamp();
        bool complete = false;
        int lastMatch = 0;
        for (int step = 0; step < 43; step++)
        {
            long before = Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, pointer, out bool exposed, radius, 500, () => pointer) && exposed,
                $"Owned wide fixture frame failed: {effect.Failure}.");
            timings.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
            Pump();
            var covers = ReadOwnCovers(scope).Where(tile => IsAbove(tile.Handle, host.Handle)).ToArray();
            lastMatch = 0;
            foreach (Rectangle icon in icons)
            {
                Point center = TileCenter(icon);
                byte expected = palette[radius.CoverOpacity(icon, pointer)];
                byte actual = ComposedOpacity(covers, center);
                if (actual == expected)
                    lastMatch++;
            }
            if (lastMatch == icons.Length)
            {
                complete = true;
                break;
            }
        }
        report.AppendLine($"Owned wide fixture: {lastMatch}/{icons.Length} exact geometric opacities after " +
            $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms, including cold band setup.");
        double[] sorted = timings.Order().ToArray();
        report.AppendLine($"Wide fixture Apply time: n={sorted.Length}, median={sorted[sorted.Length / 2]:F2} ms, " +
            $"p95={sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1]:F2} ms, max={sorted[^1]:F2} ms.");
        Check(complete, "The wide fixture did not reach the expected opacity for all 107 icons.");
        int error = icons.Max(icon => Math.Abs(radius.CoverOpacity(icon, pointer) - palette[radius.CoverOpacity(icon, pointer)]));
        report.AppendLine($"Wide fixture maximum approximation error from ungrouped alpha: {error}/255.");
        int[] pixelErrors = icons.Select(icon => Math.Abs(palette[radius.CoverOpacity(icon, pointer)] -
            ReadAlpha(TileCenter(icon), Color.FromArgb(236, 15, 141), Color.FromArgb(24, 124, 220)))).ToArray();
        report.AppendLine($"Visible wide fixture checked {pixelErrors.Length} owned icon pixels. Maximum group rendering error {pixelErrors.Max()}/255.");
        Check(pixelErrors.Max() <= 3 && error <= 12, "The composed wide sweep diverged from the bounded opacity plan.");
    }
}

