namespace DesktopIconHider;

// One brightness sample per column in Follow cursor mode, or one for the
// entire bar. The taskbar is a strip, so distance inside it is zero.
internal sealed class TaskbarFadeMap
{
    private readonly IdleFade idle = new();
    private byte[] row = [];
    private double[] history = [];
    private double[] smoothed = [];
    private byte[] visible = [];
    private byte[] cover = [];
    private FadeRadius cachedRadius;
    private int cachedY = -1;
    private int lastX = int.MinValue;
    private byte lastStrength;
    private int lastTail;
    private int lastSmoothing;
    private long lastAt;
    private bool releasing;
    private bool valid;

    internal byte Peak { get; private set; }
    internal int Revision { get; private set; }
    internal ReadOnlySpan<byte> Covers => cover;
    internal ReadOnlySpan<byte> Brightness => visible;

    internal void Reset()
    {
        idle.Reset();
        Array.Clear(history);
        Array.Clear(smoothed);
        Peak = 0;
        valid = releasing = false;
    }

    internal void Sample(Rectangle dock, Point? pointer, FadeRadius radius, bool local, int tail, int idleTime, long now,
        int smoothing = 0)
    {
        int length = local ? dock.Width : 1;
        if (length != visible.Length)
        {
            row = new byte[length];
            visible = new byte[length];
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
        if (!rebuild && valid && !releasing && x == lastX && strength == lastStrength && lastTail == tail && lastSmoothing == smoothing)
            return;
        if (rebuild)
        {
            cachedY = y;
            cachedRadius = radius;
            if (y == int.MaxValue)
                Array.Clear(row);
            else
                for (int dx = 0; dx < length; dx++)
                    row[dx] = (byte)(255 - radius.CoverAtDistance(Math.Sqrt((double)dx * dx + (double)y * y)));
        }

        byte peak = 0;
        releasing = false;
        double maximumChange = FadeSmoothing.MaximumChange(smoothing, elapsed);
        for (int i = 0; i < length; i++)
        {
            byte target = FadeRadius.WithStrength(row[Math.Abs(i - x)], strength);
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
            peak = Math.Max(peak, shown);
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
        lastStrength = strength;
        lastTail = tail;
        lastSmoothing = smoothing;
        lastX = x;
        valid = true;
    }
}
