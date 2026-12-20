using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunMovingEdge(StringBuilder report, bool regression)
    {
        RunMovingEdge(report, regression, 0);
        RunMovingEdge(report, regression, FadeSettings.DefaultTailMilliseconds);
    }

    private static void RunMovingEdge(StringBuilder report, bool regression, int tail)
    {
        Rectangle scope = OwnedViewport(new Size(635, 126), new Point(-475, -16));
        report.AppendLine($"Owned fixture display {Screen.FromRectangle(scope).Bounds}, {CurrentDisplayFrequency(Screen.FromRectangle(scope).DeviceName)} Hz.");
        Color marker = Color.FromArgb(236, 15, 141);
        Color first = Color.FromArgb(24, 124, 220);
        Color second = Color.FromArgb(24, 179, 175);
        using var host = new FixtureWindow(scope, marker) { TopMost = true };
        host.Show();
        Pump();
        using var background = new IconCover(scope, first);
        using var moving = new IconCover(scope, second);
        Check(background.SetOpacity(255) && background.PlaceAfter(host.Handle) &&
            moving.SetOpacity(0) && moving.PlaceAfter(host.Handle), "Moving edge backdrop placement failed.");

        var origin = new Point(scope.Left + 31, scope.Top + 65);
        Rectangle[] edge = [
            TraceTile(origin, 0, -12), TraceTile(origin, 0, 12),
            TraceTile(origin, 12, -12), TraceTile(origin, 12, 12),
            TraceTile(origin, 24, -12), TraceTile(origin, 24, 12)
        ];
        Rectangle[] crowded = Enumerable.Range(0, 19).Select(index =>
            TraceTile(origin, 100 + index * 19, index % 2 == 0 ? -40 : 40)).ToArray();

        var layer = new WallpaperEngineLayer(background.Handle, background.Handle,
            Native.WindowProcess(background.Handle), scope);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, [.. edge, .. crowded],
            Live: layer), scope, 1), "Moving edge layout failed.");
        FadeRadius radius = FadeSettings.Radius(FadeSettings.DefaultMultiplier, new Size(3840, 2160));

        for (int frame = 0; frame < 35; ++frame)
        {
            Check(effect.Apply(scope, null, out _, radius, tail, () => null), $"Moving edge setup failed: {effect.Failure}");
            Pump();
        }

        Point[] centers = edge.Select(TileCenter).ToArray();
        var samples = new List<(long Milliseconds, Color[] Pixels)>();
        var updates = new List<(long Elapsed, int X)>();
        int maxShades = 0;
        int blocked = 0;
        var phaseCosts = new Dictionary<string, List<double>>();
        effect.Timing = (name, elapsed) => Add(phaseCosts, name, elapsed);
        long start = Stopwatch.GetTimestamp();
        long Time() => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        Point Pointer(int tick)
        {
            // Each slow sweep moves a physical pixel at a time. Passing the
            // outer radius repeatedly creates and retires faint groups.
            int phase = tick % 76;
            int travel = Math.Min(phase, 76 - phase);
            return new Point(origin.X + 512 - travel, origin.Y);
        }

        using var cancel = new CancellationTokenSource();
        Point middle = TileCenter(crowded[8]);
        Rectangle capture = new(origin.X, origin.Y - 42, middle.X - origin.X + 1, 85);
        Task sampling = Task.Run(() =>
        {
            using var bitmap = new Bitmap(capture.Width, capture.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var graphics = Graphics.FromImage(bitmap);
            nint dc = GetDC(0);
            if (dc == 0)
                return;
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    DwmFlush();
                    long time = Time();
                    nint memory = graphics.GetHdc();
                    bool copied;
                    try
                    {
                        copied = BitBlt(memory, 0, 0, capture.Width, capture.Height, dc, capture.X, capture.Y, 0x40CC0020);
                    }
                    finally
                    {
                        graphics.ReleaseHdc(memory);
                    }
                    if (copied)
                    {
                        var pixels = new Color[centers.Length + 1];
                        for (int index = 0; index < centers.Length; index++)
                        {
                            Point point = centers[index];
                            pixels[index] = bitmap.GetPixel(point.X - capture.X, point.Y - capture.Y);
                        }
                        pixels[^1] = bitmap.GetPixel(middle.X - capture.X, middle.Y - capture.Y);
                        samples.Add((time, pixels));
                    }
                    Thread.Sleep(1);
                }
            }
            finally
            {
                ReleaseDC(0, dc);
            }
        });

        using var animation = new ApplicationContext();
        using var scheduler = new FrameClock { Interval = 8 };
        int backdropVersion = -1;
        string? failure = null;
        scheduler.Tick += (_, _) =>
        {
            long elapsed = Time();
            if (updates.Count >= 153 || elapsed >= 16500)
            {
                animation.ExitThread();
                return;
            }
            Point point = Pointer(updates.Count);
            int version = (int)(elapsed / 219 % 2);
            if (version != backdropVersion)
            {
                if (!moving.SetOpacity(version == 1 ? (byte)255 : (byte)0))
                    failure = "Moving edge source could not change.";
                backdropVersion = version;
            }

            if (!effect.Apply(scope, point, out bool exposed, radius, tail, () => point))
                failure = $"Moving edge compositor failed: {effect.Failure}";
            if (!exposed)
            {
                blocked++;
                return;
            }
            if (failure is not null)
            {
                animation.ExitThread();
                return;
            }
            updates.Add((Time(), point.X));
            maxShades = Math.Max(maxShades, crowded.Select(icon => radius.CoverOpacity(icon, point)).Distinct().Count());
        };

        try
        {
            scheduler.Start();
            Application.Run(animation);
        }
        finally
        {
            cancel.Cancel();
            sampling.GetAwaiter().GetResult();
        }

        Check(failure is null, failure ?? "");
        Check(samples.Count >= 70 && updates.Count >= 110 && maxShades > FadeBands.PartialCapacity,
            $"Insufficient samples, ticks or crowded shades: {samples.Count}/{updates.Count}/{maxShades}; {blocked} blocked ticks.");
        int missing = 0, nearEdge = 0, badColor = 0, white = 0, high = 0, unequal = 0, flickers = 0, worst = 0;
        int movingColors = 0;
        int lagged = 0;
        int updateIndex = 0;
        int[,] last = new int[centers.Length, 3];
        int previousG = -1;
        foreach ((long elapsed, Color[] colors) in samples)
        {
            if (elapsed < 180)
                continue;
            while (updateIndex + 1 < updates.Count && updates[updateIndex + 1].Elapsed <= elapsed)
                updateIndex++;
            if (updates[updateIndex].Elapsed > elapsed)
                continue;
            Point point = new(updates[updateIndex].X, origin.Y);
            if (elapsed - updates[updateIndex].Elapsed > 100)
                lagged++;
            if (previousG != -1 && Math.Abs(previousG - colors[^1].G) >= 8)
                movingColors++;
            previousG = colors[^1].G;
            for (int i = 0; i < centers.Length; i++)
            {
                Color pixel = colors[i];
                int brightness = (int)Math.Round(255.0 * (pixel.R - first.R) / (marker.R - first.R));
                int recent = 0;
                int minimum = 255;
                for (int u = updateIndex; u >= 0; u--)
                {
                    int requested = 255 - radius.CoverOpacity(edge[i], new Point(updates[u].X, origin.Y));
                    recent = Math.Max(recent, requested);
                    minimum = Math.Min(minimum, requested);
                    if (updates[u].Elapsed < elapsed - 90)
                        break;
                }
                if (recent > 11)
                    continue;
                nearEdge++;
                byte a = (byte)(255 - Math.Clamp(brightness, 0, 255));
                Color lo = Blend(marker, first, a);
                Color hi = Blend(marker, second, a);
                int tolerance = 5;
                bool offPalette = pixel.R < first.R - tolerance || pixel.R > marker.R + tolerance ||
                    pixel.G < lo.G - tolerance || pixel.G > hi.G + tolerance ||
                    pixel.B < hi.B - tolerance || pixel.B > lo.B + tolerance;
                if (offPalette)
                    badColor++;
                if (pixel.R >= 218 && pixel.G >= 218 && pixel.B >= 218)
                    white++;
                if (brightness < minimum - 4)
                    missing++;
                int excess = brightness - recent;
                if (excess > 4)
                    high++;
                worst = Math.Max(worst, excess);
                if (i % 2 == 0 && Math.Abs(pixel.R - colors[i + 1].R) > 4)
                    unequal++;
                if (last[i, 0] >= 180 && elapsed - last[i, 0] < 120 &&
                    Math.Abs(point.X - last[i, 2]) <= 5 &&
                    Math.Abs(brightness - last[i, 1]) > 5)
                {
                    if (flickers < 10)
                        report.AppendLine($"Change {i} at {elapsed} ms, x={point.X - origin.X}: {last[i,1]}→{brightness}; geometric window {minimum}..{recent}.");
                    flickers++;
                }
                last[i, 0] = (int)elapsed;
                last[i, 1] = brightness;
                last[i, 2] = point.X;
            }
        }

        report.AppendLine($"Tail {tail} ms: {samples.Count} sampled frames, {updates.Count} pointer updates, " +
            $"{maxShades} simultaneous crowded shades, {movingColors} backdrop changes, {blocked} occluded ticks and {lagged} samples over 100 ms from a submitted pointer.");
        report.AppendLine($"Near edge: {nearEdge} pixel samples, {badColor} foreign colors ({white} white), " +
            $"{high} overshoots, max excess {worst}/255; {unequal} twin mismatches, {flickers} abrupt brightness changes, {missing} below-range samples.");
        Report(phaseCosts, report);
        if (regression)
        {
            Check(movingColors >= 10, "The moving edge fixture did not continue showing current wallpaper.");
            Check(badColor == 0 && white == 0 && high == 0 && unequal == 0 && missing == 0,
                "The moving edge showed a flash, inconsistent twins, or unexpected opacity.");
        }
    }

}
