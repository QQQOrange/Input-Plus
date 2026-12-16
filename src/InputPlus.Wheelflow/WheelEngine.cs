namespace InputPlus.Wheelflow;

public readonly record struct WheelFrameDelta(int Vertical, int Horizontal)
{
    public bool HasMotion => Vertical != 0 || Horizontal != 0;

    public int this[WheelAxis axis] => axis == WheelAxis.Horizontal ? Horizontal : Vertical;

    public static WheelFrameDelta Add(WheelFrameDelta a, int vertical, int horizontal)
        => new(a.Vertical + vertical, a.Horizontal + horizontal);
}

public sealed record WheelProcessResult
{
    public required WheelRouteDecision Decision { get; init; }

    /// <summary>Pixels settled synchronously by this call (axis switch, direction flip or disable).</summary>
    public WheelFrameDelta Settled { get; init; }

    public bool Accepted => Decision.Accepted;
}

/// <summary>
/// Orchestration facade for smooth scrolling: routes each wheel event, appends
/// the accepted pixel impulse to the per-axis superposition, advances frames on
/// demand and guarantees that a remainder is flushed synchronously when the
/// active axis changes, the direction reverses inside a segment, the feature is
/// switched off, or the host tears the session down.  The engine is deterministic:
/// time only enters through the microsecond timestamps passed to Process/Advance.
/// </summary>
public sealed class WheelEngine
{
    private sealed class Lane
    {
        public Lane(WheelTuning tuning) => Trajectory = new ImpulseTrajectory(tuning);

        public ImpulseTrajectory Trajectory { get; }
        public Quantizer Quantizer { get; } = new();
        public bool Begun;
        public int Direction;
        public double Baseline;
        public long LastPushUs;
    }

    private readonly Lane _verticalLane;
    private readonly Lane _horizontalLane;
    private long _frameClockUs;

    public WheelEngine(WheelTuning? tuning = null, WheelRoutingTable? table = null, WheelRouter? router = null, WheelDiagnostics? diagnostics = null)
    {
        Tuning = (tuning ?? WheelTuning.Default).Normalize();
        Table = table;
        Router = router ?? new WheelRouter();
        Diagnostics = diagnostics ?? new WheelDiagnostics();
        _verticalLane = new Lane(Tuning);
        _horizontalLane = new Lane(Tuning);
    }

    public WheelTuning Tuning { get; private set; }

    public WheelRoutingTable? Table { get; }

    public WheelRouter Router { get; }

    public WheelDiagnostics Diagnostics { get; }

    public int RefreshHz { get; set; } = FramePacer.DefaultRefreshHz;

    public bool IsAnimating => _verticalLane.Begun || _horizontalLane.Begun;

    public long FrameTimeUs => _frameClockUs;

    /// <summary>Replace the tuning at runtime; ongoing impulses keep their captured kernel.</summary>
    public void UpdateTuning(WheelTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        Tuning = tuning.Normalize();
        _verticalLane.Trajectory.Configure(Tuning);
        _horizontalLane.Trajectory.Configure(Tuning);
    }

    public WheelProcessResult Process(WheelInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        WheelRouteDecision decision = Router.Route(input, Tuning, Table);
        Diagnostics.Record(decision);

        if (!decision.Accepted)
        {
            if (decision.Reject is WheelReject.Disabled or WheelReject.DisabledForApplication)
            {
                WheelFrameDelta flushed = FlushAllInternal("disabled");
                return new WheelProcessResult { Decision = decision, Settled = flushed };
            }
            return new WheelProcessResult { Decision = decision };
        }

        WheelFrameDelta settled = default;
        WheelAxis axis = decision.Axis;
        Lane target = LaneOf(axis);

        // Switching axis settles the other lane's remainder immediately.
        Lane other = axis == WheelAxis.Vertical ? _horizontalLane : _verticalLane;
        if (other.Begun && other.Trajectory.ActiveCount > 0)
        {
            int remainder = FlushLane(other, OppositeOf(axis), "axis_switch");
            settled = axis == WheelAxis.Vertical
                ? new WheelFrameDelta(settled.Vertical, remainder)
                : new WheelFrameDelta(remainder, settled.Horizontal);
        }

        int sign = Math.Sign(decision.Pixels);
        if (target.Begun && sign != 0 && sign != target.Direction)
        {
            int remainder = FlushLane(target, axis, "direction_flip");
            settled = axis == WheelAxis.Vertical
                ? settled with { Vertical = settled.Vertical + remainder }
                : settled with { Horizontal = settled.Horizontal + remainder };
        }

        double before = target.Trajectory.FinalDisplacement;
        target.Trajectory.Push(decision.Pixels, input.AtUs, decision.Tuning);
        target.LastPushUs = input.AtUs;
        if (!target.Begun)
        {
            target.Begun = true;
            target.Baseline = before;
            target.Direction = sign;
            target.Quantizer.Begin(decision.Pixels);
        }
        else
        {
            target.Quantizer.ExtendTotal(decision.Pixels);
        }

        return new WheelProcessResult { Decision = decision, Settled = settled };
    }

    /// <summary>Advance both lanes to the given instant and return this frame's pixel deltas.</summary>
    public WheelFrameDelta Advance(long atUs)
    {
        if (atUs < _frameClockUs)
        {
            throw new ArgumentOutOfRangeException(nameof(atUs), "frame time must not move backwards");
        }
        int vertical = AdvanceLane(_verticalLane, atUs);
        int horizontal = AdvanceLane(_horizontalLane, atUs);
        _frameClockUs = atUs;
        Diagnostics.RecordFrame(vertical, horizontal);
        return new WheelFrameDelta(vertical, horizontal);
    }

    /// <summary>Flush the remainder of one axis (axis change, feature toggle, session end).</summary>
    public int Flush(WheelAxis axis) => FlushLane(LaneOf(axis), axis, "flush");

    /// <summary>Flush both axes; used when smooth scrolling is switched off or the session exits.</summary>
    public WheelFrameDelta FlushAll() => FlushAllInternal("flush");

    public void Reset()
    {
        _verticalLane.Trajectory.Reset();
        _verticalLane.Quantizer.Reset();
        _verticalLane.Begun = false;
        _verticalLane.Direction = 0;
        _verticalLane.Baseline = 0;
        _horizontalLane.Trajectory.Reset();
        _horizontalLane.Quantizer.Reset();
        _horizontalLane.Begun = false;
        _horizontalLane.Direction = 0;
        _horizontalLane.Baseline = 0;
        _frameClockUs = 0;
        Router.ResetHistory();
    }

    private WheelFrameDelta FlushAllInternal(string reason)
    {
        int vertical = FlushLane(_verticalLane, WheelAxis.Vertical, reason);
        int horizontal = FlushLane(_horizontalLane, WheelAxis.Horizontal, reason);
        return new WheelFrameDelta(vertical, horizontal);
    }

    private int AdvanceLane(Lane lane, long atUs)
    {
        if (!lane.Begun) return 0;
        int emitted = NumericIntegrator.Advance(lane.Trajectory, lane.Quantizer, _frameClockUs, atUs, RefreshHz, lane.Baseline);
        long supportEnd = lane.LastPushUs + lane.Trajectory.SupportUs;
        if (atUs >= supportEnd && lane.Trajectory.ActiveCount == 0)
        {
            double target = lane.Trajectory.FinalDisplacement - lane.Baseline;
            emitted += lane.Quantizer.Finish(target);
            Retire(lane);
        }
        return emitted;
    }

    private int FlushLane(Lane lane, WheelAxis axis, string reason)
    {
        if (!lane.Begun) return 0;
        double target = lane.Trajectory.FinalDisplacement - lane.Baseline;
        int remainder = lane.Quantizer.Finish(target);
        lane.Trajectory.Flush();
        Retire(lane);
        Diagnostics.RecordSettlement(axis, remainder, reason);
        return remainder;
    }

    private static void Retire(Lane lane)
    {
        lane.Trajectory.Reset();
        lane.Quantizer.Reset();
        lane.Begun = false;
        lane.Direction = 0;
        lane.Baseline = 0;
        lane.LastPushUs = 0;
    }

    private Lane LaneOf(WheelAxis axis) => axis == WheelAxis.Horizontal ? _horizontalLane : _verticalLane;

    private static WheelAxis OppositeOf(WheelAxis axis) => axis == WheelAxis.Horizontal ? WheelAxis.Vertical : WheelAxis.Horizontal;
}
