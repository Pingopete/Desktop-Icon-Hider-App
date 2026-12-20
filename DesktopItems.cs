using System.Runtime.InteropServices;
using Accessibility;

namespace DesktopIconHider;

internal sealed record DesktopItems(nint Desktop, nint List, Rectangle Monitor, Color Background,
    Rectangle[] Items, string? Unavailable = null, bool WallpaperBlocked = false, WallpaperEngineLayer? Live = null,
    string?[]? Names = null)
{
    internal const string DetailsUnavailable = "Windows desktop details unavailable";
    internal static DesktopItems ReadPrimary(Rectangle monitor, bool includeNames = false)
    {
        var (desktop, list) = FindExplorerList();
        if (list == 0 || !Native.IsWindowVisible(list))
            return UnavailableOn(monitor, "Waiting for visible Explorer desktop icons");

        try
        {
            HashSet<uint> renderers = WallpaperEngineLayer.RunningRenderers();
            if (renderers.Count != 0)
            {
                WallpaperEngineLayer? live = WallpaperEngineLayer.Find(desktop, monitor, renderers);
                if (live is null)
                    return UnavailableOn(monitor, "Wallpaper Engine backdrop unavailable");

                return ReadLayout(Color.Empty, live);
            }

            Color? color = ReadBackground(monitor);
            if (color is null)
                return UnavailableOn(monitor, "A Windows solid-color background is required", wallpaperBlocked: true);

            return ReadLayout(color.Value, null);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException)
        {
            return UnavailableOn(monitor, DetailsUnavailable);
        }

        DesktopItems ReadLayout(Color color, WallpaperEngineLayer? live)
        {
            List<string?>? names = includeNames ? [] : null;
            Rectangle[] bounds = ReadBounds(list, names: names);
            return new(desktop, list, monitor, color, bounds, Live: live, Names: names?.ToArray());
        }
    }

    private static DesktopItems UnavailableOn(Rectangle monitor, string reason, bool wallpaperBlocked = false) =>
        new(0, 0, monitor, Color.Empty, [], reason, wallpaperBlocked);

    internal static (nint Desktop, nint List) FindExplorerList(bool requireVisibleIcons = true)
    {
        if (Native.GetShellWindow() == 0)
            return default;

        var visited = new HashSet<nint>();
        for (nint desktop = Native.GetTopWindow(0); desktop != 0 && visited.Add(desktop);
             desktop = Native.GetWindow(desktop, Native.GwNext))
        {
            if (Native.WindowClass(desktop) is not ("Progman" or "WorkerW") ||
                !Native.IsWindowVisible(desktop))
                continue;

            nint view = Native.FindWindowEx(desktop, 0, "SHELLDLL_DefView", null);
            if (view == 0)
                continue;

            nint list = Native.FindWindowEx(view, 0, "SysListView32", null);
            if (list != 0 && (!requireVisibleIcons || Native.IsWindowVisible(list)))
                return (desktop, list);
        }

        return default;
    }

    internal static Rectangle[] ReadBounds(nint list, System.Text.StringBuilder? details = null, List<string?>? names = null)
    {
        const uint objIdClient = unchecked((uint)-4);
        int result = Native.AccessibleObjectFromWindow(list, objIdClient, typeof(IAccessible).GUID,
            out IAccessible accessible);
        details?.AppendLine($"AccessibleObjectFromWindow: 0x{result:X8}");
        Marshal.ThrowExceptionForHR(result);
        try
        {
            int count = accessible.accChildCount;
            int expected = DesktopLayoutCache.ItemCount(list);
            details?.AppendLine($"ListView item count: {expected}");
            details?.AppendLine($"MSAA reports {count} children");
            if (count == 0 && expected == 0)
                return [];
            if (expected < 0 || count < expected)
                throw new COMException("Explorer's icon count was unavailable.");

            var children = new object?[count];
            result = Native.AccessibleChildren(accessible, 0, count, children, out int obtained);
            details?.AppendLine($"AccessibleChildren: 0x{result:X8}, returned {obtained}");
            Marshal.ThrowExceptionForHR(result);

            var items = new List<Rectangle>(obtained);
            int failed = 0;
            int lastError = 0;
            for (int index = 0; index < obtained; index++)
            {
                IAccessible? child = children[index] as IAccessible;
                try
                {
                    if (child is null && children[index] is not int)
                    {
                        details?.AppendLine($"Non-item child at {index}.");
                        continue;
                    }

                    // A provider can return child IDs or full accessible objects.
                    (child ?? accessible).accLocation(out int left, out int top, out int width, out int height,
                        child is null ? children[index]! : 0);
                    if (width > 0 && height > 0)
                    {
                        items.Add(new Rectangle(left, top, width, height));
                        if (names is not null)
                        {
                            string? name;
                            try { name = (child ?? accessible).get_accName(child is null ? children[index]! : 0); }
                            catch (COMException) { name = null; }
                            names.Add(name);
                        }
                    }
                    else
                        details?.AppendLine($"Empty child at {index}, ID {children[index] as int?}.");
                }
                catch (Exception error) when (error is COMException or ArgumentException)
                {
                    failed++;
                    lastError = error.HResult;
                }
                finally
                {
                    if (child is not null && Marshal.IsComObject(child))
                        Marshal.ReleaseComObject(child);
                }
            }

            if (failed > 0)
                details?.AppendLine($"MSAA locations that failed: {failed}, last HRESULT 0x{lastError:X8}");
            // The accessibility tree may have extra non-item children, e.g.
            // an empty header. Require one usable rectangle per ListView item.
            if (obtained != count || items.Count != expected || accessible.accChildCount != count ||
                DesktopLayoutCache.ItemCount(list) != expected)
                throw new COMException("Explorer's icon layout changed while reading it.");
            return items.ToArray();
        }
        finally
        {
            if (Marshal.IsComObject(accessible))
                Marshal.ReleaseComObject(accessible);
        }
    }

    private static Color? ReadBackground(Rectangle primary)
    {
        var clsid = new Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
        var wallpaper = (IDesktopWallpaper)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid)!)!;
        try
        {
            const uint slideshowConfigured = 0x2;
            wallpaper.GetStatus(out uint status);
            if ((status & slideshowConfigured) != 0)
                return null;

            wallpaper.GetMonitorDevicePathCount(out uint count);
            for (uint index = 0; index < count; index++)
            {
                wallpaper.GetMonitorDevicePathAt(index, out string id);
                if (wallpaper.GetMonitorRECT(id, out Native.Rect rect) != 0 || rect.Bounds != primary)
                    continue;

                if (wallpaper.GetWallpaper(id, out string path) != 0 || !string.IsNullOrEmpty(path))
                    return null;

                wallpaper.GetBackgroundColor(out uint color);
                return ColorTranslator.FromWin32((int)color);
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(wallpaper);
        }
    }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        // Slots preceding the getters keep the native vtable layout.
        void UnusedSetWallpaper();
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitor,
            [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);
        void GetMonitorDevicePathAt(uint index, [MarshalAs(UnmanagedType.LPWStr)] out string monitor);
        void GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitor, out Native.Rect rect);
        void UnusedSetBackgroundColor();
        void GetBackgroundColor(out uint color);
        void UnusedSetPosition();
        void UnusedGetPosition();
        void UnusedSetSlideshow();
        void UnusedGetSlideshow();
        void UnusedSetSlideshowOptions();
        void UnusedGetSlideshowOptions();
        void UnusedAdvanceSlideshow();
        void GetStatus(out uint state);
    }
}
