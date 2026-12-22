using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunTaskbarArtworkCapture(StringBuilder report, string path)
    {
        var snapshot = new NativeTaskbar().Read() ?? throw new InvalidOperationException("No taskbar was available.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool layered = new NativeTaskbar().ReadAlpha(snapshot.Window, out byte alpha);
        report.AppendLine($"Native layered opacity: {(layered ? alpha : 255)}.");
        foreach (uint flags in new uint[] { 0, 1, 2 })
        {
            var frame = TaskbarArtwork.Capture(snapshot.Window.Hwnd, snapshot.Dock.Size, flags);
            report.AppendLine(frame is null ? $"PrintWindow({flags}): no complete frame." :
                $"PrintWindow({flags}): {frame.Pixels.Distinct().Count()} colors, median RGB 0x{(frame.Pixels.Order().ElementAt(frame.Pixels.Length / 2) & 0xffffff):X6}.");
        }
        ArtworkTile? cached = TaskbarArtwork.Capture(snapshot.Window.Hwnd, snapshot.Dock.Size);
        Check(cached is not null, "Explorer did not return usable taskbar pixels.");
        using var image = new Bitmap(cached!.Size.Width, cached.Size.Height,
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), System.Drawing.Imaging.ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < image.Height; y++)
                System.Runtime.InteropServices.Marshal.Copy(cached.Pixels, y * image.Width, bits.Scan0 + y * bits.Stride, image.Width);
        }
        finally { image.UnlockBits(bits); }
        image.Save(path + ".png", System.Drawing.Imaging.ImageFormat.Png);
        report.AppendLine($"Taskbar capture {cached.Size.Width}×{cached.Size.Height}, colors {cached.Pixels.Distinct().Count()}, {timer.ElapsedMilliseconds} ms.");
    }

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
        var toggle = settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<CheckBox>().Single(box => box.Text.StartsWith("Cache"));
        Check(!toggle.Checked, "Cached artwork was enabled by default.");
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
        var stripBounds = new Rectangle(area.X, area.Y, 3, 1);
        using var strip = ArtworkSurface.TryCreate(stripBounds) ?? throw new InvalidOperationException("No strip surface.");
        var stripTile = new ArtworkTile(stripBounds.Size, Enumerable.Repeat(unchecked((int)0xff806040), 3).ToArray());
        nint stripBits = (nint)typeof(ArtworkSurface)
            .GetField("pixels", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(strip)!;
        uint StripPixel(int x) => (uint)System.Runtime.InteropServices.Marshal.ReadInt32(stripBits, x * 4);
        Check(strip.DrawStrip(stripTile, [0, 128, 255]) &&
            StripPixel(0) == 0 && StripPixel(1) == 0x80403020 && StripPixel(2) == 0xff806040,
            "The local taskbar fade did not scale each column independently.");
        Check(strip.DrawStrip(stripTile, [128]) && Enumerable.Range(0, 3).All(x => StripPixel(x) == 0x80403020),
            "The whole taskbar fade did not scale every column equally.");
        Check(strip.DrawStrip(stripTile, [128, 255, 128]) && StripPixel(1) == 0xff806040,
            "The cached taskbar failed to update a changed column.");
        for (int step = 0; step < 60; step++)
        {
            byte leftOpacity = step % 2 == 0 ? (byte)255 : (byte)0;
            byte rightOpacity = (byte)(255 - leftOpacity);
            Check(strip.DrawStrip(stripTile, [leftOpacity, 2, rightOpacity]) &&
                StripPixel(0) == (uint)ArtworkBitmap.ScalePixel(stripTile.Pixels[0], leftOpacity) &&
                StripPixel(1) == 0x02010101 && StripPixel(2) == (uint)ArtworkBitmap.ScalePixel(stripTile.Pixels[2], rightOpacity),
                "A rapid profile jump left pixels at the previous position or changed the faint center.");
        }
        using var nativeBar = new FixtureWindow(new Rectangle(60, 60, 64, 32), Color.SteelBlue);
        nativeBar.Paint += (_, args) =>
        {
            for (int x = 0; x < nativeBar.ClientSize.Width; x++)
            {
                using var color = new Pen(Color.FromArgb(60 + x, 90, 160));
                args.Graphics.DrawLine(color, x, 0, x, 31);
            }
        };
        nativeBar.Show();
        Application.DoEvents();
        ArtworkTile? opaque = null;
        // The first paint can arrive late on a busy machine.
        for (int i = 0; i < 100 && (opaque = TaskbarArtwork.Capture(nativeBar.Handle, nativeBar.Size)) is null; i++)
        {
            Thread.Sleep(10);
            Application.DoEvents();
        }
        Check(opaque is not null, "Could not capture the undimmed taskbar fixture.");
        using var barArtwork = ArtworkSurface.TryCreate(nativeBar.Bounds)
            ?? throw new InvalidOperationException("No taskbar artwork window.");
        Check(barArtwork.DrawStrip(opaque!, [128]) && barArtwork.Window.PlaceAfter(-1),
            "Could not show the cached taskbar over the native fixture.");
        Check(Native.GetAncestor(Native.WindowFromPoint(new Point(nativeBar.Left + 5, nativeBar.Top + 5)), 2) == nativeBar.Handle,
            "The cached taskbar window intercepted native input.");
        barArtwork.Window.Hide();
        var desktop = new TaskbarDisplay(1, nativeBar.Bounds, nativeBar.Bounds, true);
        var snap = new TaskbarSnapshot(new(nativeBar.Handle, Environment.ProcessId, 0, 0, 96),
            nativeBar.Bounds, nativeBar.Bounds, Native.WsExTopmost, 0, [desktop], false);
        using var cachedBar = new TaskbarArtworkCache(snap);
        long finish = Environment.TickCount64 + 1800;
        while (Environment.TickCount64 < finish)
        {
            cachedBar.Warm(Environment.TickCount64, nativeIsOpaque: true);
            if (cachedBar.HasArtwork)
                break;
            Application.DoEvents();
            Thread.Sleep(12);
        }
        Check(cachedBar.HasArtwork, "The startup taskbar cache required a reveal to load.");
        nativeBar.Opacity = 1.0 / 255;
        Check(Native.GetLayeredWindowAttributes(nativeBar.Handle, out _, out byte fixtureOpacity, out _) && fixtureOpacity == 1,
            "Could not keep the fixture hit-testable at minimum opacity.");
        Check(cachedBar.Present([128], Environment.TickCount64) &&
            Native.GetAncestor(Native.WindowFromPoint(new Point(nativeBar.Left + 5, nativeBar.Top + 5)), 2) == nativeBar.Handle,
            "The production taskbar cache did not draw a captured frame while preserving native input.");
        cachedBar.Hide();
        report.AppendLine("PASS: cached artwork toggle defaults off, persists in both directions, and scales premultiplied pixels.");
        report.AppendLine("PASS: native layered uploads erase departed artwork and retain unchanged pixels.");
        report.AppendLine("PASS: cached taskbar artwork renders whole-bar opacity and clears the previous position during rapid profile changes.");
        report.AppendLine("PASS: taskbar artwork prepared before any reveal, with native input through the transparent artwork.");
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
        Check(effect.CachedArtworkCount == 1, "Could not create the cached artwork.");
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
        AssertColor("turning cached artwork off restores the normal fade", Pixels(point), nativeIcon, report);
        Check(Native.GetAncestor(Native.WindowFromPoint(point), 2) == host.Handle,
            "An artwork or wallpaper window intercepted native input.");
        report.AppendLine("PASS: live background, three artwork opacities, native editing, click-through and switching off.");
    }
}
