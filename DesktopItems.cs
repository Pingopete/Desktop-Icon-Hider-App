using System.Runtime.InteropServices;
using Accessibility;

namespace DesktopIconHider;

internal sealed record DesktopItems(nint Desktop, nint List, Rectangle Monitor, Color Background,
    Rectangle[] Items, string? Unavailable = null, bool WallpaperBlocked = false, WallpaperEngineLayer? Live = null,
    string?[]? Names = null, StaticWallpaper? Picture = null)
{
    internal const string DetailsUnavailable = "Windows desktop details unavailable";
    internal static DesktopItems ReadPrimary(Rectangle monitor, bool includeNames = false, StaticWallpaper? previousPicture = null)
    {
        var (desktop, list) = FindExplorerList();
        if (list == 0 || !Native.IsWindowVisible(list))
            return UnavailableOn(monitor, "Waiting for visible Explorer desktop icons");

        try
        {
            WallpaperEngineLayer? live = WallpaperEngineLayer.Find(desktop, monitor, WallpaperEngineLayer.RunningRenderers());
            if (live is not null)
                return ReadLayout(Color.Empty, live, null);

            if (StaticWallpaper.Read(monitor, previousPicture) is not { } windows)
                return UnavailableOn(monitor, "Windows wallpaper is temporarily unavailable", wallpaperBlocked: true);

            return ReadLayout(windows.Color, null, windows.Picture);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException)
        {
            return UnavailableOn(monitor, DetailsUnavailable);
        }

        DesktopItems ReadLayout(Color color, WallpaperEngineLayer? live, StaticWallpaper? picture)
        {
            List<string?>? names = includeNames ? [] : null;
            Rectangle[] bounds = ReadBounds(list, names: names);
            return new(desktop, list, monitor, color, bounds, Live: live, Names: names?.ToArray(), Picture: picture);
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

}
