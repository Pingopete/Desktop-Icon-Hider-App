namespace DesktopIconHider;

// What the bar looks like right now, from calls that never wait for Explorer.
internal readonly record struct BarStatus(Rectangle Bounds, int ExtendedStyle, byte? Alpha, bool InFront)
{
    internal bool Layered => (ExtendedStyle & Native.WsExLayered) != 0;
}

internal interface ITaskbarStrip : IDisposable
{
    bool HasArtwork { get; }
    void Warm(long now, bool nativeIsOpaque, bool refreshWhileDimmed);
    // The look of Windows changed. The picture stays until there is a new one.
    void Renew() { }
    // Keeps the picture equal to what Explorer paints. Call it on every frame while the bar is lit.
    void Follow(long now, bool pointerOnBar) { }
    // One opacity from 0 to 255 for every column, or one for the whole bar.
    // True only if the artwork is verifiably what the user sees of the bar, in this call.
    // Otherwise it stays as it was, and the caller decides when to hide it.
    bool Present(ReadOnlySpan<float> opacity, long now);
    // For the log only: why Present last returned false.
    string Refusal => "";
    void Hide();
}

internal interface ITaskbarGradient : IDisposable
{
    bool Ready { get; }
    // Null hides the layers. False means they cannot be shown now.
    bool Update(TaskbarFadeMap? frame);
    void Hide();
}

// One correction, then a growing pause. A condition that stays good for a second starts over.
internal struct Retry
{
    private static readonly int[] Delays = [50, 100, 250, 500, 1000];
    private long next, last;
    private int count;
    // Zero while the condition is good.
    internal long Since { get; private set; }
    internal readonly int Attempts => count;
    internal bool Due(long now)
    {
        if (Since == 0) Since = now;
        if (now < next) return false;
        next = now + Delays[Math.Min(count++, Delays.Length - 1)];
        last = now;
        return true;
    }
    internal void Good(long now)
    {
        Since = 0;
        if (now - last > 1000) { count = 0; next = 0; }
    }
}
