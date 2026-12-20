using System.Diagnostics;
using System.Text;

namespace DesktopIconHider;

internal sealed record WallpaperEngineLayer(nint Source, nint Renderer, uint RendererProcess, Rectangle Bounds)
{
    internal bool StillAvailable() =>
        Native.IsWindowVisible(Source) && Native.IsWindowVisible(Renderer) &&
        Native.WindowProcess(Renderer) == RendererProcess;

    internal static HashSet<uint> RunningRenderers()
    {
        var ids = new HashSet<uint>();
        using Process current = Process.GetCurrentProcess();
        int session = current.SessionId;
        foreach (string executable in new[] { "wallpaper32", "wallpaper64" })
        {
            foreach (Process process in Process.GetProcessesByName(executable))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId == session)
                            ids.Add((uint)process.Id);
                    }
                    catch (InvalidOperationException)
                    {
                        // The provider exited while this snapshot was collected.
                    }
                }
            }
        }
        return ids;
    }

    internal static WallpaperEngineLayer? Find(nint iconHost, Rectangle monitor, HashSet<uint> renderers,
        StringBuilder? details = null)
    {
        if (iconHost == 0 || renderers.Count == 0)
            return null;

        uint explorer = Native.WindowProcess(iconHost);
        var visited = new HashSet<nint>();
        for (nint source = Native.GetWindow(iconHost, Native.GwNext); source != 0 && visited.Add(source);
             source = Native.GetWindow(source, Native.GwNext))
        {
            if (!Native.IsWindowVisible(source))
                continue;

            uint owner = Native.WindowProcess(source);
            string windowClass = Native.WindowClass(source);
            bool providerRoot = renderers.Contains(owner);
            bool shellWallpaperHost = owner == explorer && windowClass is "WorkerW" or "Progman" &&
                Native.FindWindowEx(source, 0, "SHELLDLL_DefView", null) == 0;
            if (!providerRoot && !shellWallpaperHost)
                continue;

            if (!Native.TryGetWindowBounds(source, out Rectangle bounds) || !bounds.Contains(monitor))
            {
                details?.AppendLine($"{windowClass}: host does not cover the primary display");
                continue;
            }

            nint renderer = providerRoot ? source : FindRenderer(source, monitor, renderers, details);
            if (renderer == 0)
            {
                details?.AppendLine($"{windowClass} {bounds}: no visible Wallpaper Engine renderer covers the primary display");
                continue;
            }

            details?.AppendLine($"{windowClass} {bounds}: {Native.WindowClass(renderer)} renderer associated with Wallpaper Engine");
            return new(source, renderer, Native.WindowProcess(renderer), bounds);
        }
        return null;
    }

    private static nint FindRenderer(nint source, Rectangle monitor, HashSet<uint> renderers, StringBuilder? details)
    {
        nint renderer = 0;
        Native.EnumChildWindows(source, (child, _) =>
        {
            if (!Native.IsWindowVisible(child) || !renderers.Contains(Native.WindowProcess(child)) ||
                !Native.TryGetWindowBounds(child, out Rectangle bounds))
                return true;

            details?.AppendLine($"  Wallpaper Engine child {Native.WindowClass(child)} {bounds}");
            if (!bounds.Contains(monitor))
                return true;

            renderer = child;
            return false;
        }, 0);
        return renderer;
    }
}
