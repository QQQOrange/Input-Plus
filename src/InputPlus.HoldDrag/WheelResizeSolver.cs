namespace InputPlus.HoldDrag;

/// <summary>
/// Pure solver for wheel-driven resizing during a drag.  One wheel notch is a
/// delta of 120 (the operating system's public wheel step); the size grows or
/// shrinks by <see cref="DragTuning.ResizeRate"/> percent per notch using an
/// exponential factor so a notch up followed by a notch down is the identity.
/// Only the axes named by the resize edges change; anchored edges stay put.
/// </summary>
public static class WheelResizeSolver
{
    public const int WheelDelta = 120;

    public static double Notches(int wheelDelta) => wheelDelta / (double)WheelDelta;

    public static Rect Resize(Rect current, ResizeEdges edges, int wheelDelta, DragTuning? tuning = null, int? ratePercent = null)
    {
        DragTuning t = (tuning ?? DragTuning.Default).Normalize();
        double notches = Notches(wheelDelta);
        if (notches == 0.0 || double.IsNaN(notches)) return current;

        ResizeEdges active = edges == ResizeEdges.None ? ResizeEdges.Right | ResizeEdges.Bottom : edges;
        int rate = Math.Clamp(ratePercent ?? t.ResizeRate, 1, 32);
        double factor = Math.Pow(1.0 + rate / 100.0, notches);

        double left = current.Left;
        double top = current.Top;
        double right = current.Right;
        double bottom = current.Bottom;

        if ((active & (ResizeEdges.Left | ResizeEdges.Right)) != 0)
        {
            double width = Math.Max(t.MinWindowWidth, Math.Round(current.Width * factor, MidpointRounding.AwayFromZero));
            if ((active & ResizeEdges.Left) != 0 && (active & ResizeEdges.Right) != 0)
            {
                // Centre-band four-way resize: scale symmetrically around the
                // window centre so both opposite edges move by the same amount.
                double centerX = (left + right) * 0.5;
                left = centerX - width * 0.5;
                right = centerX + width * 0.5;
            }
            else if ((active & ResizeEdges.Left) != 0)
            {
                left = right - width;
            }
            else
            {
                right = left + width;
            }
        }
        if ((active & (ResizeEdges.Top | ResizeEdges.Bottom)) != 0)
        {
            double height = Math.Max(t.MinWindowHeight, Math.Round(current.Height * factor, MidpointRounding.AwayFromZero));
            if ((active & ResizeEdges.Top) != 0 && (active & ResizeEdges.Bottom) != 0)
            {
                double centerY = (top + bottom) * 0.5;
                top = centerY - height * 0.5;
                bottom = centerY + height * 0.5;
            }
            else if ((active & ResizeEdges.Top) != 0)
            {
                top = bottom - height;
            }
            else
            {
                bottom = top + height;
            }
        }
        return Rect.FromEdges(left, top, right, bottom);
    }
}
