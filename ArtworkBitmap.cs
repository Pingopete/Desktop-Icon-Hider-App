using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopIconHider;

internal static class ArtworkBitmap
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct BitmapInfo
    {
        internal uint HeaderSize;
        internal int Width, Height;
        internal ushort Planes, BitsPerPixel;
        internal uint Compression, ImageSize;
        internal int XPelsPerMeter, YPelsPerMeter;
        internal uint ColorsUsed, ImportantColors;

        internal static BitmapInfo For(Size size) => new()
        {
            HeaderSize = (uint)Marshal.SizeOf<BitmapInfo>(),
            Width = size.Width,
            Height = -size.Height,
            Planes = 1,
            BitsPerPixel = 32
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        internal int Type, Width, Height, Stride;
        internal ushort Planes, BitsPerPixel;
        internal nint Bits;
    }

    internal static Bitmap? ReadIcon(nint handle)
    {
        if (GetObjectW(handle, Marshal.SizeOf<NativeBitmap>(), out NativeBitmap source) == 0 ||
            source.Width is < 1 or > 512 || source.Height is < 1 or > 512)
            return null;
        var size = new Size(source.Width, source.Height);
        BitmapInfo info = BitmapInfo.For(size);
        int[] pixels = new int[size.Width * size.Height];
        nint dc = CreateCompatibleDC(0);
        if (dc == 0)
            return null;
        try
        {
            if (GetDIBits(dc, handle, 0, (uint)size.Height, pixels, ref info, 0) != size.Height)
                return null;
        }
        finally { DeleteDC(dc); }

        int color = 0;
        bool hasVisiblePixel = false, hasDetail = false, straightAlpha = false;
        foreach (int pixel in pixels)
        {
            int alpha = (int)((uint)pixel >> 24);
            if (alpha == 0)
                continue;
            hasDetail |= hasVisiblePixel && color != pixel;
            color = pixel;
            hasVisiblePixel = true;
            straightAlpha |= (pixel & 255) > alpha || ((pixel >> 8) & 255) > alpha || ((pixel >> 16) & 255) > alpha;
        }
        if (!hasDetail)
            return null;
        for (int i = 0; i < pixels.Length; i++)
        {
            byte alpha = (byte)((uint)pixels[i] >> 24);
            if (alpha == 0)
                pixels[i] = 0;
            else if (straightAlpha)
                pixels[i] = ScalePixel(pixels[i] | unchecked((int)0xff000000), alpha);
        }

        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            Transfer(bitmap, pixels, write: true);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    internal static int[] CopyPixels(Bitmap bitmap)
    {
        var pixels = new int[bitmap.Width * bitmap.Height];
        Transfer(bitmap, pixels, write: false);
        return pixels;
    }

    private static void Transfer(Bitmap bitmap, int[] pixels, bool write)
    {
        BitmapData data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size),
            write ? ImageLockMode.WriteOnly : ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
            {
                nint address = data.Scan0 + y * data.Stride;
                if (write)
                    Marshal.Copy(pixels, y * bitmap.Width, address, bitmap.Width);
                else
                    Marshal.Copy(address, pixels, y * bitmap.Width, bitmap.Width);
            }
        }
        finally { bitmap.UnlockBits(data); }
    }

    // Runs a GDI painter on a top-down 32-bit surface filled with one color.
    internal static unsafe int[]? Paint(Size size, int background, Func<nint, bool> painter)
    {
        nint dc = CreateCompatibleDC(0), bitmap = 0, original = 0;
        if (dc == 0)
            return null;
        try
        {
            bitmap = CreateDIBSection(dc, BitmapInfo.For(size), 0, out nint bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                return null;
            original = SelectObject(dc, bitmap);
            var pixels = new Span<int>((void*)bits, size.Width * size.Height);
            pixels.Fill(background);
            if (!painter(dc) || !GdiFlush())
                return null;
            return pixels.ToArray();
        }
        finally
        {
            if (original is not 0 and not -1)
                SelectObject(dc, original);
            if (bitmap != 0)
                DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    internal static bool IsPremultiplied(int pixel)
    {
        int alpha = (int)((uint)pixel >> 24);
        return (pixel & 255) <= alpha && ((pixel >> 8) & 255) <= alpha && ((pixel >> 16) & 255) <= alpha;
    }

    // Premultiplied source-over. Channels cannot carry into each other.
    internal static int Over(int top, int bottom)
    {
        uint alpha = (uint)top >> 24;
        return alpha == 255 || bottom == 0 ? top :
            top == 0 ? bottom : (int)((uint)top + (uint)ScalePixel(bottom, (byte)(255 - alpha)));
    }

    internal static int ScalePixel(int pixel, byte opacity)
    {
        uint value = (uint)pixel;
        uint a = opacity;
        uint blue = ((value & 255) * a + 127) / 255;
        uint green = (((value >> 8) & 255) * a + 127) / 255;
        uint red = (((value >> 16) & 255) * a + 127) / 255;
        uint alpha = ((value >> 24) * a + 127) / 255;
        return (int)(blue | green << 8 | red << 16 | alpha << 24);
    }

    // Both in units of 2^-24. A fraction of at least 1 - rounding goes up. All
    // channels share it, so a color never exceeds its alpha.
    internal static int ScalePixel(int pixel, uint scale, uint rounding)
    {
        uint value = (uint)pixel;
        uint blue = ((value & 255) * scale + rounding) >> 24;
        uint green = (((value >> 8) & 255) * scale + rounding) >> 24;
        uint red = (((value >> 16) & 255) * scale + rounding) >> 24;
        uint alpha = ((value >> 24) * scale + rounding) >> 24;
        return (int)(blue | green << 8 | red << 16 | alpha << 24);
    }

    // Interleaved gradient noise: an even, fine pattern that depends only on
    // the position, so a still picture never shimmers.
    internal static uint Dither(int x, int y)
    {
        const uint across = (uint)(0.06711056 * 4294967296), down = (uint)(0.00583715 * 4294967296);
        const ulong spread = (ulong)(52.9829189 * 16777216);
        uint phase = (uint)x * across + (uint)y * down;
        return (uint)(phase * spread >> 24) >> 8;
    }

    [DllImport("gdi32.dll")] private static extern int GetObjectW(nint handle, int bytes, out NativeBitmap value);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, uint first, uint lines,
        [Out] int[] pixels, ref BitmapInfo info, uint usage);
    [DllImport("gdi32.dll")] internal static extern nint CreateDIBSection(nint dc, in BitmapInfo info, uint usage,
        out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
