using System;

namespace RptStudio.VisualStudio;

// Pointer distances are WPF device-independent pixels. Native report positions are twips.
internal sealed class CanvasMove
{
    internal const double TwipsPerDip = 15, NudgeDip = 1, LargeNudgeDip = 10;
    private readonly int left, top, minLeft, minTop, maxLeft, maxTop;
    private readonly bool horizontalOnly;

    public CanvasMove(int left, int top, int width, int height, double pageWidth, double bandHeight, bool horizontalOnly,
        (long X, long Y, int MaxX, int MaxY)? endpoint = null)
    {
        Left = this.left = left;
        Top = this.top = top;
        maxLeft = MaximumOrigin(left, width, pageWidth, endpoint.HasValue);
        maxTop = MaximumOrigin(top, height, bandHeight, endpoint.HasValue);
        if (endpoint is { } end)
        {
            minLeft = (int)Math.Max(0, left - end.X);
            minTop = (int)Math.Max(0, top - end.Y);
            maxLeft = (int)Math.Min(maxLeft, (long)left + end.MaxX - end.X);
            maxTop = (int)Math.Min(maxTop, (long)top + end.MaxY - end.Y);
        }
        this.horizontalOnly = horizontalOnly;
    }

    private static int MaximumOrigin(int origin, int size, double available, bool drawing)
    {
        int limit = (int)(available * TwipsPerDip);
        // A drawing wider than the paper can still move as long as its origin stays on the page.
        int last = drawing && size > limit ? limit - 1 : limit - size;
        return Math.Max(origin, Math.Min(short.MaxValue, last));
    }

    public int Left { get; private set; }
    public int Top { get; private set; }
    public bool Started { get; private set; }

    public void Track(double dx, double dy, double thresholdX, double thresholdY)
    {
        if (horizontalOnly) dy = 0;
        if (!Started && Math.Abs(dx) < thresholdX && Math.Abs(dy) < thresholdY) return;
        Started = true;
        Left = MoveAxis(left, dx, minLeft, maxLeft);
        Top = MoveAxis(top, dy, minTop, maxTop);
    }

    public void Nudge(int horizontal, int vertical, bool large = false)
    {
        double step = large ? LargeNudgeDip : NudgeDip;
        Track(horizontal * step, vertical * step, 0, 0);
    }

    private static int MoveAxis(int origin, double delta, int minimum, int maximum) =>
        (int)Math.Max(minimum, Math.Min(maximum, origin + Math.Round(delta * TwipsPerDip, MidpointRounding.AwayFromZero)));
}
