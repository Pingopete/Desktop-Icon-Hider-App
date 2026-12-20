using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunFadeTrace(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color iconColor = Color.FromArgb(236, 15, 141);
        Color backdropColor = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, iconColor);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, backdropColor);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Trace backdrop setup failed.");

        Point center = new(scope.X + 80, scope.Y + 47);
        Rectangle[] rectangles =
        [
            TraceTile(center, -42, -25), TraceTile(center, 42, -25),
            TraceTile(center, -42, 25), TraceTile(center, 42, 25),
            TraceTile(center, -27, 0), TraceTile(center, 27, 0),
            TraceTile(center, -64, 0), TraceTile(center, 64, 0)
        ];
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope);
        var snapshot = new DesktopItems(host.Handle, 0, scope, Color.Empty, rectangles, Live: layer);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(snapshot, scope, 1), "Trace layout failed.");
        Frame(effect, scope, null);
        var radius = new FadeRadius(108);
        var timer = Stopwatch.StartNew();
        for (int step = 0; step < 20; ++step)
        {
            Point pointer = step < 9 ? center : step < 14 ? new Point(center.X + (step - 9) * 13, center.Y) :
                new Point(center.X + (19 - step) * 13, center.Y);
            long start = timer.ElapsedMilliseconds;
            Check(effect.Apply(scope, pointer, out bool exposed, radius) && exposed, "Trace frame failed.");
            Pump();
            byte[] expected = rectangles.Select(tile =>
                radius.CoverOpacity(tile, pointer)).ToArray();
            byte[] actual = rectangles.Select(tile => ReadAlpha(TileCenter(tile), iconColor, backdropColor)).ToArray();
            for (int a = 0; a < actual.Length; a++)
            {
                for (int b = a + 1; b < actual.Length; b++)
                {
                    int difference = actual[a] - actual[b];
                    if (expected[a] == expected[b])
                        Check(Math.Abs(difference) <= 12, $"Equal-distance icons diverged on frame {step}: {actual[a]} vs {actual[b]}.");
                    else if (expected[a] < expected[b])
                        Check(difference <= 12, $"Farther icon led a nearer one on frame {step}: {actual[a]} vs {actual[b]}.");
                    else
                        Check(difference >= -12, $"Farther icon led a nearer one on frame {step}: {actual[b]} vs {actual[a]}.");
                }
            }
            if (step is 8 or 19)
                Check(actual.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) <= 12),
                    "The initial hold or return from reversal did not reproduce the warm band opacities.");
            report.AppendLine($"{step:00} +{start,4}ms at x{pointer.X - center.X,3}, apply+paint {timer.ElapsedMilliseconds - start,3}ms | " +
                $"wanted [{string.Join(",", expected)}] | drawn [{string.Join(",", actual)}]");
        }
    }

    private static Rectangle TraceTile(Point center, int x, int y) => new(center.X + x - 7, center.Y + y - 7, 14, 14);

    private static Point TileCenter(Rectangle tile) => new(tile.X + tile.Width / 2, tile.Y + tile.Height / 2);

    private static byte ReadAlpha(Point point, Color icon, Color wallpaper)
    {
        Color sample = Pixels(point);
        return (byte)Math.Clamp(Math.Round(255.0 * (icon.R - sample.R) / (icon.R - wallpaper.R)), 0, 255);
    }
}

