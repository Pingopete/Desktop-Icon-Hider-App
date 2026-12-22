#if NATIVE_TASKBAR_FADE
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    // The cached taskbar must follow the fade curve without vertical bands,
    // although a dark bar has only about 30 levels between hidden and shown.
    private static void RunStripSteps(StringBuilder report)
    {
        var dock = new Rectangle(0, 2120, 3840, 40);
        var radius = FadeSettings.Radius(4.1357134045893265, new Size(3840, 2160), 0.06);
        using var surface = ArtworkSurface.TryCreate(dock) ?? throw new InvalidOperationException("No strip surface.");
        nint bits = (nint)typeof(ArtworkSurface)
            .GetField("pixels", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(surface)!;
        int[] Pixels()
        {
            var copy = new int[dock.Width * dock.Height];
            System.Runtime.InteropServices.Marshal.Copy(bits, copy, 0, copy.Length);
            return copy;
        }
        static double Channel(int pixel, int shift) => (pixel >> shift) & 255;

        var map = new TaskbarFadeMap();
        long now = 0;
        void Move(int x, int rise = 0) => map.Sample(dock, new Point(x, dock.Top - rise), radius, true, 0, 0, now += 8);
        var random = new Random(5);
        ArtworkTile Flat(int gray) => new(dock.Size,
            Enumerable.Repeat(unchecked((int)0xff000000) | gray * 0x010101, dock.Width * dock.Height).ToArray());
        var detailed = new ArtworkTile(dock.Size, Enumerable.Range(0, dock.Width * dock.Height)
            .Select(_ => unchecked((int)0xff000000) | random.Next(0x1000000)).ToArray());

        foreach (var (name, tile, rise) in new[] { ("dark bar", Flat(30), 0), ("dark bar, pointer above it", Flat(30), 400),
            ("mid gray bar", Flat(100), 0), ("detailed bar", detailed, 0) })
        {
            Move(1900, rise);
            Check(surface.DrawStrip(tile, map.Levels), "The strip was not drawn.");
            int[] drawn = Pixels();
            double worst = 0;
            int aligned = 0, longest = 0;
            foreach (int shift in new[] { 0, 24 })
            {
                int run = 0;
                for (int x = 0; x < dock.Width; x++)
                {
                    double level = map.Levels[x] / 255;
                    bool even = true, up = x > 0, down = x > 0;
                    for (int y = 0; y < dock.Height; y++)
                    {
                        int at = y * dock.Width + x;
                        double exact = Channel(tile.Pixels[at], shift) * level, value = Channel(drawn[at], shift);
                        Check(Math.Abs(value - exact) < 1 && ArtworkBitmap.IsPremultiplied(drawn[at]) &&
                            (level is not (0 or 1) || Math.Abs(value - exact) < 0.001),
                            $"{name}: pixel {x},{y} is {value}, not {exact:F2}.");
                        even &= value == Channel(drawn[x], shift);
                        if (x > 0)
                        {
                            double before = Channel(drawn[at - 1], shift);
                            up &= value > before;
                            down &= value < before;
                        }
                    }
                    if (ReferenceEquals(tile, detailed))
                        continue;
                    aligned += up || down ? 1 : 0;
                    double wanted = Channel(tile.Pixels[0], shift) * level;
                    // The outermost columns may hold nothing at all.
                    bool same = run > 0 && Channel(drawn[x], shift) == Channel(drawn[x - 1], shift);
                    run = !even || wanted <= 0.5 || level == 1 ? 0 : same ? run + 1 : 1;
                    longest = Math.Max(longest, run);
                }
                for (int x = 0; x < dock.Width && !ReferenceEquals(tile, detailed); x += 8)
                    for (int y = 0; y < dock.Height; y += 8)
                    {
                        double difference = 0;
                        for (int i = 0; i < 64; i++)
                            difference += Channel(drawn[(y + i / 8) * dock.Width + x + i % 8], shift) -
                                Channel(tile.Pixels[0], shift) * map.Levels[x + i % 8] / 255;
                        worst = Math.Max(worst, Math.Abs(difference / 64));
                    }
            }
            report.AppendLine($"{name}: widest even band {longest} columns, {aligned} edges over the full height, " +
                $"largest 8x8 mean error {worst:F2} levels.");
            Check(longest <= 6 && aligned == 0 && worst <= 0.2, $"The {name} fades in visible steps.");
        }

        // The pattern depends only on the position. Partial and complete
        // updates agree, and returning to a place gives the same picture.
        ArtworkTile dark = Flat(30);
        Move(1900);
        surface.DrawStrip(dark, map.Levels);
        int[] first = Pixels();
        Move(1903);
        surface.DrawStrip(dark, map.Levels);
        Move(1900);
        surface.DrawStrip(dark, map.Levels);
        Check(first.AsSpan().SequenceEqual(Pixels()), "A still strip changed its pixels.");

        // The unrounded levels stay with the rounded ones while the bar fades in, moves, idles and leaves.
        var moving = new TaskbarFadeMap();
        for (long at = 0; at <= 8000; at += 8)
        {
            Point? pointer = at < 1000 ? new Point(900 + (int)at / 4, 2130) : at < 7000 ? new Point(1150, 2130) :
                at < 7400 ? new Point(2600, 1900) : null;
            moving.Sample(dock, pointer, radius, true, at < 7400 ? 0 : 300, 2300, at, 200);
            for (int x = 0; x < dock.Width; x++)
                Check(Math.Abs(moving.Levels[x] - moving.Brightness[x]) <= 1.51 && moving.Levels[x] is >= 0 and <= 255 &&
                    (at < 7900 || moving.Levels[x] == 0), $"Level {moving.Levels[x]} at {x}, {at} ms is not {moving.Brightness[x]}.");
        }

        var rising = new TaskbarFadeMap();
        for (long at = 0; at < 400; at += 8)
        {
            rising.Sample(dock, new Point(1000, 2130), radius, true, 0, 2300, at, 200);
            for (int x = 1001; x < dock.Width; x++)
                Check(rising.Levels[x] <= rising.Levels[x - 1] + 0.01, $"The fade-in has an edge at {x}, {at} ms.");
        }

        surface.DrawStrip(detailed, map.Levels);
        const int frames = 100;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < frames; i++)
        {
            Move(1900 + i % 2 * 40);
            surface.DrawStrip(detailed, map.Levels);
        }
        report.AppendLine($"Curve and full {dock.Width}x{dock.Height} strip update: {timer.Elapsed.TotalMilliseconds / frames:F2} ms.");
        report.AppendLine("PASS: the cached taskbar fades without bands, keeps its detail and stays still.");
    }
}
#endif
