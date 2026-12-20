using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunArtworkCatalog(StringBuilder report)
    {
        var screen = Screen.PrimaryScreen ?? throw new InvalidOperationException("The primary display was unavailable.");
        DesktopItems items = DesktopItems.ReadPrimary(screen.Bounds, includeNames: true);
        Check(items.Names is not null && items.Names.Length == items.Items.Length && items.Items.Length > 0,
            items.Unavailable ?? "Explorer returned no named desktop icons.");
        var task = DesktopArtwork.ReadAsync(items, Native.GetDpiForSystem(), null);
        Check(task.Wait(TimeSpan.FromSeconds(20)), "Shell artwork extraction timed out.");
        DesktopArtwork result = task.Result;
        report.AppendLine(result.Summary);
        Check(result.Failure is null && result.Tiles.Count > 0, result.Failure ?? "No cached artwork could be matched to Explorer.");
        Check(result.Tiles.All(tile => tile.Key.Size == tile.Value.Size && screen.Bounds.Contains(tile.Key)),
            "A cached image did not match its Explorer bounds.");
        var scope = screen.WorkingArea;
        using var effect = new FadeEffect();
        Check(effect.Update(items, scope, Native.GetDpiForSystem() / 96d), "The desktop layout was unavailable.");
        effect.SetArtwork(result.Tiles);
        Check(effect.CachedArtworkCount > 0, "No eligible artwork surface could be created.");
        report.AppendLine($"Desktop items {items.Items.Length}; extracted artwork {result.Tiles.Count}; safe tiles {effect.CachedArtworkCount}.");
        DesktopArtwork second = DesktopArtwork.ReadAsync(items, Native.GetDpiForSystem(), result).GetAwaiter().GetResult();
        int reused = second.Tiles.Count(tile => result.Tiles.TryGetValue(tile.Key, out ArtworkTile? first) &&
            ReferenceEquals(first, tile.Value));
        Check(reused == result.Tiles.Count, "Reading the same layout did not reuse its artwork.");
        report.AppendLine($"Reused all {reused} existing bitmaps on a second layout read.");
        report.AppendLine("PASS: Shell artwork matched the live desktop and initialized a transparent surface.");
    }

    private static void CheckArtworkSettings(StringBuilder report, string path)
    {
        Size display = new(3840, 2160);
        var options = new FadePreferences(1, CacheIconArtwork: true);
        string cachePath = path + ".artwork-settings";
        Check(!FadeSettings.Load(cachePath, display, 1).CacheIconArtwork, "New profiles must leave cached artwork off.");
        using var settings = new SettingsForm(new FadePreferences(1), display,
            changed => FadeSettings.Save(cachePath, changed, display));
        var toggle = settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<CheckBox>().Single();
        Check(!toggle.Checked, "The experimental setting was enabled by default.");
        toggle.Checked = true;
        Check(FadeSettings.Load(cachePath, display, 1) == options, "Toggling on did not persist.");
        toggle.Checked = false;
        Check(FadeSettings.Load(cachePath, display, 1) == options with { CacheIconArtwork = false },
            "Toggling off did not persist.");
        Check((uint)ArtworkBitmap.ScalePixel(unchecked((int)0xff806040), 128) == 0x80403020,
            "Per-pixel opacity did not scale alpha and color together.");
        var area = new Rectangle(40, 60, 28, 22);
        using var surface = ArtworkSurface.TryCreate(area) ?? throw new InvalidOperationException("No artwork surface.");
        var left = new Rectangle(area.X, area.Y, 2, 1);
        var right = new Rectangle(area.Right - 2, area.Bottom - 1, 2, 1);
        var tile = new ArtworkTile(left.Size, [unchecked((int)0xff806040), 0]);
        var frame = new Dictionary<Rectangle, ArtworkSurface.Frame>
        {
            [left] = new(tile, 128),
            [right] = new(tile, 255)
        };
        Check(surface.Draw(frame), "The initial native layered upload failed.");
        var bits = (nint)typeof(ArtworkSurface)
            .GetField("pixels", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(surface)!;
        uint ReadPixel(int x, int y) => (uint)System.Runtime.InteropServices.Marshal.ReadInt32(bits, (y * area.Width + x) * 4);
        Check(ReadPixel(0, 0) == 0x80403020 && ReadPixel(1, 0) == 0 &&
            ReadPixel(area.Width - 2, area.Height - 1) == 0xff806040, "The initial texture had incorrect opacity.");
        frame.Remove(left);
        Check(surface.Draw(frame) && ReadPixel(0, 0) == 0 &&
            ReadPixel(area.Width - 2, area.Height - 1) == 0xff806040,
            "Updating a dirty region changed unrelated pixels or left stale artwork.");
        report.AppendLine("PASS: cached artwork toggle defaults off, persists in both directions, and scales premultiplied pixels.");
        report.AppendLine("PASS: native layered uploads erase departed artwork and retain unchanged pixels.");
    }

    private static void RunArtworkPixels(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color nativeIcon = Color.FromArgb(230, 10, 130);
        Color cachedIcon = Color.FromArgb(23, 245, 125);
        Color wallpaper = Color.FromArgb(28, 82, 169);
        using var host = new FixtureWindow(scope, nativeIcon);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, wallpaper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Wallpaper fixture failed.");
        var tile = new Rectangle(scope.Left + 44, scope.Top + 30, 28, 32);
        var point = TileCenter(tile);
        var asset = new ArtworkTile(tile.Size, Enumerable.Repeat(cachedIcon.ToArgb(), tile.Width * tile.Height).ToArray());
        var source = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle, Native.WindowProcess(backdrop.Handle), scope);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new(host.Handle, 0, scope, Color.Empty, [tile], Live: source), scope, 1),
            "Could not bind the native fixture.");
        effect.SetArtwork(new Dictionary<Rectangle, ArtworkTile> { [tile] = asset });
        Check(effect.CachedArtworkCount == 1, "Could not create the experimental renderer.");
        var radius = new FadeRadius(69);
        Frame(effect, scope, null, radius);
        AssertColor("cached icon hidden", Pixels(point), wallpaper, report);
        Frame(effect, scope, point, radius);
        AssertColor("cached icon fully revealed", Pixels(point), cachedIcon, report);
        Point partial = new(point.X + 34, point.Y);
        Frame(effect, scope, partial, radius);
        Color expected = Blend(wallpaper, cachedIcon, (byte)(255 - radius.CoverOpacity(tile, partial)));
        AssertColor("cached icon at an intermediate opacity", Pixels(point), expected, report);
        effect.SetSelection(new HashSet<Rectangle> { tile });
        Frame(effect, scope, point, radius);
        AssertColor("selected icon returns to Explorer", Pixels(point), nativeIcon, report);
        effect.SetSelection(new HashSet<Rectangle>());
        Frame(effect, scope, point, radius);
        Check(effect.SuspendForSelection(), "Drag or rename could not clear the artwork.");
        Pump();
        AssertColor("drag or rename uses only Explorer", Pixels(point), nativeIcon, report);
        effect.SetArtwork(null);
        Frame(effect, scope, point, radius);
        AssertColor("turning the experiment off restores the normal fade", Pixels(point), nativeIcon, report);
        Check(Native.GetAncestor(Native.WindowFromPoint(point), 2) == host.Handle,
            "An artwork or wallpaper window intercepted native input.");
        report.AppendLine("PASS: live background, three artwork opacities, native editing, click-through and switching off.");
    }
}
