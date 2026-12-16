namespace InputPlus.HoldDrag;

/// <summary>
/// Translucency applied while a window is being dragged.  The tuning value 255
/// is the "leave opacity unchanged" sentinel; any lower value is the dragged
/// alpha (0 fully transparent, 255 opaque).
/// </summary>
public readonly record struct Translucency
{
    public const int OpaqueAlpha = 255;

    public int AlphaDuringDrag { get; init; }

    public static Translucency Opaque { get; } = new() { AlphaDuringDrag = OpaqueAlpha };

    public bool IsOpaque => AlphaDuringDrag >= OpaqueAlpha;

    public bool Dims => AlphaDuringDrag >= 0 && AlphaDuringDrag < OpaqueAlpha;

    public double Opacity => Math.Clamp(AlphaDuringDrag, 0, OpaqueAlpha) / (double)OpaqueAlpha;

    public static Translucency FromAlpha(int alpha) =>
        new() { AlphaDuringDrag = Math.Clamp(alpha, 0, OpaqueAlpha) };

    /// <summary>Alpha to show for a window whose current alpha is <paramref name="currentAlpha"/>.</summary>
    public int ApplyTo(int currentAlpha) => Dims ? AlphaDuringDrag : currentAlpha;
}

/// <summary>
/// Remembers each window's alpha the first time a drag dims it, so releasing or
/// cancelling restores the original value exactly once.  Keyed by window id and
/// independent of the layout layers.
/// </summary>
public sealed class OpacityLedger
{
    private readonly Dictionary<long, int> _saved = new();

    public int ActiveCount => _saved.Count;

    public int Begin(long windowId, int currentAlpha, Translucency translucency)
    {
        if (!_saved.ContainsKey(windowId))
        {
            _saved[windowId] = currentAlpha;
        }
        return translucency.ApplyTo(currentAlpha);
    }

    public bool IsActive(long windowId) => _saved.ContainsKey(windowId);

    public bool TryEnd(long windowId, out int restoredAlpha) => _saved.Remove(windowId, out restoredAlpha);

    public void Clear() => _saved.Clear();
}
