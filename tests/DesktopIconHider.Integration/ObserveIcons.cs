using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void ObserveRunningIconFades(StringBuilder report)
    {
        var screen = Screen.PrimaryScreen ?? throw new InvalidOperationException("Primary display unavailable.");
        Rectangle scope = screen.WorkingArea;
        DesktopItems items = DesktopItems.ReadPrimary(screen.Bounds);
        Point[] icons = items.Items.Where(scope.Contains).Select(TileCenter).ToArray();
        Check(icons.Length > 0, items.Unavailable ?? "No primary icons found.");

        int session = Process.GetCurrentProcess().SessionId;
        var owners = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName("DesktopIconHider"))
        {
            using (process)
                if (process.SessionId == session)
                    owners.Add((uint)process.Id);
        }
        Check(owners.Count > 0, "The tray app is not running.");

        string? last = null;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < 18)
        {
            var covers = new List<Tile>();
            var visited = new HashSet<nint>();
            var taskbar = new NativeTaskbar().Read()?.Dock;
            for (nint window = Native.GetTopWindow(0); window != 0 && window != items.Desktop && visited.Add(window);
                window = Native.GetWindow(window, Native.GwNext))
            {
                if (!owners.Contains(Native.WindowProcess(window)) || !Native.IsWindowVisible(window) ||
                    !Native.TryGetWindowBounds(window, out Rectangle bounds) ||
                    bounds == taskbar || !icons.Any(bounds.Contains) ||
                    !Native.GetLayeredWindowAttributes(window, out _, out byte opacity, out _) || opacity == 0)
                    continue;
                covers.Add(new Tile(window, bounds, opacity));
            }
            int covered = 0, partial = 0;
            foreach (Point point in icons)
            {
                bool opaque = false, attenuated = false;
                foreach (Tile cover in covers)
                {
                    if (!ContainsRegion(cover, point))
                        continue;
                    if (cover.Alpha == 255)
                    {
                        opaque = true;
                        break;
                    }
                    attenuated = true;
                }
                if (opaque)
                    covered++;
                else if (attenuated)
                    partial++;
            }
            nint foreground = Native.GetForegroundWindow();
            bool blocked = FadeEffect.WindowCovers(scope, foreground, items.Desktop, items.Live?.Source ?? 0) ||
                FadeEffect.OtherWindowCovers(scope, foreground, items.Desktop, items.Live?.Source ?? 0);
            string pointer = "off primary";
            if (Native.GetCursorPos(out Point pos) && scope.Contains(pos))
            {
                nint root = Native.GetAncestor(Native.WindowFromPoint(pos), 2);
                pointer = root == items.Desktop || root == items.Live?.Source ? "over desktop" : "over another window";
            }
            string line = $"Pointer {pointer}. Full-cover window {blocked}. Icon masks: {covered} opaque, {partial} partial, " +
                $"{icons.Length - covered - partial} uncovered.";
            if (line != last)
            {
                report.AppendLine($"{timer.Elapsed.TotalSeconds:F1}s {line}");
                last = line;
            }
            Thread.Sleep(100);
        }
    }
}
