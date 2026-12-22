using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    [DllImport("user32.dll")]
    private static extern void NotifyWinEvent(uint id, nint hwnd, int obj, int child);

    private static void CheckDesktopInteraction(StringBuilder report)
    {
        using var host = new Form { ClientSize = new Size(540, 230) };
        using var icons = new ListView { Dock = DockStyle.Fill, View = View.LargeIcon,
            LabelEdit = true, MultiSelect = true, AutoArrange = false };
        icons.Items.Add("Alpha");
        icons.Items.Add("Beta");
        icons.Items.Add("Gamma");
        host.Controls.Add(icons);
        host.Show();
        if (!Native.IsWindowVisible(host.Handle))
        {
            host.Hide();
            host.Show();
        }
        icons.Focus();
        Application.DoEvents();
        using var cache = new DesktopLayoutCache();
        cache.Bind(icons.Handle);
        Check(cache.Watching, "Could not observe the test ListView.");
        var area = icons.RectangleToScreen(icons.ClientRectangle);
        var items = new DesktopItems(host.Handle, icons.Handle, area, icons.BackColor, DesktopItems.ReadBounds(icons.Handle));
        Check(items.Items.Length == 3, "Unexpected sample icon layout.");
        CheckIconSmoothing(items, area);
        CheckSelectionIdle(report, items, area);
        using var effect = new FadeEffect { PreferCopies = true };
        Check(effect.Update(items, area, 1) && effect.Count == 3, "Sample layout unavailable.");
        var radius = FadeSettings.Radius(1, area.Size);
        cache.Observe(items, true, 0);
        icons.Items[0].Selected = true;
        icons.Items[1].Selected = false;
        icons.Items[2].Selected = true;
        Application.DoEvents();
        cache.Invalidate(Environment.TickCount64);
        Check(PumpUntil(() =>
        {
            cache.Observe(items, true, Environment.TickCount64);
            return cache.Selection.SetEquals([items.Items[0], items.Items[2]]);
        }), "Multi-selection did not follow the ListView.");
        effect.SetSelection(cache.Selection);
        Check(effect.Apply(area, null, out _, radius), $"Unable to apply selection. {effect.Failure} Host {Native.IsWindowVisible(host.Handle)}, covers {ReadOwnCovers(area).Count}.");
        var visible = ReadOwnCovers(area).Where(tile => tile.Alpha > 0).ToArray();
        Check(visible.Length == 1 && visible[0].Bounds.Contains(items.Items[1]),
            "The selected icons were covered after the pointer left.");
        Check(effect.SuspendForSelection() && ReadOwnCovers(area).All(tile => tile.Alpha == 0),
            "The drag marquee was obstructed.");
        icons.Items[0].BeginEdit();
        Application.DoEvents();
        cache.Observe(items, true, 550);
        Check(cache.Editing, "The native rename field was missed.");
        icons.LabelEdit = false;
        host.ActiveControl = null;
        Application.DoEvents();
        cache.Observe(items, false, 650);
        Check(!cache.Editing && cache.Selection.Count == 0 && cache.RefreshDue(730), "Rename or focus loss kept stale state.");
        effect.SetSelection(cache.Selection);
        Check(effect.Apply(area, null, out _, radius) && ReadOwnCovers(area).Count(tile => tile.Alpha == 255) == 3,
            "Fade did not resume after editing.");
        host.TopMost = true;
        using var popup = new FixtureWindow(new Rectangle(area.Location, new Size(48, 48)), Color.Gray);
        popup.Show();
        Application.DoEvents();
        Check(effect.Apply(area, null, out _, radius) &&
            ReadOwnCovers(area).Count(tile => tile.Alpha == 255 && IsAbove(tile.Handle, host.Handle) &&
                IsAbove(popup.Handle, tile.Handle)) == 3,
            "Raising the desktop to the topmost group put the icon covers behind it.");
        var masks = ReadOwnCovers(area);
        Native.ShowWindow(masks[0].Handle, 0); // SW_HIDE
        Native.ShowWindow(masks[1].Handle, 7); // SW_SHOWMINNOACTIVE
        Check(effect.Apply(area, null, out _, radius) &&
            masks.All(tile => Native.IsWindowVisible(tile.Handle) && !Native.IsIconic(tile.Handle) &&
                IsAbove(tile.Handle, host.Handle) && IsAbove(popup.Handle, tile.Handle)),
            "The icon covers were not restored from hidden or minimized.");
        popup.Hide();
        host.TopMost = false;
        Application.DoEvents();
        Check(effect.Apply(area, null, out _, radius) &&
            ReadOwnCovers(area).Count(tile => tile.Alpha == 255 && IsAbove(tile.Handle, host.Handle) &&
                (Native.GetWindowLong(tile.Handle, -20) & Native.WsExTopmost) == 0) == 3,
            "Unraising the desktop left icon covers in the topmost group.");
        report.AppendLine("PASS: icon covers follow a raised desktop and return to the normal window group.");
        using (var predecessor = new Form { ShowInTaskbar = false })
        {
            const uint keepPosition = Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate;
            Check(Native.SetWindowPos(predecessor.Handle, 0, 0, 0, 0, 0, keepPosition) &&
                !Native.IsWindowVisible(predecessor.Handle) && IsAbove(predecessor.Handle, host.Handle),
                "Could not put an invisible predecessor above the desktop.");
            foreach (Tile tile in ReadOwnCovers(area))
                Check(Native.SetWindowPos(tile.Handle, host.Handle, 0, 0, 0, 0, keepPosition),
                    "Could not put a sample cover behind the desktop.");
            Check(effect.Apply(area, null, out _, radius) &&
                ReadOwnCovers(area).Count(tile => IsAbove(predecessor.Handle, tile.Handle) && IsAbove(tile.Handle, host.Handle)) == 3,
                "Icon covers did not use the actual predecessor above Explorer.");
        }
        report.AppendLine("PASS: icon covers can use a hidden predecessor to return above the desktop.");
        cache.Reading();
        Check(!cache.RefreshDue(Environment.TickCount64 + 20000), "A clean layout requested an immediate read.");
        NotifyWinEvent(0x800B, icons.Handle, -4, 2);
        for (int i = 0; i < 30 && !cache.RefreshDue(Environment.TickCount64 + 100); i++)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Check(cache.RefreshDue(Environment.TickCount64 + 100), "A move notification did not refresh the layout.");
        report.AppendLine("PASS: native multi-select, uncovered selection, drag reveal, rename, focus loss and layout change notification.");

        using (var pattern = new Bitmap(24, 24))
        {
            using (var painter = Graphics.FromImage(pattern))
                painter.Clear(Color.SteelBlue);
            StaticWallpaper photo = StaticWallpaper.Render(pattern, area, area, WallpaperPosition.Fill, Color.Black);
            Rectangle icon = items.Items[0];
            Point anchor = new(icon.X + icon.Width / 2, icon.Y + Math.Min(icon.Height / 2, 20));
            Check(effect.Update(items with { Picture = photo }, area, 1) && effect.Apply(area, null, out _, radius) &&
                ReadOwnCovers(area).Count(tile => tile.Alpha == 255) == 3,
                "Switching from solid color to a picture did not hide the desktop icons.");
            Check(effect.Apply(area, anchor, out bool reached, radius) && reached &&
                ReadOwnCovers(area).Single(tile => tile.Bounds.Contains(icon)).Alpha == 0,
                "The picture cover did not fade away at the native icon.");
            Check(effect.Update(items, area, 1) && effect.Apply(area, null, out _, radius) &&
                ReadOwnCovers(area).Count(tile => tile.Alpha == 255) == 3,
                "Switching back to a solid color did not restore the fade.");
        }
        report.AppendLine("PASS: runtime switches between a Windows picture and solid color, preserving native hover.");

        effect.Dispose();
        using var backdrop = new IconCover(area, Color.SteelBlue);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Could not prepare the sample wallpaper.");
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle, Native.WindowProcess(backdrop.Handle), area);
        var live = items with { Background = Color.Empty, Live = layer };
        Check(effect.Update(live, area, 1), "Could not bind sample live wallpaper.");
        int plans = 0;
        effect.Timing = (phase, _) => { if (phase == "opacity geometry") plans++; };
        void Draw()
        {
            Check(effect.Apply(area, null, out _, radius), $"Live cache update failed at {effect.Failure}.");
            Application.DoEvents();
        }
        for (int step = 0; step < 20; step++)
        {
            Draw();
            Thread.Sleep(10);
        }
        bool Masked(Rectangle tile) => ReadOwnCovers(area).Any(c => c.Handle != backdrop.Handle &&
            c.Alpha == 255 && ContainsRegion(c, TileCenter(tile)));
        int stable = plans;
        for (int step = 0; step < 20; step++)
            Draw();
        Check(stable > 0 && plans == stable && items.Items.All(Masked), "Unchanged frames did not reuse the live layout.");
        host.TopMost = true;
        Draw();
        Check(items.Items.All(Masked) && ReadOwnCovers(area).Any(c => c.Handle != backdrop.Handle &&
            c.Alpha == 255 && IsAbove(c.Handle, host.Handle)),
            "The live wallpaper covers were lost when the desktop was raised.");
        host.TopMost = false;
        Draw();
        Check(items.Items.All(Masked) && ReadOwnCovers(area).Where(c => c.Handle != backdrop.Handle)
            .All(c => (Native.GetWindowLong(c.Handle, -20) & Native.WsExTopmost) == 0),
            "The live wallpaper covers stayed topmost after the desktop returned.");
        report.AppendLine("PASS: live wallpaper masks stay visible through both desktop z-order changes.");
        effect.SetSelection(new HashSet<Rectangle> { items.Items[0], items.Items[2] });
        Draw();
        Check(!Masked(items.Items[0]) && Masked(items.Items[1]) && !Masked(items.Items[2]),
            "The live wallpaper hid a selected item or exposed an unselected item.");
        var moved = items.Items[1];
        moved.Offset(0, 90);
        var shifted = live with { Items = [items.Items[0], moved, items.Items[2]] };
        Check(effect.Update(shifted, area, 1.5), "Scale change rejected.");
        for (int step = 0; step < 18; step++)
        {
            Draw();
            Thread.Sleep(10);
        }
        Check(Masked(moved) && !Masked(items.Items[1]), "A moved icon kept a stale mask after rescaling.");
        report.AppendLine("PASS: live wallpaper region reuse for 20 stationary frames, selection, icon movement and rescaling.");

        effect.SetSelection(new HashSet<Rectangle>());
        Draw();
        Check(shifted.Items.All(Masked), "Could not establish an opaque starting frame.");
        int attempts = 0;
        bool allowFilter = false;
        effect.ApplyFilter = (cover, windows) =>
        {
            attempts++;
            return allowFilter && cover.SetMagnifierFilter(windows);
        };
        // Fail several attempts while moving the sample pointer. The last
        // good regions must stay in place until the filter accepts an update.
        Thread.Sleep(130); // The usual periodic filter refresh is now due.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var point = TileCenter(shifted.Items[0]);
        while (elapsed.ElapsedMilliseconds < 320)
        {
            Point pos = new(point.X + (int)(elapsed.ElapsedMilliseconds % 3), point.Y);
            Check(effect.Apply(area, pos, out _, radius), "A filter rejection disabled icon fading.");
            Check(shifted.Items.All(Masked), "A filter retry dropped an existing icon mask.");
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Check(attempts > 1 && effect.RetryingWallpaperFilter, "The rejection test did not exercise multiple retries.");
        allowFilter = true;
        effect.SetSelection(new HashSet<Rectangle> { shifted.Items[0] });
        for (int i = 0; i < 12 && effect.RetryingWallpaperFilter; i++)
        {
            Draw();
            Thread.Sleep(10);
        }
        Check(!effect.RetryingWallpaperFilter && !Masked(shifted.Items[0]) && Masked(moved),
            "The cached masks did not update after the wallpaper filter recovered.");
        report.AppendLine("PASS: repeated wallpaper filter rejection kept the painted icon masks until recovery.");

        Rectangle dock = new(area.Left, area.Bottom - 18, area.Width, 18);
        var display = new TaskbarDisplay(1, area, area, true);
        var taskbar = new TaskbarWindow(backdrop.Handle, Environment.ProcessId, 0, 0, 96);
        var snapshot = new TaskbarSnapshot(taskbar, dock, dock, 0, 1, [display], false);
        var windowPoint = new Point(dock.Left + dock.Width / 2, dock.Top - 2);
        Check(Native.GetAncestor(Native.WindowFromPoint(windowPoint), 2) == host.Handle &&
            NativeTaskbar.PointerOverApp(snapshot, windowPoint, host.Handle),
            "The taskbar pointer check missed an actual window.");
        var edge = new Point(windowPoint.X, dock.Bottom - 1);
        Check(!NativeTaskbar.PointerOverApp(snapshot, edge, host.Handle),
            "An app covering the edge prevented taskbar access.");
        Check(!NativeTaskbar.PointerOverApp(snapshot with { Window = taskbar with { Handle = host.Handle } },
            new Point(windowPoint.X, dock.Top + 2), host.Handle), "The taskbar blocked its own input.");
        report.AppendLine("PASS: Windows hit testing gates taskbar hover on an app and allows the edge and taskbar.");

        effect.SetSelection(new HashSet<Rectangle>());
        Rectangle cached = shifted.Items[0];
        var asset = new ArtworkTile(cached.Size,
            Enumerable.Repeat(Color.Orange.ToArgb(), cached.Width * cached.Height).ToArray());
        effect.SetArtwork(new Dictionary<Rectangle, ArtworkTile> { [cached] = asset });
        Check(effect.CachedArtworkCount == 1, "Could not bind the cached illustration to the live effect.");
        var binding = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var surface = (ArtworkSurface)typeof(FadeEffect).GetField("artworkSurface", binding)!.GetValue(effect)!;
        var pixels = (nint)typeof(ArtworkSurface).GetField("pixels", binding)!.GetValue(surface)!;
        int Pixel() => Marshal.ReadInt32(pixels);
        void Hover(Point? pos)
        {
            for (int frame = 0; frame < 9; frame++)
            {
                Check(effect.Apply(area, pos, out bool hit, radius) && hit == pos.HasValue,
                    $"Cached native hover failed at {effect.Failure}.");
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        Hover(null);
        Check(Pixel() == 0 && Masked(cached), "A distant cached icon was visible.");
        var center = new Point(cached.Left + cached.Width / 2, cached.Top + Math.Min(cached.Height / 2, 20));
        Hover(center);
        Check(Pixel() == Color.Orange.ToArgb() && Masked(cached),
            "The cached icon did not reach full opacity over the wallpaper.");
        effect.SetSelection(new HashSet<Rectangle> { cached });
        Hover(center);
        Check(Pixel() == 0 && !Masked(cached), "Explorer's selection remained covered.");
        effect.SetSelection(new HashSet<Rectangle>());
        Hover(center);
        Check(effect.SuspendForSelection() && Pixel() == 0 && !Masked(cached),
            "A native drag or rename left cached pixels visible.");
        effect.SetArtwork(null);
        Hover(center);
        Check(effect.CachedArtworkCount == 0 && !Masked(cached), "Disabling cached artwork did not restore normal fading.");
        report.AppendLine("PASS: cached icons render above live wallpaper masks and restore native selection, drag, rename and normal fading.");
    }

    private static void CheckSelectionIdle(StringBuilder report, DesktopItems items, Rectangle area)
    {
        using var backdrop = new IconCover(area, Color.SteelBlue);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(items.Desktop), "Could not prepare the idle selection wallpaper.");
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle, Native.WindowProcess(backdrop.Handle), area);
        Rectangle first = items.Items[0], second = items.Items[1];
        var radius = new FadeRadius(35);
        const int duration = 600;
        foreach (var (live, cached, smoothing) in new[] { (false, false, 0), (false, false, 200), (true, false, 0), (true, true, 200) })
        {
            string mode = $"live wallpaper {live}, cached artwork {cached}, smoothing {smoothing} ms";
            using var effect = new FadeEffect(() => items.Desktop);
            Check(effect.Update(live ? items with { Background = Color.Empty, Live = layer } : items, area, 1),
                "Could not arrange the selected icons.");
            if (cached)
                effect.SetArtwork(items.Items.ToDictionary(item => item, item => new ArtworkTile(item.Size,
                    Enumerable.Repeat(Color.Orange.ToArgb(), item.Width * item.Height).ToArray())));
            // The pointer rests on another display, away from every icon.
            Point pointer = new(area.Left - 60, area.Top - 60);
            void Frame(int idle = duration)
            {
                Point sampled = pointer;
                Check(effect.Apply(area, sampled, out bool over, radius, 500, live ? () => sampled : null, idle, smoothing) && !over,
                    $"The idle selection frame failed at {effect.Failure} with {mode}.");
                Application.DoEvents();
                Thread.Sleep(8);
            }
            byte Cover(Rectangle item) => ComposedOpacity(ReadOwnCovers(area).Where(tile => tile.Handle != backdrop.Handle), TileCenter(item));
            void Rest(int milliseconds, int idle = duration)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (elapsed.ElapsedMilliseconds < milliseconds)
                    Frame(idle);
            }

            Rest(400);
            effect.SetSelection(new HashSet<Rectangle> { first });
            Rest(120);
            Check(Cover(first) == 0 && Cover(second) == 255, $"A new selection was not shown at once with {mode}.");
            Rest(IdleFade.DelayMilliseconds - 1100);
            Check(Cover(first) == 0, $"The selection dimmed before the idle delay with {mode}.");
            var shades = new List<byte>();
            Check(PumpUntil(() =>
            {
                Frame();
                shades.Add(Cover(first));
                return shades[^1] == 255;
            }), $"A resting pointer left the selected icon lit with {mode}.");
            Check(shades.Distinct().Count() >= 6 && shades.Zip(shades.Skip(1)).All(pair => pair.Second >= pair.First),
                $"The selected icon flickered or skipped its fade with {mode}: {string.Join(' ', shades.Distinct())}.");

            pointer.X++;
            Frame();
            Check(Cover(first) == 0 && Cover(second) == 255, $"Pointer movement did not wake the selection with {mode}.");
            Rest(IdleFade.DelayMilliseconds + duration + 500);
            Check(Cover(first) == 255, $"The selection did not fade a second time with {mode}.");
            effect.SetSelection(new HashSet<Rectangle> { second });
            Rest(400);
            Check(Cover(second) == 0 && Cover(first) == 255, $"A keyboard selection stayed hidden with {mode}.");
            Rest(IdleFade.DelayMilliseconds + duration + 300, idle: 0);
            Check(Cover(second) == 0, $"The selection dimmed with idle fade off and {mode}.");
            report.AppendLine($"PASS: idle selection fades through {shades.Distinct().Count()} shades and wakes with {mode}.");
        }
    }

    private static void CheckIconSmoothing(DesktopItems items, Rectangle area)
    {
        using var effect = new FadeEffect(() => items.Desktop);
        Check(effect.Update(items, area, 1), "Could not arrange the smoothed desktop icons.");
        Rectangle first = items.Items[0];
        Point center = new(first.Left + first.Width / 2, first.Top + Math.Min(first.Height / 2, 20));
        var radius = new FadeRadius(35);
        void Sample(Point? pointer, int duration = 500) =>
            Check(effect.Apply(area, pointer, out _, radius, smoothingMilliseconds: duration), "The icon smoothing frame failed.");
        byte Cover(Rectangle item) => ReadOwnCovers(area).Single(tile => tile.Bounds.Contains(item)).Alpha;

        Sample(null);
        Sample(center);
        Check(PumpUntil(() =>
        {
            Sample(center);
            return Cover(first) is > 10 and < 245;
        }), "An icon skipped the intermediate fade-in opacity.");
        Check(Cover(items.Items[1]) == 255, "Smoothing affected an unvisited icon.");
        Check(PumpUntil(() =>
        {
            Sample(center);
            return Cover(first) == 0;
        }), "An icon did not finish its fade-in with a stationary pointer.");
        Check(PumpUntil(() =>
        {
            Sample(null);
            return Cover(first) is > 10 and < 245;
        }), "An icon skipped the intermediate fade-out opacity.");
        Sample(null, duration: 0);
        Check(Cover(first) == 255, "Turning off smoothing left an icon partially revealed.");
    }
}
