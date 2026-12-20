using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunCrowdedSweep(StringBuilder report)
    {
        Rectangle scope = OwnedViewport(new Size(610, 106), new Point(-460, 0));
        Screen display = Screen.FromRectangle(scope);
        Check(display.Primary && display.Bounds.Contains(scope), "Sweep must run on the primary display.");
        report.AppendLine($"Primary display {display.Bounds}, {CurrentDisplayFrequency(display.DeviceName)} Hz, test area {scope}.");
        Color marker = Color.FromArgb(236, 15, 141);
        Color wallpaper = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, marker) { TopMost = true };
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, wallpaper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Crowded backdrop setup failed.");
        Point start = new(scope.Left + 27, scope.Top + 52);
        var icons = Enumerable.Range(0, 30).Select(i => TraceTile(start, i * 15, i % 2 == 0 ? 18 : -18)).ToArray();
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle, Native.WindowProcess(backdrop.Handle), scope);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, icons, Live: layer), scope, 1), "Crowded layout failed.");
        var radius = new FadeRadius(485);
        var observed = new List<int>();
        var times = new List<double>();
        int maxError = 0, maxConcurrent = 0;
        for (int frame = -40; frame < 96; ++frame)
        {
            Point pointer = new(start.X + 522 - Math.Max(0, frame), start.Y);
            long begin = System.Diagnostics.Stopwatch.GetTimestamp();
            Check(effect.Apply(scope, pointer, out bool over, radius, 0, () => pointer) && over,
                $"Crowded sweep failed: {effect.Failure}");
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            Pump();
            if (frame < 0)
                continue;
            times.Add(ms);
            int value = ReadAlpha(TileCenter(icons[14]), marker, wallpaper);
            observed.Add(value);
            maxError = Math.Max(maxError, Math.Abs(value - radius.CoverOpacity(icons[14], pointer)));
            if (frame % 12 == 0)
            {
                var values = icons.Select(icon => ReadAlpha(TileCenter(icon), marker, wallpaper)).ToArray();
                maxConcurrent = Math.Max(maxConcurrent, values.Where(value => value is > 0 and < 255).Distinct().Count());
                for (int i = 0; i < icons.Length; i++)
                    maxError = Math.Max(maxError, Math.Abs(values[i] - radius.CoverOpacity(icons[i], pointer)));
            }
        }
        var changes = observed.Zip(observed.Skip(1), (a, b) => a - b).ToArray();
        report.AppendLine($"Crowded 1px sweep: {observed.Distinct().Count()} shades in {observed.Count} frames, " +
            $"{maxConcurrent} simultaneous partial shades, largest jump {changes.Max(change => Math.Abs(change))}/255, " +
            $"{changes.Count(change => change < -1)} reversals, max error {maxError}/255, median Apply {times.Order().ElementAt(times.Count / 2):F2} ms.");
        Check(maxConcurrent >= 20 && observed.Distinct().Count() >= 52 && changes.All(change => change is >= -2 and <= 5) && maxError <= 4,
            "Crowded icons skipped shades, reversed direction or strayed from the distance curve.");
    }

    private static byte ComposedOpacity(IEnumerable<Tile> covers, Point point)
    {
        double transmission = 255;
        foreach (Tile tile in covers)
        {
            if (tile.Alpha != 0 && ContainsRegion(tile, point))
                transmission *= (255 - tile.Alpha) / 255.0;
        }
        return (byte)Math.Round(255 - transmission);
    }

    private static byte[] BuildPalette(IEnumerable<byte> requests)
    {
        byte[] sorted = requests.Where(alpha => alpha is > 0 and < 255).Distinct().Order().ToArray();
        var palette = new byte[256];
        palette[255] = 255;
        foreach (byte alpha in sorted)
            palette[alpha] = sorted.Length > FadeBands.PartialCapacity ? FadeBands.ForOpacity(alpha).Opacity : alpha;
        return palette;
    }

    private static void RunGradients(StringBuilder report, bool regression)
    {
        Rectangle scope = OwnedViewport(new Size(525, 94), new Point(-365, 0));
        Color marker = Color.FromArgb(236, 15, 141);
        Color wallpaper = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, marker);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, wallpaper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Gradient backdrop setup failed.");
        Point center = new(scope.Left + 45, scope.Top + 46);
        Rectangle[] icons = [
            TraceTile(center, 0, -17), TraceTile(center, 0, 17),
            TraceTile(center, 28, -17), TraceTile(center, 28, 17)
        ];
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, icons, Live: layer), scope, 1),
            "Gradient layout failed.");
        var radius = FadeSettings.Radius(FadeSettings.DefaultMultiplier, new Size(3840, 2160));
        const int tail = FadeSettings.DefaultTailMilliseconds;
        Point pointer = new(center.X + 344, center.Y);
        for (int frame = 0; frame < 22; ++frame)
        {
            Check(effect.Apply(scope, pointer, out bool exposed, radius, tail, () => pointer) && exposed,
                $"Gradient warmup failed: {effect.Failure}.");
            Pump();
        }
        var observed = new List<int>();
        int worstError = 0;
        int worstEquality = 0;
        int wrongOrder = 0;
        for (int offset = 344; offset >= 154; offset -= 3)
        {
            pointer = new Point(center.X + offset, center.Y);
            Check(effect.Apply(scope, pointer, out bool exposed, radius, tail, () => pointer) && exposed,
                $"Gradient step failed: {effect.Failure}.");
            Pump();
            int first = ReadAlpha(TileCenter(icons[0]), marker, wallpaper);
            int twin = ReadAlpha(TileCenter(icons[1]), marker, wallpaper);
            int nearer = ReadAlpha(TileCenter(icons[2]), marker, wallpaper);
            int ideal = radius.CoverOpacity(icons[0], pointer);
            worstError = Math.Max(worstError, Math.Abs(first - ideal));
            worstEquality = Math.Max(worstEquality, Math.Abs(first - twin));
            if (nearer > first + 2)
                wrongOrder++;
            observed.Add(first);
        }
        int[] changes = observed.Zip(observed.Skip(1), (a, b) => a - b).ToArray();
        int[] distinctChanges = changes.Where(change => change > 0).Order().ToArray();
        report.AppendLine($"Owned 4K-default ({radius.Outer:F1}px, {tail}ms) 3px midrange sweep: {observed.Count} frames, " +
            $"{observed.Distinct().Count()} visible shades, median nonzero alpha change {distinctChanges[distinctChanges.Length/2]}/255, " +
            $"max {changes.Max()}/255, reversals {changes.Count(change => change < -1)}, " +
            $"max distance error {worstError}/255, largest twin difference {worstEquality}/255, wrong distance order {wrongOrder} frames.");
        report.AppendLine($"Measured cover alpha: {string.Join(", ", observed)}");
        if (regression)
        {
            Check(observed.Distinct().Count() >= 45 && changes.Max() <= 6 && changes.Min() >= -2,
                "Slow middle sweep skipped visible shades or backtracked.");
            Check(worstError <= 4 && worstEquality <= 2 && wrongOrder == 0,
                "Slow sweep diverged from distance alpha or treated equidistant icons differently.");
        }
    }
}
