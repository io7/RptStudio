using System;

namespace RptStudio.VisualStudio;

// Pointer distances are WPF device-independent pixels. Native report positions are twips.
internal sealed class CanvasMove
{
    internal const double TwipsPerDip = 15;
    private readonly int left, top, minLeft, minTop, maxLeft, maxTop;
    private readonly bool horizontalOnly;

    public CanvasMove(int left, int top, int width, int height, double pageWidth, double bandHeight, bool horizontalOnly,
        (int X, int Y)? endpoint = null)
    {
        Left = this.left = left;
        Top = this.top = top;
        maxLeft = Math.Max(left, Math.Min(ushort.MaxValue, (int)(pageWidth * TwipsPerDip) - width));
        maxTop = Math.Max(top, Math.Min(ushort.MaxValue, (int)(bandHeight * TwipsPerDip) - height));
        if (endpoint is { } end)
        {
            minLeft = Math.Max(0, left - end.X);
            minTop = Math.Max(0, top - end.Y);
            maxLeft = Math.Min(maxLeft, left + ushort.MaxValue - end.X);
            maxTop = Math.Min(maxTop, top + ushort.MaxValue - end.Y);
        }
        this.horizontalOnly = horizontalOnly;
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

    private static int MoveAxis(int origin, double delta, int minimum, int maximum) =>
        (int)Math.Max(minimum, Math.Min(maximum, origin + Math.Round(delta * TwipsPerDip, MidpointRounding.AwayFromZero)));
}
