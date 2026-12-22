namespace DesktopIconHider;

internal static class FadeSmoothing
{
    internal static double MaximumChange(int duration, long elapsed) =>
        duration <= 0 ? 255 : Math.Clamp(elapsed / (double)duration, 0, 1) * 255;

    // A full opacity change takes the chosen duration, in either direction.
    // Small changes settle proportionally faster and never overshoot.
    internal static double Step(double level, byte target, double maximumChange) =>
        Math.Clamp(target, level - maximumChange, level + maximumChange);
}
