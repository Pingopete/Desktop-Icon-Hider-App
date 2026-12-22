namespace DesktopIconHider;

// One brightness sample per column in Follow cursor mode, or one for the
// entire bar. The taskbar is a strip, so distance inside it is zero.
internal sealed class TaskbarFadeMap
{
    private readonly IdleFade idle = new();
    private byte[] row = [];
    private double[] exactRow = [];
    private double[] history = [];
    private double[] smoothed = [];
    private byte[] visible = [];
    private float[] levels = [];
    private byte[] cover = [];
    private FadeRadius cachedRadius;
    private int cachedY = -1;
    private int lastX = int.MinValue;
    private byte lastStrength;
    private byte lastFloor;
    private int lastTail;
    private int lastSmoothing;
    private long lastAt;
    private bool releasing;
    private bool valid;

    internal byte Peak { get; private set; }
    // Every column has the same brightness, so Windows can show the bar itself.
    internal bool Uniform { get; private set; } = true;
    internal int Revision { get; private set; }
    internal ReadOnlySpan<byte> Covers => cover;
    internal ReadOnlySpan<byte> Brightness => visible;
    // Brightness before rounding, for the cached strip, which dithers it.
    internal ReadOnlySpan<float> Levels => levels;

    internal void Reset()
    {
        idle.Reset();
        Array.Clear(history);
        Array.Clear(smoothed);
        Array.Clear(levels);
        Peak = 0;
        Uniform = true;
        valid = releasing = false;
    }

    // The bar was on the screen at one brightness. Fade on from that.
    internal void ContinueFrom(byte level)
    {
        for (int i = 0; i < smoothed.Length; i++)
            if (level - smoothed[i] > 0.5) // less is only rounding, and must not stop a slow fade
            {
                smoothed[i] = levels[i] = level;
                releasing = true;
            }
    }

    // The floor lights the whole bar at least this much.
    internal void Sample(Rectangle dock, Point? pointer, FadeRadius radius, bool local, int tail, int idleTime, long now,
        int smoothing = 0, byte floor = 0)
    {
        int length = local ? dock.Width : 1;
        if (length != visible.Length)
        {
            row = new byte[length];
            exactRow = new double[length];
            visible = new byte[length];
            levels = new float[length];
            cover = new byte[length];
            history = new double[length];
            smoothed = new double[length];
            cachedY = -1;
            Reset();
        }
        bool inside = pointer is Point p && p.X >= dock.Left && p.X < dock.Right && p.Y < dock.Bottom;
        byte strength = idle.Sample(inside ? pointer : null, idleTime, now);
        int y = inside ? Math.Max(0, dock.Top - pointer!.Value.Y) : int.MaxValue;
        int x = local && inside && y < radius.Outer ? pointer!.Value.X - dock.Left : 0;
        if (y >= radius.Outer)
            y = int.MaxValue;

        // Reuse the distance curve for horizontal movement. A stationary
        // profile needs no new work unless a tail or idle fade is progressing.
        bool rebuild = y != cachedY || radius != cachedRadius;
        long elapsed = valid ? now - lastAt : 0;
        lastAt = now;
        if (!rebuild && valid && !releasing && x == lastX && strength == lastStrength &&
            lastTail == tail && lastSmoothing == smoothing && lastFloor == floor)
            return;
        if (rebuild)
        {
            cachedY = y;
            cachedRadius = radius;
            if (y == int.MaxValue)
            {
                Array.Clear(row);
                Array.Clear(exactRow);
            }
            else
                for (int dx = 0; dx < length; dx++)
                {
                    double distance = Math.Sqrt((double)dx * dx + (double)y * y);
                    row[dx] = (byte)(255 - radius.CoverAtDistance(distance));
                    exactRow[dx] = 255 - radius.ExactCover(distance);
                }
        }

        byte peak = 0, low = 255;
        releasing = false;
        double maximumChange = FadeSmoothing.MaximumChange(smoothing, elapsed);
        for (int i = 0; i < length; i++)
        {
            int distance = Math.Abs(i - x);
            byte target = Math.Max(floor, FadeRadius.WithStrength(row[distance], strength));
            double level = strength == 255 && valid
                ? VisibilityTail.Release(history[i], target, elapsed, tail) : target;
            byte withTail = (byte)Math.Round(level);
            history[i] = tail == 0 || withTail == 0 ? 0 : level;
            releasing |= history[i] > target;
            double output = FadeSmoothing.Step(smoothed[i], withTail, maximumChange);
            smoothed[i] = output;
            releasing |= output != withTail;
            byte shown = (byte)Math.Round(output);
            visible[i] = shown;
            // The same steps without rounding. A correction of the rounded value would leave edges while it changes.
            float exact = (float)(history[i] > target ? level : Math.Max(floor, exactRow[distance] * strength / 255));
            levels[i] = (float)Math.Clamp(exact, levels[i] - maximumChange, levels[i] + maximumChange);
            releasing |= levels[i] != exact;
            peak = Math.Max(peak, shown);
            low = Math.Min(low, shown);
        }

        // Explorer supplies the brightest column. Divide it out so the
        // wallpaper covers apply the remaining attenuation exactly once.
        bool changed = !valid;
        if (local && peak != 0)
        {
            for (int i = 0; i < length; i++)
            {
                byte opacity = (byte)(255 - (visible[i] * 255 + peak / 2) / peak);
                changed |= cover[i] != opacity;
                cover[i] = opacity;
            }
        }
        if (changed)
            Revision++;
        Peak = peak;
        Uniform = low == peak;
        lastStrength = strength;
        lastFloor = floor;
        lastTail = tail;
        lastSmoothing = smoothing;
        lastX = x;
        valid = true;
    }
}
