using System.Drawing.Imaging;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void CheckStaticWallpaper(StringBuilder report)
    {
        using var image = new Bitmap(32, 16);
        using (var painter = Graphics.FromImage(image))
        {
            painter.FillRectangle(Brushes.Red, 0, 0, 16, 8);
            painter.FillRectangle(Brushes.Blue, 0, 8, 16, 8);
            painter.FillRectangle(Brushes.Lime, 16, 0, 16, 8);
            painter.FillRectangle(Brushes.Yellow, 16, 8, 16, 8);
        }
        var monitor = new Rectangle(-40, 25, 64, 64);
        var desktop = new Rectangle(-104, 25, 128, 64);
        var baseColor = Color.FromArgb(45, 43, 49);

        void Verify(WallpaperPosition position, params (int X, int Y, Color Color)[] samples)
        {
            StaticWallpaper wallpaper = StaticWallpaper.Render(image, monitor, desktop, position, baseColor);
            foreach (var (x, y, expected) in samples)
            {
                // Paint a small cover cropped from the scene, as the real icon window does.
                using var tile = new Bitmap(3, 3, PixelFormat.Format32bppRgb);
                using (var graphics = Graphics.FromImage(tile))
                {
                    nint dc = graphics.GetHdc();
                    try { wallpaper.Paint(dc, new Rectangle(monitor.X + x - 1, monitor.Y + y - 1, 3, 3)); }
                    finally { graphics.ReleaseHdc(dc); }
                }
                Color actual = tile.GetPixel(1, 1);
                Check(Math.Abs(actual.R - expected.R) <= 2 && Math.Abs(actual.G - expected.G) <= 2 &&
                    Math.Abs(actual.B - expected.B) <= 2,
                    $"{position} painted the wrong wallpaper slice at ({x}, {y}): {actual} expected {expected}.");
            }
        }

        Verify(WallpaperPosition.Center, (3, 3, baseColor), (22, 27, Color.Red), (42, 37, Color.Yellow));
        Verify(WallpaperPosition.Tile, (5, 4, Color.Red), (37, 20, Color.Red), (52, 28, Color.Yellow));
        Verify(WallpaperPosition.Stretch, (6, 7, Color.Red), (6, 56, Color.Blue), (58, 7, Color.Lime));
        Verify(WallpaperPosition.Fit, (6, 7, baseColor), (6, 22, Color.Red), (58, 40, Color.Yellow));
        Verify(WallpaperPosition.Fill, (6, 7, Color.Red), (6, 56, Color.Blue), (58, 7, Color.Lime));
        Verify(WallpaperPosition.Span, (6, 7, Color.Lime), (56, 56, Color.Yellow));
        report.AppendLine("PASS: static wallpaper crop, placement, scanline orientation and offset displays for all six Windows layouts.");
    }
}
