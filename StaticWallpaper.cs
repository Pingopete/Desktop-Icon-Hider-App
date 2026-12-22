using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal enum WallpaperPosition { Center, Tile, Stretch, Fit, Fill, Span }

internal sealed class StaticWallpaper
{
    private readonly record struct Source(string Path, DateTime Modified, long Length,
        Rectangle Monitor, Rectangle Desktop, WallpaperPosition Position, Color Color);

    private readonly Rectangle monitor;
    private readonly int[] pixels;
    private Source source;

    private StaticWallpaper(Rectangle monitor, int[] pixels)
    {
        this.monitor = monitor;
        this.pixels = pixels;
    }

    internal static (Color Color, StaticWallpaper? Picture)? Read(Rectangle primary, StaticWallpaper? previous)
    {
        IDesktopWallpaper? settings = null;
        try
        {
            var clsid = new Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
            settings = (IDesktopWallpaper)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid)!)!;
            settings.GetBackgroundColor(out uint value);
            Color color = ColorTranslator.FromWin32((int)value);
            settings.GetMonitorDevicePathCount(out uint count);
            Rectangle desktop = primary;
            string? monitorId = null;
            for (uint index = 0; index < count; index++)
            {
                settings.GetMonitorDevicePathAt(index, out string id);
                if (settings.GetMonitorRECT(id, out Native.Rect screen) != 0 || screen.Bounds.IsEmpty)
                    continue;
                desktop = Rectangle.Union(desktop, screen.Bounds);
                if (screen.Bounds == primary)
                    monitorId = id;
            }
            if (monitorId is null)
                return null;

            settings.GetWallpaper(monitorId, out string path);
            if (string.IsNullOrEmpty(path))
                return PictureMissing() ? null : (color, null);
            settings.GetPosition(out WallpaperPosition position);
            var file = new FileInfo(path);
            var source = new Source(path, file.LastWriteTimeUtc, file.Length, primary, desktop, position, color);
            if (previous?.source == source)
                return (color, previous);

            // Decode and scale on the layout worker. Covers only blit their
            // own rectangles from the finished monitor image at paint time.
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using Image image = Image.FromStream(stream, useEmbeddedColorManagement: true, validateImageData: true);
            StaticWallpaper picture = Render(image, primary, desktop, position, color);
            picture.source = source;
            return (color, picture);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ExternalException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (settings is not null)
                Marshal.ReleaseComObject(settings);
        }
    }

    // Windows goes on showing a picture whose file is gone, but reports no picture in every
    // second answer. The background color would then be wrong.
    private static bool PictureMissing() =>
        Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", null) is string { Length: > 0 } path &&
        !File.Exists(path);

    internal static StaticWallpaper Render(Image image, Rectangle primary, Rectangle desktop,
        WallpaperPosition position, Color color)
    {
        using var rendered = new Bitmap(primary.Width, primary.Height, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(rendered))
        {
            graphics.Clear(color);
            graphics.TranslateTransform(-primary.X, -primary.Y);
            if (position == WallpaperPosition.Tile)
            {
                using var brush = new TextureBrush(image) { WrapMode = WrapMode.Tile };
                brush.TranslateTransform(desktop.X, desktop.Y);
                graphics.FillRectangle(brush, primary);
            }
            else
            {
                Rectangle target = position == WallpaperPosition.Span ? desktop : primary;
                Rectangle placement = Place(image.Size, target, position);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                using var attributes = new ImageAttributes();
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(image, placement, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
            }
        }
        return new(primary, ArtworkBitmap.CopyPixels(rendered));
    }

    private static Rectangle Place(Size image, Rectangle target, WallpaperPosition position)
    {
        if (position == WallpaperPosition.Stretch)
            return target;
        double horizontal = target.Width / (double)image.Width;
        double vertical = target.Height / (double)image.Height;
        double scale = position switch
        {
            WallpaperPosition.Fit => Math.Min(horizontal, vertical),
            WallpaperPosition.Fill or WallpaperPosition.Span => Math.Max(horizontal, vertical),
            _ => 1
        };
        int width = Math.Max(1, (int)Math.Round(image.Width * scale));
        int height = Math.Max(1, (int)Math.Round(image.Height * scale));
        return new(target.Left + (target.Width - width) / 2, target.Top + (target.Height - height) / 2, width, height);
    }

    internal unsafe void Paint(nint dc, Rectangle bounds)
    {
        if (!monitor.Contains(bounds))
            return;
        var info = ArtworkBitmap.BitmapInfo.For(new Size(monitor.Width, bounds.Height));
        fixed (int* data = pixels)
        {
            int* rows = data + (bounds.Y - monitor.Y) * monitor.Width;
            StretchDIBits(dc, 0, 0, bounds.Width, bounds.Height, bounds.X - monitor.X, 0,
                bounds.Width, bounds.Height, rows, in info, 0, 0x00cc0020); // SRCCOPY
        }
    }

    [DllImport("gdi32.dll")]
    private static extern unsafe int StretchDIBits(nint dc, int x, int y, int width, int height,
        int sourceX, int sourceY, int sourceWidth, int sourceHeight, int* bits,
        in ArtworkBitmap.BitmapInfo info, uint usage, uint operation);

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void UnusedSetWallpaper();
        void GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitor, [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);
        void GetMonitorDevicePathAt(uint index, [MarshalAs(UnmanagedType.LPWStr)] out string monitor);
        void GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitor, out Native.Rect rect);
        void UnusedSetBackgroundColor();
        void GetBackgroundColor(out uint color);
        void UnusedSetPosition();
        void GetPosition(out WallpaperPosition position);
    }
}
