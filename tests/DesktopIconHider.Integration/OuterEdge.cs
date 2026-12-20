using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunOuterEdge(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color iconColor = Color.FromArgb(236, 15, 141);
        Color backdropColor = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, iconColor);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, backdropColor);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Edge backdrop setup failed.");

        Point center = new(scope.X + 43, scope.Y + 46);
        Rectangle[] icons = [TraceTile(center, 0, -14), TraceTile(center, 0, 14)];
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope);
        DesktopItems snapshot = new(host.Handle, 0, scope, Color.Empty, icons, Live: layer);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(snapshot, scope, 1), "Edge layout setup failed.");
        Frame(effect, scope, null);
        FadeRadius radius = new(Math.Sqrt(64 * 64 + 14 * 14) + 0.25);
        Point inner = new(center.X + 63, center.Y);
        Frame(effect, scope, inner, radius);
        int[] steps = [67, 65, 64, 63, 64, 65, 64, 63, 62, 64, 65, 67];
        foreach (int step in steps)
        {
            Point pointer = new(center.X + step, center.Y);
            Check(effect.Apply(scope, pointer, out bool over, radius) && over, "The edge pointer was not exposed.");
            Pump();
            int ideal = 255 - radius.CoverOpacity(icons[0], pointer);
            int first = 255 - ReadAlpha(TileCenter(icons[0]), iconColor, backdropColor);
            int second = 255 - ReadAlpha(TileCenter(icons[1]), iconColor, backdropColor);
            report.AppendLine($"Edge x={step}: intended icon brightness {ideal}/255, pixels {first}/255 and {second}/255.");
            int expected = ideal;
            Check(Math.Abs(first - second) <= 2, "Equidistant faint icons flickered differently.");
            Check(Math.Abs(first - expected) <= 2 && first <= 5, "The outer edge showed an unexpected brightness step.");
            if (ideal == 0)
                Check(first <= 1, "Off allowed residual visibility beyond the radius.");
        }
    }
}

