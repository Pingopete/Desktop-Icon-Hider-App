using System.Runtime.InteropServices;
using Accessibility;

namespace DesktopIconHider;

internal sealed record DesktopItems(nint Desktop, nint List, Rectangle Monitor, Color Background,
    Rectangle[] Items, string? Unavailable = null, bool WallpaperBlocked = false, WallpaperEngineLayer? Live = null,
    string?[]? Names = null, StaticWallpaper? Picture = null,
    Rectangle Focused = default, Rectangle FocusedWhole = default,
    HashSet<Rectangle>? Selected = null, long Metrics = 0)
{
    // Explorer shows every line of the focused title. Keep the folded bounds as
    // the icon's identity, so focus never counts as a change of the layout.
    internal static (Rectangle Item, Rectangle Whole) Fold(nint list, Rectangle[] items, IReadOnlyList<string?>? names, DesktopItems? previous)
    {
        int focused = DesktopLayoutCache.FocusedItem(list);
        if (focused < 0 || focused >= items.Length)
            return default;
        Rectangle whole = items[focused];
        int folded = 0;
        if (names?[focused] is { } name && previous?.Names is { } before)
            for (int i = 0; i < before.Length; i++)
                if (before[i] == name && previous.Items[i].Width == whole.Width)
                    folded = previous.Items[i].Height;
        if (folded == 0)
            folded = items.Where((_, i) => i != focused).Select(item => item.Height).DefaultIfEmpty(whole.Height).Max();
        items[focused] = whole with { Height = Math.Min(folded, whole.Height) };
        return (items[focused], whole);
    }

    internal const string DetailsUnavailable = "Windows desktop details unavailable";
    internal static DesktopItems ReadPrimary(Rectangle monitor, bool includeNames = false, DesktopItems? previous = null)
    {
        var (desktop, list) = FindExplorerList();
        if (list == 0 || !Native.IsWindowVisible(list))
            return UnavailableOn(monitor, "Waiting for visible Explorer desktop icons");

        try
        {
            WallpaperEngineLayer? live = WallpaperEngineLayer.Find(desktop, monitor, WallpaperEngineLayer.RunningRenderers());
            if (live is null && previous?.Desktop == desktop && previous.Live?.HostAvailable() == true)
                live = previous.Live;
            if (live is not null)
                return ReadLayout(Color.Empty, live, null);

            if (StaticWallpaper.Read(monitor, previous?.Picture) is not { } windows)
                return WallpaperEngineLayer.FindHost(desktop, monitor) is { } host ? ReadLayout(Color.Empty, host, null) :
                    UnavailableOn(monitor, "Windows wallpaper is temporarily unavailable", wallpaperBlocked: true);

            return ReadLayout(windows.Color, null, windows.Picture);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException)
        {
            return UnavailableOn(monitor, DetailsUnavailable);
        }

        DesktopItems ReadLayout(Color color, WallpaperEngineLayer? live, StaticWallpaper? picture)
        {
            List<string?>? names = includeNames ? [] : null;
            // Read before the bounds, so a size change in between is noticed later.
            long metrics = DesktopLayoutCache.Metrics(list);
            Rectangle[] bounds = ReadBounds(list, names: names);
            var (focused, whole) = Fold(list, bounds, names, previous?.Metrics == metrics ? previous : null);
            return new(desktop, list, monitor, color, bounds, Live: live, Names: names?.ToArray(), Picture: picture,
                Focused: focused, FocusedWhole: whole, Selected: DesktopLayoutCache.SelectedOf(list, bounds), Metrics: metrics);
        }
    }

    private static DesktopItems UnavailableOn(Rectangle monitor, string reason, bool wallpaperBlocked = false) =>
        new(0, 0, monitor, Color.Empty, [], reason, wallpaperBlocked);

    internal static (nint Desktop, nint List) FindExplorerList(bool requireVisibleIcons = true)
    {
        if (Native.GetShellWindow() == 0)
            return default;

        // One call for the whole order: a popup that closes halfway would end a walk
        // from window to window before it reaches the desktop.
        foreach (nint desktop in WindowStack.Snapshot())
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
            int failed = 0, skipped = 0;
            int lastError = 0;
            for (int index = 0; index < obtained; index++)
            {
                IAccessible? child = children[index] as IAccessible;
                try
                {
                    // The rename field is an extra child, not an icon.
                    if (child is not null && child.get_accRole(0) is not 34)
                    {
                        skipped++;
                        continue;
                    }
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
