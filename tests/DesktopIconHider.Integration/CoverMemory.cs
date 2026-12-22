#if NATIVE_TASKBAR_FADE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(nint counter, uint format, ref int bytes, out int count, nint items);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(nint query);

    // Video memory in MB by process, as Task Manager shows it.
    private static Dictionary<int, double> VideoMemory()
    {
        var result = new Dictionary<int, double>();
        PdhOpenQueryW(null, 0, out nint query);
        try
        {
            if (PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out nint counter) != 0 || PdhCollectQueryData(query) != 0)
                return result;
            int bytes = 0;
            PdhGetFormattedCounterArrayW(counter, 0x400, ref bytes, out _, 0);
            nint items = Marshal.AllocHGlobal(bytes);
            if (PdhGetFormattedCounterArrayW(counter, 0x400, ref bytes, out int count, items) == 0)
                for (int i = 0; i < count; i++)
                {
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(items, i * 24))!;
                    int process = int.Parse(name.Split('_')[1]);
                    result[process] = result.GetValueOrDefault(process) + Marshal.ReadInt64(items, i * 24 + 16) / 1048576.0;
                }
            Marshal.FreeHGlobal(items);
        }
        finally { PdhCloseQuery(query); }
        return result;
    }

    // Behind a full-screen app the masks must cost nothing, and still be there afterwards.
    private static void RunCoverMemory(StringBuilder report)
    {
        Check(Native.GetShellWindow() == 0, "This needs a private desktop.");
        Rectangle area = Screen.PrimaryScreen!.Bounds with { Width = 1280, Height = 720 };
        using var shell = new ShellSim(area);
        Rectangle[] icons = DesktopItems.ReadBounds(shell.List);
        var layer = new WallpaperEngineLayer(shell.Wallpaper, shell.Wallpaper, Native.WindowProcess(shell.Wallpaper), area);
        bool passed = true;
        void Expect(bool condition, string text)
        {
            report.AppendLine($"{(condition ? "PASS" : "FAIL")}: {text}");
            passed &= condition;
        }
        using (var window = new IconCover(area, Color.Empty, forView: true))
        using (var view = new WallpaperView(window.Handle, area))
        {
            HashSet<Rectangle> Half(int from) => [.. Enumerable.Range(0, 108).Where(i => i % 2 == from).Select(i => new Rectangle(area.X + i % 12 * 100, area.Y + i / 12 * 78, 90, 70))];
            var time = Stopwatch.StartNew();
            Check(view.Follow(shell.Wallpaper, area.Location) && view.Show(Half(0)), "No view of the sample wallpaper.");
            double first = time.Elapsed.TotalMilliseconds;
            time.Restart();
            for (int i = 1; i <= 40; i++)
                Check(view.Show(Half(i % 2)), "The parts did not move.");
            Expect(true, $"54 new parts took {first:F1} ms, moving 54 parts {time.Elapsed.TotalMilliseconds / 40:F1} ms.");
        }
        double Own() => VideoMemory().GetValueOrDefault(Environment.ProcessId);
        foreach (bool copies in new[] { false, true })
        {
            string kind = copies ? "copies" : "views";
            var tiles = icons.ToDictionary(icon => icon, icon => new ArtworkTile(icon.Size, [.. Enumerable.Repeat(unchecked((int)0xff808080), icon.Width * icon.Height)]));
            using var effect = new FadeEffect(() => shell.Desktop) { PreferCopies = copies };
            Check(effect.Update(new DesktopItems(shell.Desktop, shell.List, area, Color.Empty, icons, Live: layer), area, 1), "The sample covers were not created.");
            effect.SetArtwork(tiles);
            void Frames(int count, Point? pointer = null)
            {
                for (int i = 0; i < count; i++)
                {
                    Check(effect.Apply(area, pointer, out _, new FadeRadius(200)), $"A frame failed. {effect.Failure}");
                    Application.DoEvents();
                    Thread.Sleep(8);
                }
            }
            Frames(60, TileCenter(icons[0]));
            Thread.Sleep(600);
            double shown = Own();
            int windows = OwnCovers(shell.Desktop).Length;
            Expect(copies ? shown > 5 : shown < 1, $"{kind}: {windows} windows at 1280x720 use {shown:F1} MB of video memory in the app.");

            Check(effect.MaskAll(), "The masks failed.");
            effect.Rest();
            Thread.Sleep(600);
            int left = OwnCovers(shell.Desktop).Length;
            Expect(left == 1 && CountMasked(shell.Desktop, icons) == icons.Length, $"{kind}: at rest {left} window masks {CountMasked(shell.Desktop, icons)}/{icons.Length} icons and uses {Own():F1} MB.");
            // Win+D brings the desktop in front of the masks.
            shell.Raise(shell.Desktop);
            int bare = CountMasked(shell.Desktop, icons);
            var time = Stopwatch.StartNew();
            effect.PlaceMasks();
            Expect(bare == 0 && CountMasked(shell.Desktop, icons) == icons.Length, $"{kind}: masks were in front of a raised desktop after {time.Elapsed.TotalMilliseconds:F1} ms.");
            time.Restart();
            Check(effect.Update(new DesktopItems(shell.Desktop, shell.List, area, Color.Empty, icons, Live: layer), area, 1), "The covers did not return.");
            effect.SetArtwork(tiles);
            Check(effect.Apply(area, TileCenter(icons[0]), out _, new FadeRadius(200)), "The first frame failed.");
            double back = time.Elapsed.TotalMilliseconds;
            Expect(effect.CachedArtworkCount == icons.Length && CountMasked(shell.Desktop, icons) == icons.Length, $"{kind}: all pictures and masks were back in {back:F0} ms.");
            if (copies)
            {
                effect.PreferCopies = false;
                Check(effect.MaskAll(), "The masks failed.");
                effect.Rest();
                Thread.Sleep(600);
                Expect(effect.ShownWallpaper.Window == shell.Wallpaper && CountMasked(shell.Desktop, icons) == icons.Length && Own() < 2,
                    $"a copy was replaced by a view at rest, {CountMasked(shell.Desktop, icons)}/{icons.Length} masked, {Own():F1} MB left.");
                Frames(20);
                Expect(CountMasked(shell.Desktop, icons) == icons.Length, "and the icons stayed masked afterwards.");
                continue;
            }

            // Without cached pictures, all shades are there from the first frame.
            effect.SetArtwork(null);
            effect.Rest();
            effect.Apply(area, TileCenter(icons[0]), out _, new FadeRadius(200));
            Expect(OwnCovers(shell.Desktop).Length == FadeBands.Opaque, $"{OwnCovers(shell.Desktop).Length} of {FadeBands.Opaque} shades were ready in the first frame after a rest.");
            effect.SetArtwork(tiles);

            // Wallpaper Engine hides or replaces its window while something covers the desktop.
            Frames(3);
            Expect(effect.ShownWallpaper == (shell.Wallpaper, area.Location), "the masks show the live wallpaper.");
            // As when a display is added on the left: the window reaches further, the primary display stays.
            Native.SetWindowPos(shell.Wallpaper, 0, area.X - 500, area.Y, area.Width + 500, area.Height, 0x14);
            Frames(1);
            Expect(effect.ShownWallpaper == (shell.Wallpaper, new Point(area.X - 500, area.Y)), "the masks follow a wallpaper window that moved.");
            Native.SetWindowPos(shell.Wallpaper, 0, area.X, area.Y, area.Width, area.Height, 0x14);
            Native.ShowWindow(shell.Wallpaper, 0);
            Check(effect.FollowWallpaper(), "The masks did not follow.");
            nint next = effect.ShownWallpaper.Window;
            Expect(next != shell.Wallpaper && Native.IsWindowVisible(next) && CountMasked(shell.Desktop, icons) == icons.Length,
                $"the masks show the next window ({Native.WindowClass(next)}) once the wallpaper is hidden.");
            Native.ShowWindow(shell.Wallpaper, 8);
            Frames(1);
            Expect(effect.ShownWallpaper.Window == shell.Wallpaper, "the masks show the live wallpaper again once it is back.");
        }
        Check(passed, "The covers did not release or keep what they should.");
    }
}
#endif
