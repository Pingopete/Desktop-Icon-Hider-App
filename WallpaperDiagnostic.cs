using System.Diagnostics;
using System.Text;

namespace DesktopIconHider;

internal static class WallpaperDiagnostic
{
    internal static int Save(string path)
    {
        var details = new StringBuilder();
        details.AppendLine($"Windows {Environment.OSVersion.Version}");
        Screen? screen = Screen.PrimaryScreen;
        details.AppendLine($"Primary display: {screen?.Bounds}, work area: {screen?.WorkingArea}");
        var renderers = WallpaperEngineLayer.RunningRenderers();
        details.AppendLine($"Wallpaper Engine renderer processes in this session: {renderers.Count}");
        var (desktop, list) = DesktopItems.FindExplorerList();
        details.AppendLine($"Visible Explorer icon host: {(list == 0 ? "unavailable" : Native.WindowClass(desktop))}");

        if (screen is not null && list != 0)
        {
            ReportSnapshots(details, screen, list);
            ReportRunningInstances(details, desktop);
            WallpaperEngineLayer? layer = WallpaperEngineLayer.Find(desktop, screen.Bounds, renderers, details);
            if (layer is null)
            {
                details.AppendLine("No separate Wallpaper Engine backdrop found.");
            }
            else
            {
                var region = new Rectangle(screen.Bounds.Location, new Size(32, 32));
                using var cover = new IconCover(region, Color.Empty);
                using var magnifier = new Magnifier();
                bool ready = magnifier.Initialize() && cover.CreateMagnifier() &&
                    cover.SetMagnifierFilter([desktop, cover.Handle]) && cover.RefreshMagnifier();
                details.AppendLine($"Hidden magnifier setup: {(ready ? "accepted" : "unavailable")}.");
                details.AppendLine("The hidden destination only checks setup. Use the owned-window integration test to check pixels.");
            }
            ReportCursor(details, desktop, layer?.Source ?? 0, screen.WorkingArea);
        }

        try
        {
            File.WriteAllText(path, details.ToString());
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static void ReportSnapshots(StringBuilder details, Screen screen, nint list)
    {
        try
        {
            Rectangle[] items = DesktopItems.ReadBounds(list, details);
            ReportBounds(details, "STA MSAA", items, screen);
        }
        catch (Exception error)
        {
            details.AppendLine($"STA MSAA failed: {error.GetType().Name} 0x{error.HResult:X8}");
        }

        try
        {
            Task<DesktopItems> read = Task.Run(() => DesktopItems.ReadPrimary(screen.Bounds));
            if (!read.Wait(TimeSpan.FromSeconds(3)))
            {
                details.AppendLine("Production snapshot timed out.");
                return;
            }
            DesktopItems snapshot = read.Result;
            if (snapshot.List != 0)
            {
                using var cache = new DesktopLayoutCache();
                cache.Bind(snapshot.List);
                details.AppendLine($"Desktop layout notifications: {cache.Watching}");
            }
            string background = snapshot.Live is not null ? "Wallpaper Engine" : snapshot.Picture is not null ? "Windows picture" : "solid color";
            details.AppendLine($"Production snapshot: {snapshot.Unavailable ?? background}");
            ReportBounds(details, "Production MSAA", snapshot.Items, screen);
        }
        catch (Exception error)
        {
            Exception cause = error.GetBaseException();
            details.AppendLine($"Production snapshot failed: {cause.GetType().Name} 0x{cause.HResult:X8}");
        }
    }

    private static void ReportBounds(StringBuilder details, string label, Rectangle[] items, Screen screen)
    {
        details.AppendLine($"{label}: {items.Length} items, {items.Count(screen.WorkingArea.Contains)} wholly in primary work area");
        foreach (Screen display in Screen.AllScreens)
            details.AppendLine($"  Display {display.Bounds}: {items.Count(display.Bounds.Contains)} whole items");
    }

    private static void ReportRunningInstances(StringBuilder details, nint desktop)
    {
        using Process self = Process.GetCurrentProcess();
        var instances = new HashSet<uint>();
        foreach (Process process in Process.GetProcessesByName("DesktopIconHider"))
        {
            using (process)
            {
                if (process.Id == self.Id || process.SessionId != self.SessionId)
                    continue;
                instances.Add((uint)process.Id);
                details.AppendLine($"Running Desktop Icon Hider: PID {process.Id}");
                try
                {
                    string? executable = process.MainModule?.FileName;
                    if (executable is not null)
                    {
                        string path = Path.Combine(Path.GetDirectoryName(executable)!, "DesktopIconHider.dll");
                        details.AppendLine($"  Location: {executable}");
                        if (File.Exists(path))
                        {
                            using var file = File.OpenRead(path);
                            details.AppendLine($"  Adjacent DLL SHA256: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file))}");
                        }
                    }
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    details.AppendLine($"  Location details unavailable: {error.GetType().Name}");
                }
            }
        }
        details.AppendLine($"Running peer instances in this session: {instances.Count}");
        var visited = new HashSet<nint>();
        var alphas = new Dictionary<byte, int>();
        int visible = 0, behind = 0, coverCount = 0;
        bool passedIcons = false;
        int coverStyles = Native.WsExLayered | Native.WsExTransparent | Native.WsExNoActivate | Native.WsExToolWindow;
        for (nint window = Native.GetTopWindow(0); window != 0 && visited.Add(window); window = Native.GetWindow(window, Native.GwNext))
        {
            if (window == desktop)
                passedIcons = true;
            if (!instances.Contains(Native.WindowProcess(window)) || (Native.GetWindowLong(window, -20) & coverStyles) != coverStyles)
                continue;
            coverCount++;
            if (!Native.IsWindowVisible(window))
                continue;
            visible++;
            if (passedIcons)
                behind++;
            if (Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out _))
                alphas[alpha] = alphas.GetValueOrDefault(alpha) + 1;
        }
        details.AppendLine($"Peer cover windows: {coverCount} total, {visible} visible, {behind} visible below Explorer's icon host");
        details.AppendLine("Visible cover alpha counts: " + string.Join(", ", alphas.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}={entry.Value}")));
    }

    private static void ReportCursor(StringBuilder details, nint desktop, nint wallpaper, Rectangle scope)
    {
        if (!Native.GetCursorPos(out Point cursor))
            return;
        nint root = Native.GetAncestor(Native.WindowFromPoint(cursor), 2);
        nint foreground = Native.GetForegroundWindow();
        details.AppendLine($"Pointer in primary work area: {scope.Contains(cursor)}");
        details.AppendLine($"Pointer root is icon host: {root == desktop}; wallpaper host: {wallpaper != 0 && root == wallpaper}");
        details.AppendLine($"Foreground class: {Native.WindowClass(foreground)}; foreground is icon host: {foreground == desktop}; " +
            $"foreground covers work area: {FadeEffect.WindowCovers(scope, foreground, desktop, wallpaper)}");
    }
}

