using System.Runtime.InteropServices;

namespace DesktopIconHider;

// The shortcut arrow and similar marks are list view overlays. The Shell's
// image factory leaves them out.
internal static unsafe class IconOverlay
{
    internal static int IndexOf(nint list, int item) =>
        SendMessageTimeoutW(list, 0x102C, item, 0xF00, 3, 100, out nint state) != 0 ? ((int)state >> 8) & 15 : 0;

    internal static Bitmap? Load(int overlay)
    {
        if (overlay == 0 || SHGetImageList(2, typeof(IImageList).GUID, out IImageList list) < 0)
            return null;
        try
        {
            if (list.GetOverlayImage(overlay, out int image) < 0 || list.GetIcon(image, 1, out nint handle) < 0 || handle == 0)
                return null;
            try
            {
                using Icon icon = Icon.FromHandle(handle);
                return icon.ToBitmap();
            }
            finally { DestroyIcon(handle); }
        }
        finally { Marshal.ReleaseComObject(list); }
    }

    // Programs that ask for administrator rights carry the UAC shield. It is
    // not a list view overlay: the icon handler reports it.
    internal static bool NeedsShield(DesktopArtwork.IShellItem item)
    {
        if (item.BindToHandler(0, new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"), typeof(IExtractIcon).GUID, out object value) < 0)
            return false;
        try
        {
            const uint checkShield = 0x200, shield = 0x200, noShield = 0x400;
            char* path = stackalloc char[260];
            return value is IExtractIcon extract && extract.GetIconLocation(checkShield, path, 260, out _, out uint flags) >= 0 &&
                (flags & (shield | noShield)) == shield;
        }
        finally { Marshal.ReleaseComObject(value); }
    }

    internal static Bitmap? LoadShield()
    {
        var info = new StockIcon { Size = (uint)sizeof(StockIcon) };
        if (SHGetStockIconInfo(77, 0x4000, ref info) < 0 || SHGetImageList(2, typeof(IImageList).GUID, out IImageList list) < 0) // SIID_SHIELD
            return null;
        try
        {
            if (list.GetIcon(info.SystemIndex, 1, out nint handle) < 0 || handle == 0)
                return null;
            try
            {
                using Icon icon = Icon.FromHandle(handle);
                return icon.ToBitmap();
            }
            finally { DestroyIcon(handle); }
        }
        finally { Marshal.ReleaseComObject(list); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StockIcon
    {
        internal uint Size;
        internal nint Handle;
        internal int SystemIndex, Index;
        internal fixed char Path[260];
    }

    [ComImport, Guid("000214FA-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IExtractIcon
    {
        [PreserveSig] int GetIconLocation(uint flags, char* path, uint length, out int index, out uint result);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetStockIconInfo(int id, uint flags, ref StockIcon info);

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        void Add(); void ReplaceIcon(); void SetOverlayImage(); void Replace(); void AddMasked(); void Draw(); void Remove();
        [PreserveSig] int GetIcon(int index, int flags, out nint icon);
        void GetImageInfo(); void Copy(); void Merge(); void Clone(); void GetImageRect(); void GetIconSize(); void SetIconSize();
        void GetImageCount(); void SetImageCount(); void SetBkColor(); void GetBkColor(); void BeginDrag(); void EndDrag();
        void DragEnter(); void DragLeave(); void DragMove(); void SetDragCursorImage(); void DragShowNolock(); void GetDragImage();
        void GetItemFlags();
        [PreserveSig] int GetOverlayImage(int overlay, out int index);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int size, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IImageList list);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}
