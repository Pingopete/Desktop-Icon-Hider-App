using System.Runtime.InteropServices;

namespace DesktopIconHider;

// In HDR, Windows blends in linear light and first changes the opacity of each
// pixel by its luminance: at half opacity, white ends at 31% and dark or
// saturated colors near 70%. Fading artwork would lose its whites and keep
// glowing colors. This finds the opacity that lets every pixel fade like white.
internal static class HdrBlend
{
    private const int Shades = 64, Steps = 256;
    private static readonly float[] linear = new float[256];
    // Square roots of the seen opacity, for white and for every shade.
    private static readonly float[] white = new float[256];
    private static readonly float[] seen = new float[256 * Shades];
    private static readonly float[] needed = new float[Shades * (Steps + 1)];

    private static volatile bool active;
    internal static bool? Override = null; // tests
    private static long checkedAt = -10000;
    private static int checking;

    static HdrBlend()
    {
        for (int i = 0; i < 256; i++)
        {
            double value = i / 255.0;
            linear[i] = (float)(value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4));
            white[i] = (float)Math.Sqrt(Seen(value, 1));
            for (int shade = 0; shade < Shades; shade++)
                seen[i * Shades + shade] = (float)Math.Sqrt(Seen(value, Luminance(shade)));
        }
        for (int shade = 0; shade < Shades; shade++)
        {
            double luminance = Luminance(shade);
            for (int step = 0; step <= Steps; step++)
            {
                double low = 0, high = 1, wanted = Wanted(step);
                for (int i = 0; i < 24; i++)
                {
                    double middle = (low + high) / 2;
                    if (Seen(middle, luminance) < wanted) low = middle; else high = middle;
                }
                needed[shade * (Steps + 1) + step] = (float)high;
            }
        }
    }

    // Measured on Windows 10 for every opacity and color, to within 0.2 of 255.
    // Luminance is a quarter red, half green and a quarter blue, in linear light.
    internal static double Seen(double opacity, double luminance) => opacity + opacity * (1 - opacity) *
        (0.8342 - 0.1043 * opacity - luminance * (1.5770 - 0.0234 * opacity));

    // Finer steps where the result changes fastest.
    private static double Luminance(int shade) => Math.Pow(shade / (Shades - 1.0), 2);
    private static double Wanted(int step) => Math.Pow(step / (double)Steps, 2);

    // How far white has faded at an opacity from 0 to 255, as a square root.
    internal static float Fade(float opacity)
    {
        int below = Math.Clamp((int)opacity, 0, 254);
        return white[below] + (white[below + 1] - white[below]) * (opacity - below);
    }

    // The scale, in units of 2^-24, that lets this premultiplied pixel fade that far.
    internal static uint Scale(int pixel, float fade)
    {
        int alpha = (int)((uint)pixel >> 24);
        if (alpha == 0 || fade <= 0)
            return 0;
        if (fade >= 1)
            return 1 << 24;
        return Scale(alpha, Shade(pixel, alpha), fade);
    }

    internal static int Shade(int pixel, int alpha)
    {
        float luminance = 0.25f * linear[Channel(pixel >> 16, alpha)] + 0.5f * linear[Channel(pixel >> 8, alpha)] +
            0.25f * linear[Channel(pixel, alpha)];
        return (int)(MathF.Sqrt(luminance) * (Shades - 1) + 0.5f);
    }

    internal static uint Scale(int alpha, int shade, float fade)
    {
        float position = seen[alpha * Shades + shade] * fade * Steps;
        int step = Math.Min(Steps - 1, (int)position), row = shade * (Steps + 1) + step;
        float opacityNeeded = needed[row] + (needed[row + 1] - needed[row]) * (position - step);
        return (uint)Math.Min(1 << 24, opacityNeeded * (255f / alpha) * (1 << 24));
    }

    private static int Channel(int value, int alpha) => alpha == 255 ? value & 255 : Math.Min(255, (value & 255) * 255 / alpha);

    // True while the primary display runs in HDR. Asks Windows on a worker, at most every two seconds.
    internal static bool Active
    {
        get
        {
            if (Override is { } chosen)
                return chosen;
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref checkedAt) >= 2000 && Interlocked.Exchange(ref checking, 1) == 0)
            {
                Volatile.Write(ref checkedAt, now);
                Task.Run(() =>
                {
                    try { active = PrimaryIsHdr() ?? active; }
                    finally { Volatile.Write(ref checking, 0); }
                });
            }
            return active;
        }
    }

    // Builds the tables and asks for the display's mode. Call it on a worker before the first frame.
    internal static void Prepare() => _ = Active;

    // Null if Windows did not answer.
    internal static unsafe bool? PrimaryIsHdr()
    {
        const uint onlyActive = 2;
        if (GetDisplayConfigBufferSizes(onlyActive, out uint paths, out uint modes) != 0 || paths == 0)
            return null;
        var path = new Path[paths];
        var mode = new Mode[modes];
        if (QueryDisplayConfig(onlyActive, ref paths, path, ref modes, mode, 0) != 0)
            return null;
        for (int i = 0; i < paths; i++)
        {
            Path entry = path[i];
            // Without a virtual mode, the source has its own entry with the position. The primary is at 0,0.
            if (entry.SourceMode >= modes || mode[entry.SourceMode] is not { Kind: 1, X: 0, Y: 0 })
                continue;
            var color = new ColorInfo { Type = 9, Size = (uint)sizeof(ColorInfo), Adapter = entry.TargetAdapter, Id = entry.TargetId };
            return DisplayConfigGetDeviceInfo(ref color) == 0 ? (color.Value & 2) != 0 : null; // advancedColorEnabled
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, Size = 72)]
    private struct Path
    {
        internal long SourceAdapter;
        internal uint SourceId, SourceMode, SourceStatus;
        private uint adapterLow, adapterHigh; // a LUID, which only needs 4-byte alignment
        internal uint TargetId;
        internal readonly long TargetAdapter => (long)((ulong)adapterHigh << 32 | adapterLow);
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Mode
    {
        [FieldOffset(0)] internal uint Kind;
        [FieldOffset(28)] internal int X;
        [FieldOffset(32)] internal int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorInfo
    {
        internal uint Type, Size;
        internal long Adapter;
        internal uint Id, Value, Encoding, Bits;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] Path[] path, ref uint modes, [Out] Mode[] mode, nint topology);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref ColorInfo info);
}
