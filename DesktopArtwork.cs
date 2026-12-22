using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace DesktopIconHider;

// IconBottom and Label describe Explorer's hot area. Exact means the tile
// matches Explorer's drawing, so it can also stand in for a selected icon.
// Unfolded is the picture with every line of the title, if that differs.
internal sealed record ArtworkTile(Size Size, int[] Pixels, int IconBottom = 0, Rectangle Label = default, bool Exact = false,
    ArtworkTile? Unfolded = null)
{
    // Explorer highlights an icon over the full width beside the picture, but
    // only over the title itself below it. The rest counts as empty desktop.
    internal bool HitTest(Point point) => new Rectangle(Point.Empty, Size).Contains(point) &&
        (IconBottom == 0 || point.Y < IconBottom || Label.Contains(point));
}

// The worker exchanges plain premultiplied pixels with the UI. It does not
// share Shell COM objects, file handles, or GDI bitmaps with a fade frame.
internal sealed class DesktopArtwork
{
    private readonly record struct ImageKey(string Identity, string Label, int IconSize, uint Dpi, Size TileSize, int Overlay, bool Shield);
    private sealed record ImageEntry(ArtworkTile Tile, DateTime Changed, long CheckedAt);
    private readonly Dictionary<ImageKey, ImageEntry> images = [];
    internal Dictionary<Rectangle, ArtworkTile> Tiles { get; } = [];
    private readonly Dictionary<(string Name, Size Size), ArtworkTile> named = [];

    // Pictures belong to a title and a size, not to a place. A moved icon has
    // its picture in the first frame of the new layout.
    internal Dictionary<Rectangle, ArtworkTile> TilesFor(DesktopItems items)
    {
        var tiles = new Dictionary<Rectangle, ArtworkTile>();
        if (items.Names is not { } names || names.Length != items.Items.Length)
            return tiles;
        var counts = names.Where(name => name is not null).GroupBy(name => name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
            if (names[i] is { } name && counts[name] == 1 && named.TryGetValue((name, items.Items[i].Size), out ArtworkTile? tile))
                tiles.TryAdd(items.Items[i], tile);
        return tiles;
    }

    internal static DesktopArtwork ForTest(DesktopItems items, Func<int, ArtworkTile> tile)
    {
        var art = new DesktopArtwork();
        for (int i = 0; i < items.Items.Length; i++)
            art.named[(items.Names![i]!, items.Items[i].Size)] = tile(i);
        return art;
    }
    internal string? Failure { get; private set; }
    internal string Summary { get; private set; } = "";

    internal static Task<DesktopArtwork> ReadAsync(DesktopItems items, uint dpi, DesktopArtwork? previous)
    {
        var result = new TaskCompletionSource<DesktopArtwork>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { result.SetResult(Read(items, dpi, previous)); }
            catch (Exception error) { result.SetException(error); }
        })
        {
            IsBackground = true,
            Name = "Desktop artwork cache"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    private static DesktopArtwork Read(DesktopItems items, uint dpi, DesktopArtwork? previous)
    {
        var artwork = new DesktopArtwork();
        if (items.Names is not { } names || names.Length != items.Items.Length)
            return artwork;

        object? windows = null, browserDispatch = null, browser = null, view = null;
        try
        {
            // Match unique names from the Shell and the accessibility view.
            // Neither enumeration is required to be in the other's order.
            windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass)!);
            object location = 0, root = null!;
            Check(((IShellWindows)windows!).FindWindowSW(ref location, ref root, 8, out _, 1, out browserDispatch));
            var provider = (IShellServiceProvider)browserDispatch!;
            Check(provider.QueryService(TopLevelBrowser, typeof(IShellBrowser).GUID, out browser));
            Check(((IShellBrowser)browser).QueryActiveShellView(out view));
            var folder = (IFolderView2)view;
            Check(folder.GetViewModeAndIconSize(out _, out int iconSize));
            Check(folder.ItemCount(2, out int count)); // SVGIO_ALLVIEW
            artwork.Summary = $"Shell items {count}; accessibility items {names.Length}; icon size {iconSize}.";
            if (count <= 0 || iconSize is < 8 or > 512)
                return artwork;

            var locations = names.Zip(items.Items).Where(entry => !string.IsNullOrEmpty(entry.First))
                .GroupBy(entry => entry.First!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Second, StringComparer.OrdinalIgnoreCase);
            var encountered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long now = Environment.TickCount64;
            var overlayOf = new Dictionary<Rectangle, int>();
            for (int index = 0; index < items.Items.Length; index++)
                overlayOf[items.Items[index]] = IconOverlay.IndexOf(items.List, index);
            using var title = new IconLabel(dpi);
            int found = 0, named = 0, fit = 0, restored = 0, failedImages = 0;
            int lastItemError = 0;
            for (int index = 0; index < count; index++)
            {
                object? shellObject = null;
                try
                {
                    int itemResult = folder.Item(index, out nint relative);
                    if (itemResult >= 0 && relative != 0)
                    {
                        try
                        {
                            // The Desktop is the root of the Shell namespace.
                            itemResult = SHCreateItemFromIDList(relative, typeof(IShellItem).GUID, out shellObject);
                        }
                        finally { Marshal.FreeCoTaskMem(relative); }
                    }
                    if (itemResult < 0 || shellObject is not IShellItem shellItem)
                    {
                        lastItemError = itemResult;
                        continue;
                    }
                    found++;
                    if (LabelOf(shellItem, 0) is not { Length: > 0 } label ||
                        !locations.TryGetValue(label, out Rectangle bounds))
                        continue;
                    named++;
                    if (!encountered.Add(label))
                    {
                        artwork.Tiles.Remove(bounds);
                        continue;
                    }
                    if (!items.Monitor.Contains(bounds) || bounds.Width < iconSize || bounds.Height < iconSize ||
                        bounds.Width > 768 || bounds.Height > 768 ||
                        LabelOf(shellItem, 0x80028000) is not { Length: > 0 } identity)
                        continue;
                    fit++;
                    var key = new ImageKey(identity, label, iconSize, dpi, bounds.Size, overlayOf.GetValueOrDefault(bounds), Shield: false);
                    DateTime changed = Path.IsPathFullyQualified(identity) ? File.GetLastWriteTimeUtc(identity) : DateTime.MinValue;
                    ImageEntry? saved = previous?.images.GetValueOrDefault(key);
                    ImageEntry? entry = saved;
                    if (saved is null || saved.Changed != changed || now - saved.CheckedAt > 60000)
                    {
                        if (shellObject is IShellItemImageFactory factory && TryLoadTile(factory, key with { Shield = IconOverlay.NeedsShield(shellItem) }, title) is { } tile)
                        {
                            if (saved is not null && saved.Tile.Pixels.AsSpan().SequenceEqual(tile.Pixels))
                                tile = saved.Tile;
                            entry = new(tile, changed, now);
                        }
                        else
                            failedImages++;
                    }
                    if (entry is not null)
                    {
                        if (entry == saved)
                            restored++;
                        artwork.images[key] = entry;
                        artwork.Tiles.TryAdd(bounds, entry.Tile);
                        artwork.named[(label, bounds.Size)] = entry.Tile;
                    }
                }
                catch (Exception error) when (error is ArgumentException or IOException or
                    UnauthorizedAccessException or ExternalException)
                {
                    // A missing or unsupported item continues with the normal fade.
                }
                finally { Release(shellObject); }
            }
            artwork.Summary += $" With unique names {locations.Count}; Shell items read {found}; last item HRESULT 0x{lastItemError:X8}; " +
                $"name matches {named}; usable bounds {fit}; reused {restored}; failed images {failedImages}.";
            // Explorer can rearrange or replace the view while the worker is
            // active. Do not publish a result for a different icon list.
            if (DesktopItems.FindExplorerList().List != items.List ||
                DesktopLayoutCache.ItemCount(items.List) != names.Length)
                artwork.Tiles.Clear();
        }
        catch (Exception error) when (error is InvalidCastException or ArgumentException or
            IOException or UnauthorizedAccessException or ExternalException)
        {
            artwork.Failure = $"{error.GetType().Name} 0x{error.HResult:X8}";
            artwork.Tiles.Clear();
        }
        finally
        {
            Release(view);
            Release(browser);
            Release(browserDispatch);
            Release(windows);
        }
        return artwork;
    }

    private static ArtworkTile? TryLoadTile(IShellItemImageFactory factory, ImageKey key, IconLabel title)
    {
        try { return LoadTile(factory, key, title); }
        catch (Exception error) when (error is ExternalException or ArgumentException) { return null; }
    }

    private static ArtworkTile? LoadTile(IShellItemImageFactory factory, ImageKey key, IconLabel title)
    {
        if (LoadImage(factory, key.IconSize) is not { } icon)
            return null;
        {
            if (title.Arrange(key.TileSize, key.IconSize, key.Label) is { } place)
            {
                using (icon)
                {
                    ArtworkTile? unfolded = null;
                    if (!place.Whole)
                    {
                        // The whole item also covers the folded lines it replaces.
                        int height = key.TileSize.Height + Math.Max(0, place.FullLines - place.Fit) * title.LineHeight;
                        var size = new Size(key.TileSize.Width, height);
                        if (title.Arrange(size, key.IconSize, key.Label, unfolded: true) is not { } all ||
                            (unfolded = Compose(icon, size, all, key, title)) is null)
                            return null;
                    }
                    if (Compose(icon, key.TileSize, place, key, title) is { } folded)
                        return folded with { Unfolded = unfolded };
                    return null;
                }
            }
            using (icon)
            using (var tile = new Bitmap(key.TileSize.Width, key.TileSize.Height, PixelFormat.Format32bppPArgb))
            {
                using (Graphics graphics = Graphics.FromImage(tile))
                {
                    int artX = (tile.Width - icon.Width) / 2;
                    graphics.DrawImageUnscaled(icon, artX, 0);
                    int labelTop = icon.Height + Math.Max(1, (int)Math.Round(key.Dpi / 48d));
                    if (labelTop < tile.Height)
                    {
                        using Font titleFont = SystemFonts.IconTitleFont ?? SystemFonts.DefaultFont;
                        using var font = new Font(titleFont.FontFamily,
                            titleFont.SizeInPoints * key.Dpi / 72, FontStyle.Regular, GraphicsUnit.Pixel);
                        using var format = new StringFormat
                        {
                            Alignment = StringAlignment.Center,
                            Trimming = StringTrimming.EllipsisCharacter,
                            FormatFlags = StringFormatFlags.LineLimit
                        };
                        var box = new RectangleF(0, labelTop, tile.Width, tile.Height - labelTop);
                        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        using var shadow = new SolidBrush(Color.FromArgb(190, Color.Black));
                        graphics.DrawString(key.Label, font, shadow,
                            new RectangleF(box.X, box.Y + 1, box.Width, box.Height), format);
                        graphics.DrawString(key.Label, font, Brushes.White, box, format);
                    }
                }
                return new ArtworkTile(tile.Size, ArtworkBitmap.CopyPixels(tile));
            }
        }
    }

    // Runs on the STA worker. From medium icons up, Explorer shows a preview
    // of folders and pictures unless that is turned off in Folder Options.
    private static Bitmap? LoadImage(IShellItemImageFactory factory, int iconSize)
    {
        const uint preview = 0, iconOnly = 4;
        bool previews = iconSize >= 48 && Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "IconsOnly", 0) is not 1;
        Bitmap? image = Load(iconSize, previews ? preview : iconOnly) ?? (previews ? Load(iconSize, iconOnly) : null);
        if (image is null || image.Width == image.Height)
            return image;
        // A picture's preview is a little smaller, to leave room for its frame.
        image.Dispose();
        return Load(iconSize - ThumbnailMargin, preview) ?? Load(iconSize, iconOnly);

        Bitmap? Load(int size, uint flags)
        {
            if (factory.GetImage(new Size(size, size), flags, out nint handle) < 0 || handle == 0)
                return null;
            try { return ArtworkBitmap.ReadIcon(handle); }
            finally { ArtworkBitmap.DeleteObject(handle); }
        }
    }
    private const int ThumbnailMargin = 6;

    private static ArtworkTile? Compose(Bitmap icon, Size size, IconLabel.Placement place, ImageKey key, IconLabel title)
    {
        if (title.Paint(size, place) is not { } text)
            return null;
        using var art = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        var box = new Rectangle((art.Width - key.IconSize) / 2, place.IconTop, key.IconSize, key.IconSize);
        bool thumbnail = icon.Width != key.IconSize || icon.Height != key.IconSize;
        using (Graphics graphics = Graphics.FromImage(art))
        {
            if (thumbnail) // stands on the bottom of its frame
                graphics.DrawImageUnscaled(icon, box.X + (box.Width - 2 - icon.Width) / 2, box.Bottom - 4 - icon.Height);
            else
                graphics.DrawImageUnscaled(icon, box.Location);
            using Bitmap? overlay = IconOverlay.Load(key.Overlay);
            if (overlay is not null)
            {
                // Explorer keeps the large-icon mark at every size.
                int mark = Math.Min(key.IconSize, (int)Math.Round(key.Dpi / 3d));
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                graphics.DrawImage(overlay, new Rectangle(box.X, box.Bottom - mark, mark, mark));
            }
            using Bitmap? shield = key.Shield ? IconOverlay.LoadShield() : null;
            if (shield is not null)
            {
                int side = key.IconSize / 2;
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                graphics.DrawImage(shield, new Rectangle(box.Right - side, box.Bottom - side, side, side));
            }
        }
        int[] pixels = ArtworkBitmap.CopyPixels(art);
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = ArtworkBitmap.Over(text[i], pixels[i]);
        int iconBottom = place.TextTop - 1;
        var label = new Rectangle((art.Width - place.TextWidth - 4) / 2, iconBottom, place.TextWidth + 4, art.Height - iconBottom);
        return new ArtworkTile(size, pixels, iconBottom, label, Exact: !thumbnail);
    }

    private static string? LabelOf(IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out nint value) < 0)
            return null;
        try { return Marshal.PtrToStringUni(value); }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        // Earlier slots are only declared to preserve the native vtable order.
        void Count(); void Item(); void NewEnum(); void Register(); void RegisterPending();
        void Revoke(); void OnNavigate(); void OnActivated();
        [PreserveSig] int FindWindowSW([MarshalAs(UnmanagedType.Struct)] ref object location,
            [MarshalAs(UnmanagedType.Struct)] ref object root, int windowClass, out int window, int options,
            [MarshalAs(UnmanagedType.IDispatch)] out object dispatch);
    }

    [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        [PreserveSig] int QueryService(in Guid service, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB();
        void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject();
        void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView2
    {
        void GetCurrentViewMode(); void SetCurrentViewMode(); void GetFolder();
        [PreserveSig] int Item(int index, out nint relative);
        [PreserveSig] int ItemCount(uint flags, out int count);
        void Items(); void GetSelectionMarkedItem(); void GetFocusedItem(); void GetItemPosition();
        void GetSpacing(); void GetDefaultSpacing(); void GetAutoArrange(); void SelectItem(); void SelectAndPositionItems();
        void SetGroupBy(); void GetGroupBy(); void SetViewProperty(); void GetViewProperty(); void SetTileViewProperties();
        void SetExtendedTileViewProperties(); void SetText(); void SetCurrentFolderFlags(); void GetCurrentFolderFlags();
        void GetSortColumnCount(); void SetSortColumns(); void GetSortColumns();
        void GetItem();
        void GetVisibleItem(); void GetSelectedItem(); void GetSelection(); void GetSelectionState(); void InvokeVerbOnSelection();
        void SetViewModeAndIconSize();
        [PreserveSig] int GetViewModeAndIconSize(out int mode, out int size);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint context, in Guid handler, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object value);
        void GetParent();
        [PreserveSig] int GetDisplayName(uint kind, out nint value);
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Size size, uint flags, out nint bitmap);
    }

    [DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(nint item, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object value);
}
