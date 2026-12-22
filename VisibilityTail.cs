namespace DesktopIconHider;

internal sealed class VisibilityTail
{
    private readonly Dictionary<Rectangle, (double Brightness, long At)> history = [];
    private long unchangedAt;
    internal bool HasHistory => history.Count != 0;

    internal byte Sample(Rectangle icon, byte brightness, int duration, long now, bool allowTail = true)
    {
        if (duration <= 0)
        {
            history.Remove(icon);
            return brightness;
        }

        double shown = allowTail ? Project(icon, brightness, duration, now) : brightness;
        byte visible = (byte)Math.Round(shown);
        if (visible != 0)
            history[icon] = (shown, now);
        else
            history.Remove(icon);
        return visible;
    }

    internal double Project(Rectangle icon, byte brightness, int duration, long now)
    {
        if (duration <= 0 || !history.TryGetValue(icon, out var prior))
            return brightness;

        return Release(prior.Brightness, brightness, now - Math.Max(prior.At, unchangedAt), duration);
    }

    internal static double Release(double previous, byte brightness, long elapsed, int duration) =>
        duration <= 0 ? brightness :
            Math.Max(brightness, previous - Math.Max(0, elapsed) * (255.0 / duration));

    internal void Remove(Rectangle icon) => history.Remove(icon);
    internal void AdvanceUnchanged(long now) => unchangedAt = now;

    internal void Clear()
    {
        history.Clear();
        unchangedAt = 0;
    }
}

