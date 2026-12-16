namespace InputPlus.Wheelflow;

/// <summary>
/// Per-segment integer pixel emitter driven by a continuous target cumulative
/// displacement.  Integrates target increments, rounds with first-order error
/// diffusion and guarantees: (1) the first emitted frame of every segment moves
/// at least one pixel in the target direction, (2) the cumulative emitted pixels
/// never step backwards inside a segment, (3) Finish() lands exactly on
/// round(total pixels).
/// </summary>
public sealed class Quantizer
{
    private double _accumulator;
    private double _previousTarget;
    private double _totalPixels;
    private int _emittedTotal;
    private int _direction;
    private bool _firstFramePending;

    public int EmittedTotal => _emittedTotal;

    public double Accumulator => _accumulator;

    public int Direction => _direction;

    public bool IsSegmentActive => _direction != 0;

    public double TotalPixels => _totalPixels;

    public void Begin(double totalPixels)
    {
        if (double.IsNaN(totalPixels))
        {
            throw new ArgumentOutOfRangeException(nameof(totalPixels));
        }
        _totalPixels = totalPixels;
        _accumulator = 0.0;
        _previousTarget = 0.0;
        _emittedTotal = 0;
        _direction = Math.Sign(totalPixels);
        _firstFramePending = _direction != 0;
    }

    /// <summary>Feed the target cumulative displacement and return newly emitted pixels.</summary>
    public int Step(double targetCumulativePixels)
    {
        if (_direction == 0) return 0;
        double delta = targetCumulativePixels - _previousTarget;
        _previousTarget = targetCumulativePixels;
        if (_direction > 0 && delta < 0.0) delta = 0.0;
        if (_direction < 0 && delta > 0.0) delta = 0.0;
        _accumulator += delta;

        int emit;
        if (_firstFramePending)
        {
            _firstFramePending = false;
            emit = _direction;
        }
        else
        {
            emit = (int)Math.Round(_accumulator, MidpointRounding.AwayFromZero);
            if (_direction > 0 && emit < 0) emit = 0;
            if (_direction < 0 && emit > 0) emit = 0;
        }
        _accumulator -= emit;
        _emittedTotal += emit;
        return emit;
    }

    /// <summary>
    /// Add same-direction displacement to an already running segment (a new wheel
    /// notch arriving while the previous pulse is still animating).  Opposite-sign
    /// displacement must start a fresh segment via Begin() so the intra-segment
    /// monotonicity guarantee stays intact.
    /// </summary>
    public void ExtendTotal(double additionalPixels)
    {
        if (double.IsNaN(additionalPixels))
        {
            throw new ArgumentOutOfRangeException(nameof(additionalPixels));
        }
        if (additionalPixels == 0.0) return;
        int sign = Math.Sign(additionalPixels);
        if (_direction == 0)
        {
            throw new InvalidOperationException("segment has not been begun");
        }
        if (sign != _direction)
        {
            throw new ArgumentOutOfRangeException(nameof(additionalPixels), "opposite-sign displacement requires a new segment");
        }
        _totalPixels += additionalPixels;
    }

    /// <summary>Emit whatever remains so the segment lands on round(total).</summary>
    public int Finish() => Finish(_totalPixels);

    /// <summary>Finish against an explicit segment total (superposition may have grown it).</summary>
    public int Finish(double totalPixels)
    {
        if (_direction == 0) return 0;
        if (double.IsNaN(totalPixels)) throw new ArgumentOutOfRangeException(nameof(totalPixels));
        _totalPixels = totalPixels;
        int target = (int)Math.Round(_totalPixels, MidpointRounding.AwayFromZero);
        int remaining = target - _emittedTotal;
        if (_direction > 0 && remaining < 0) remaining = 0;
        if (_direction < 0 && remaining > 0) remaining = 0;
        _emittedTotal += remaining;
        _accumulator -= remaining;
        return remaining;
    }

    public void Reset()
    {
        _accumulator = 0.0;
        _previousTarget = 0.0;
        _totalPixels = 0.0;
        _emittedTotal = 0;
        _direction = 0;
        _firstFramePending = false;
    }
}
