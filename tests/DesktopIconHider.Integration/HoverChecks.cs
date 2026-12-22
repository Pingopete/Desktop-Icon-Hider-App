using System.Text; using System.Drawing.Imaging; using System.Runtime.InteropServices; using DesktopIconHider;
internal static partial class Integration
{
    // Hover, selection and fade of the cached plate over a live wallpaper fixture.
    private static void RunHoverPlates(StringBuilder report)
    {
        Rectangle scope = new(Screen.PrimaryScreen!.WorkingArea.Location + new Size(200, 200), new Size(160, 94));
        using var host = new FixtureWindow(scope, Color.FromArgb(230, 10, 130)); host.Show(); Pump();
        using var backdrop = new IconCover(scope, Color.SteelBlue);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Wallpaper fixture failed.");
        report.AppendLine($"Scope {scope}.");
        Rectangle a = new(scope.Left + 4, scope.Top + 4, 28, 40), b = new(a.Right, a.Top, 28, 40);
        ArtworkTile Tile(bool complete) => new(a.Size, new int[28 * 40], 26, new Rectangle(8, 26, 12, 14), complete);
        var tiles = new Dictionary<Rectangle, ArtworkTile> { [a] = Tile(true), [b] = Tile(false) };
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new(host.Handle, 0, scope, Color.Empty, [a, b], Live: new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope)), scope, 1), "Could not bind.");
        effect.SetArtwork(tiles); var radius = new FadeRadius(4000, 1);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var surface = typeof(FadeEffect).GetField("artworkSurface", flags)!.GetValue(effect)!;
        nint bits = (nint)typeof(ArtworkSurface).GetField("pixels", flags)!.GetValue(surface)!;
        uint At(Rectangle item, int x, int y) => (uint)Marshal.ReadInt32(bits, ((item.Y - scope.Y + y) * (scope.Width - 1) + item.X - scope.X + x) * 4);
        int plans = 0; effect.Timing = (phase, _) => { if (phase == "opacity geometry") plans++; };
        bool Masked(Rectangle tile) => ReadOwnCovers(scope).Any(c => c.Handle != backdrop.Handle && c.Alpha == 255 && ContainsRegion(c, TileCenter(tile)));
        void Go(Point? p, int frames = 3, int idle = 0, int smooth = 0) { for (int i = 0; i < frames; i++) { Check(effect.Apply(scope, p, out _, radius, 0, () => p, idle, smooth), "Frame failed " + effect.Failure); Application.DoEvents(); Thread.Sleep(8); } }
        Point In(Rectangle r, int x, int y) => new(r.X + x, r.Y + y);
        Go(null, 20);
        Go(In(a, 2, 2)); Check(effect.HotItem == a && At(a, 0, 0) == 0x311D272E && At(a, 1, 1) == 0x65565D63 && At(b, 0, 0) == 0 && Masked(a) && Masked(b), $"Hover plate {effect.HotItem} {At(a, 0, 0):X8} {At(a,1,1):X8}.");
        report.AppendLine("PASS: hovering paints the theme's hot plate and leaves the native icon covered.");
        Go(In(b, 2, 2), 1); Check(At(a, 0, 0) == 0 && At(a,1,1)==0 && At(b, 0, 0) == 0x311D272E, "Plate did not move in one frame."); report.AppendLine("PASS: the plate moves between touching icons in one frame.");
        Go(In(a, 2, 30)); Check(effect.HotItem is null && At(a, 0, 0) == 0, "Blank area beside the title was hot."); Go(In(a, 10, 30)); Check(effect.HotItem == a, "Title was not hot."); report.AppendLine("PASS: the title is hot and the blank area beside it is not.");
        int before = plans; Go(In(a, 10, 30), 20); Check(plans == before, "A stationary hover repainted."); report.AppendLine("PASS: a stationary hover reuses the frame.");
        effect.SetSelection(new HashSet<Rectangle> { a }); Go(In(a, 2, 2)); Check(At(a, 0, 0) == 0x62274359 && Masked(a), $"Hot selected {At(a, 0, 0):X8}.");
        Go(In(b, 2, 2)); Check(At(a, 0, 0) == 0x623B4D5C && Masked(a), "Selected."); report.AppendLine("PASS: a complete tile stays cached while selected and hot-selected.");
        effect.SetSelection(new HashSet<Rectangle> { b }); Go(In(b, 2, 2)); Check(At(b, 0, 0) == 0 && !Masked(b), "Shortened title should be native."); report.AppendLine("PASS: a shortened title is left to Explorer while selected.");
        effect.SetSelection(new HashSet<Rectangle>()); effect.PointerHeld = true; Go(In(a, 2, 2)); Check(effect.HotItem is null, "Held pointer started a hover."); effect.PointerHeld = false; Go(In(a, 2, 2)); effect.PointerHeld = true; Go(In(a, 3, 3)); Check(effect.HotItem == a, "Press dropped the hover."); effect.PointerHeld = false; report.AppendLine("PASS: a held button keeps but never starts a highlight.");
        Go(In(a, 2, 2), 40, 600, 200); Go(In(a, 3, 3), 1, 600, 200); var shades = new List<uint>(); long end = Environment.TickCount64 + 2900; while (Environment.TickCount64 < end) { Go(In(a, 3, 3), 1, 600, 200); shades.Add(At(a, 0, 0) >> 24); }
        Check(shades[0] == 0x31 && shades[^1] == 0 && shades.Zip(shades.Skip(1)).All(p => p.Second <= p.First) && shades.Distinct().Count() > 8, "Idle fade of the plate: " + string.Join(' ', shades.Distinct())); report.AppendLine($"PASS: idle fade dims the plate with its icon through {shades.Distinct().Count()} shades to zero.");
        Go(In(a, 4, 4)); Check(effect.SuspendForSelection() && At(a, 0, 0) == 0 && effect.HotItem is null, "Suspend left a plate."); report.AppendLine("PASS: drag or rename clears the plate.");
        var fallback = Enum.GetValues<PlateState>().Where(s => s != PlateState.None).All(s => new[] { 96u, 120u, 144u, 192u }.All(d => IconPlate.For(new(75, 88), s, d)!.Pixels.SequenceEqual(IconPlate.Plain(new(75, 88), s).Pixels)));
        report.AppendLine($"Fallback constants equal the theme for every state at 96/120/144/192 DPI: {fallback}.");
        var big = new Size(75, 88); using var perf = ArtworkSurface.TryCreate(new Rectangle(scope.X, scope.Y, 3825, 2100))!; var t2 = new ArtworkTile(big, Enumerable.Repeat(unchecked((int)0x80402010), 75 * 88).ToArray()); var times = new List<double>(); var hotPlate = IconPlate.For(big, PlateState.Hot, 96);
        for (int i = 0; i < 200; i++) { var f = new Dictionary<Rectangle, ArtworkSurface.Frame>(); for (int k = 0; k < 2; k++) f[new Rectangle(scope.X + 75 * k, scope.Y, 75, 88)] = new(t2, 255, k == i % 2 ? hotPlate : null); long s = System.Diagnostics.Stopwatch.GetTimestamp(); perf.Draw(f); times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(s).TotalMilliseconds); }
        times.Sort(); report.AppendLine($"Hover move on a 3825x2100 surface: median {times[100]:F3} ms, p99 {times[197]:F3} ms.");
    }
    // Reads the live Shell and paints offscreen only.
    private static void RunTileCompare(StringBuilder report, string path)
    {
        var items = DesktopItems.ReadPrimary(new Rectangle(0, 0, 3840, 2160), true); var timer = System.Diagnostics.Stopwatch.StartNew(); var art = DesktopArtwork.ReadAsync(items, 96, null).Result;
        report.AppendLine($"{timer.ElapsedMilliseconds} ms {art.Summary} {art.Failure} tiles {art.Tiles.Count} complete {art.Tiles.Values.Count(t => t.Exact)}"); var plate = IconPlate.For(new(75, 88), PlateState.Hot, 96)!;
        report.AppendLine($"unfolded tiles {art.Tiles.Values.Count(t=>t.Unfolded is not null)}; heights "+string.Join(' ',art.Tiles.Values.Where(t=>t.Unfolded is not null).GroupBy(t=>t.Size.Height+">"+t.Unfolded!.Size.Height).Select(g=>g.Key+"x"+g.Count()))+$"; by name {art.TilesFor(items).Count}; focused {items.Focused} whole {items.FocusedWhole}"); timer.Restart(); var again=DesktopArtwork.ReadAsync(items,96,art).Result; report.AppendLine($"again {timer.ElapsedMilliseconds} ms"); string[] prefixes = ["Ultrapolis", "THE FINALS", "Under The", "Overcooked", "WARDOGS", "Lethal", "BeamNG", "The Drone", "Halo The Master", "HELLDIVE"]; var c = new Dictionary<string, int>();
        for (int i = 0; i < items.Items.Length; i++) { int p = Array.FindIndex(prefixes, x => items.Names![i]!.StartsWith(x, StringComparison.OrdinalIgnoreCase)); if (p < 0 || !art.Tiles.TryGetValue(items.Items[i], out var t)) continue; int[] px = (int[])t.Pixels.Clone(); if (p == 0) for (int k = 0; k < px.Length; k++) px[k] = ArtworkBitmap.Over(px[k], plate.Pixels[k]); using var bmp = new Bitmap(t.Size.Width, t.Size.Height, PixelFormat.Format32bppPArgb); var d = bmp.LockBits(new(Point.Empty, bmp.Size), ImageLockMode.WriteOnly, bmp.PixelFormat); Marshal.Copy(px, 0, d.Scan0, px.Length); bmp.UnlockBits(d); bmp.Save(Path.Combine(Path.GetDirectoryName(path)!, $"new{p}.png")); report.AppendLine($"{p} {t.Size} hot {t.IconBottom} label {t.Label}"); }
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(nint window, nint dc, uint flags);

    // Compares every cached picture with what Explorer paints for that icon. Read-only.
    private static void RunNativeCompare(StringBuilder report, string path)
    {
        var items = DesktopItems.ReadPrimary(Screen.PrimaryScreen!.Bounds, true);
        Check(items.Unavailable is null && Native.TryGetWindowBounds(items.List, out Rectangle area), "No desktop list.");
        Native.TryGetWindowBounds(items.List, out area);
        int[]? Print(int color) => ArtworkBitmap.Paint(area.Size, color, dc => PrintWindow(items.List, dc, 0));
        int[] dark = Print(0) ?? throw new InvalidOperationException("Explorer did not paint.");
        report.AppendLine($"list {area}, painted pixels {dark.Count(p => (p & 0xffffff) != 0)}");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var art = DesktopArtwork.ReadAsync(items, Native.DesktopDpi(items.List), null).Result;
        long first = timer.ElapsedMilliseconds;
        timer.Restart();
        _ = DesktopArtwork.ReadAsync(items, Native.DesktopDpi(items.List), art).Result;
        report.AppendLine($"first read {first} ms, repeated {timer.ElapsedMilliseconds} ms, {art.Tiles.Count} tiles");
        var errors = new List<double>();
        for (int i = 0; i < items.Items.Length; i++)
        {
            Rectangle item = items.Items[i];
            if (!art.Tiles.TryGetValue(item, out ArtworkTile? tile))
                continue;
            long sum = 0;
            int count = 0;
            for (int y = 0; y < tile.Size.Height; y++)
            {
                for (int x = 0; x < tile.Size.Width; x++)
                {
                    int at = (item.Y - area.Y + y) * area.Width + item.X - area.X + x;
                    if (at < 0 || at >= dark.Length)
                        continue;
                    int a = tile.Pixels[y * tile.Size.Width + x], b = dark[at];
                    for (int shift = 0; shift < 24; shift += 8)
                        sum += Math.Abs((a >> shift & 255) - (b >> shift & 255));
                    count += 3;
                }
            }
            double error = count == 0 ? 0 : (double)sum / count;
            errors.Add(error);
            if (error > 3)
                report.AppendLine($"#{i} {Path.GetExtension(items.Names![i])} error {error:F1} exact {tile.Exact} selected {items.Selected?.Contains(item)}");
        }
        errors.Sort();
        report.AppendLine($"error out of 255: median {errors[errors.Count / 2]:F2}, worst {errors[^1]:F2}");
    }
}
