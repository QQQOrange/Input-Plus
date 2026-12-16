using System.Runtime.CompilerServices;

namespace InputPlus.Wheelflow;

/// <summary>
/// Superposition of wheel pulses.  Each impulse contributes pixels * C((t - t_i) / support),
/// where C is the normalised truncated Gamma CDF.  Because C(1) = 1 every impulse
/// hardens to its full pixel amount once its support window has elapsed, so
/// Sample(infinity) is always the exact sum of pushed pixels: the trajectory never
/// drops displacement and holds no impulse-count cap.  Only impulses inside the
/// current support window stay active.
/// </summary>
public sealed class ImpulseTrajectory
{
    private struct Impulse
    {
        public double Pixels;
        public long AtUs;
        public double Shape;
        public double Rate;
    }

    private readonly List<Impulse> _active = new();
    private int _head;
    private long _supportUs;
    private double _settledPixels;
    private long _lastPushUs = long.MinValue;

    public ImpulseTrajectory(WheelTuning tuning)
    {
        Configure(tuning);
    }

    public long SupportUs => _supportUs;

    public int ActiveCount => _active.Count - _head;

    public double SettledPixels => _settledPixels;

    public void Configure(WheelTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        _supportUs = tuning.SupportUs;
    }

    /// <summary>
    /// Append one impulse.  Times must be non-decreasing; the kernel parameters are
    /// captured at push time so later tuning edits never rewrite an in-flight pulse.
    /// </summary>
    public void Push(double pixels, long atUs, WheelTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        if (pixels == 0.0 || double.IsNaN(pixels)) return;
        if (atUs < _lastPushUs)
        {
            throw new ArgumentOutOfRangeException(nameof(atUs), "impulse times must be non-decreasing");
        }
        _lastPushUs = atUs;
        long support = tuning.SupportUs;
        if (_supportUs != support)
        {
            Settle(atUs, _supportUs);
            _supportUs = support;
        }
        else
        {
            Settle(atUs, _supportUs);
        }
        if (_supportUs <= 0)
        {
            _settledPixels += pixels;
            return;
        }
        KernelParameters p = GammaKernelTable.Resolve(tuning.PulseScale);
        _active.Add(new Impulse { Pixels = pixels, AtUs = atUs, Shape = p.Shape, Rate = p.Rate });
    }

    /// <summary>Total displacement at the given instant (microseconds).</summary>
    public double Sample(long atUs)
    {
        Settle(atUs, _supportUs);
        double sum = _settledPixels;
        if (_supportUs <= 0) return sum;
        double support = _supportUs;
        for (int i = _head; i < _active.Count; i++)
        {
            Impulse item = _active[i];
            double u = (atUs - item.AtUs) / support;
            if (u <= 0.0) continue;
            if (u >= 1.0)
            {
                sum += item.Pixels;
                continue;
            }
            sum += item.Pixels * TruncatedGammaKernel.Cumulative(u, item.Shape, item.Rate);
        }
        return sum;
    }

    /// <summary>
    /// Settle everything immediately: move all active impulses to the settled
    /// constant and return the final total displacement.  Used when switching axis,
    /// disabling the animation, or tearing down a session.
    /// </summary>
    public double Flush()
    {
        double total = _settledPixels;
        for (int i = _head; i < _active.Count; i++) total += _active[i].Pixels;
        _settledPixels = total;
        _active.Clear();
        _head = 0;
        return total;
    }

    /// <summary>Total displacement the trajectory will reach if left alone.</summary>
    public double FinalDisplacement
    {
        get
        {
            double total = _settledPixels;
            for (int i = _head; i < _active.Count; i++) total += _active[i].Pixels;
            return total;
        }
    }

    public void Reset()
    {
        _active.Clear();
        _head = 0;
        _settledPixels = 0.0;
        _lastPushUs = long.MinValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Settle(long atUs, long support)
    {
        if (support <= 0)
        {
            if (_active.Count > _head)
            {
                for (int i = _head; i < _active.Count; i++) _settledPixels += _active[i].Pixels;
                _active.Clear();
                _head = 0;
            }
            return;
        }
        int count = _active.Count;
        while (_head < count && atUs - _active[_head].AtUs >= support)
        {
            _settledPixels += _active[_head].Pixels;
            _head++;
        }
        if (_head == count)
        {
            _active.Clear();
            _head = 0;
        }
        else if (_head >= 64)
        {
            _active.RemoveRange(0, _head);
            _head = 0;
        }
    }
}
