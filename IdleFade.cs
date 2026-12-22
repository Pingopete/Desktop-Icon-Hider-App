namespace DesktopIconHider;

internal sealed class IdleFade
{
    internal const int DelayMilliseconds = 2000;
    private Point? lastPosition;
    private long lastMotion;

    internal byte Sample(Point? position, int duration, long now)
    {
        if (duration <= 0 || position is null || position != lastPosition)
        {
            lastPosition = duration > 0 ? position : null;
            lastMotion = now;
            return 255;
        }

        return Strength(now - lastMotion, duration);
    }

    internal static byte Strength(long resting, int duration)
    {
        if (duration <= 0)
            return 255;
        double progress = Math.Clamp((resting - DelayMilliseconds) / (double)duration, 0, 1);
        return (byte)Math.Round(255 * (1 - progress * progress * (3 - 2 * progress)));
    }

    internal void Reset() => lastPosition = null;
}
