namespace DesktopIconHider;

internal sealed class TrayStatus
{
    private const string Initial = "Looking for desktop icons";
    private const int SettleMilliseconds = 700;
    private string current = Initial;
    private string? candidate;
    private long candidateSince;

    internal bool Observe(string next, long time, bool immediate = false)
    {
        if (current == next)
        {
            candidate = null;
            return false;
        }

        if (!immediate && current != Initial)
        {
            if (next != candidate)
            {
                candidate = next;
                candidateSince = time;
                return false;
            }
            if (time - candidateSince < SettleMilliseconds)
                return false;
        }

        current = next;
        candidate = null;
        return true;
    }
}
