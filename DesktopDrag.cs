namespace DesktopIconHider;

internal sealed class DesktopDrag
{
    private bool? previousDown;
    private Point? origin;
    private bool dragging;

    internal Point? Origin => origin;
    internal bool Sample(bool primaryDown, Point? pointer, bool canStart, Size threshold)
    {
        if (!primaryDown)
        {
            previousDown = false;
            origin = null;
            dragging = false;
            return false;
        }

        if (previousDown == false && canStart)
            origin = pointer;
        previousDown = true;

        if (!dragging && origin is Point start && pointer is Point current)
        {
            dragging = Math.Abs(current.X - start.X) >= Math.Max(1, threshold.Width) ||
                Math.Abs(current.Y - start.Y) >= Math.Max(1, threshold.Height);
        }
        return dragging;
    }

    internal void Reset()
    {
        previousDown = null;
        origin = null;
        dragging = false;
    }
}

