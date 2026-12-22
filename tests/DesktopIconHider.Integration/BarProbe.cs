#if NATIVE_TASKBAR_FADE
using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    // Reads the real taskbar as it is now, and changes nothing.
    private static void RunBarProbe(StringBuilder report)
    {
        TaskbarSnapshot bar = new NativeTaskbar().Read() ?? throw new InvalidOperationException("No taskbar.");
        nint window = bar.Window.Hwnd;
        using TaskbarPaint paint = TaskbarPaint.TryCreate(window, bar.Dock) ?? throw new InvalidOperationException("No surface.");
        for (int i = 0; i < 5; i++)
        {
            Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out _);
            Native.TryGetWindowBounds(window, out Rectangle bounds);
            var time = Stopwatch.StartNew();
            var shot = TaskbarArtwork.CaptureAsync(window, bar.Dock.Size, false, null, paint).GetAwaiter().GetResult();
            long milliseconds = time.ElapsedMilliseconds;
            int solid = shot?.Paint?.Count(pixel => (uint)pixel >> 24 == 255 && (pixel & 0x00c0c0c0) != 0) ?? 0;
            if (shot is not null)
                paint.Adopt(shot.Tile.Pixels, shot.Paint);
            // The same picture, dimmed: it must be refused.
            bool dimmed = shot?.Paint is not null && TaskbarArtwork.Undimmed(
                Array.ConvertAll(shot.Tile.Pixels, pixel => ArtworkBitmap.ScalePixel(pixel, (byte)200)), shot.Paint);
            report.AppendLine($"{(shot is not null && paint.Ready && !dimmed ? "PASS" : "FAIL")} opacity {alpha}, docked {bounds == bar.Dock}: picture {shot is not null} in {milliseconds} ms, {solid} solid pixels, can be followed {paint.Ready}, dimmed copy accepted {dimmed}");
            Thread.Sleep(200);
        }
    }
}
#endif
