namespace InputPlus.Wheelflow;

/// <summary>
/// Display-refresh pacing helpers.  The pacer maps arbitrary arrival times onto
/// the display's vblank grid; the integrator subdivides frame intervals so a
/// dropped frame is evaluated with refresh/2 sub-steps instead of one coarse jump.
/// </summary>
public static class FramePacer
{
    public const int DefaultRefreshHz = 60;

    public static long PeriodUs(int refreshHz)
    {
        int hz = refreshHz <= 0 ? DefaultRefreshHz : refreshHz;
        return 1_000_000L / hz;
    }

    public static long SubStepUs(int refreshHz)
    {
        long half = PeriodUs(refreshHz) / 2L;
        return half < 1 ? 1 : half;
    }

    /// <summary>First vblank-aligned deadline strictly after nowUs.</summary>
    public static long NextDeadline(long nowUs, int refreshHz)
    {
        long period = PeriodUs(refreshHz);
        long slot = Math.DivRem(nowUs, period, out _);
        return (slot + 1) * period;
    }

    public static bool DeadlineReached(long nowUs, long deadlineUs) => nowUs >= deadlineUs;
}

/// <summary>
/// Time integration of a trajectory across a frame interval.  The interval is
/// split into refresh/2 sub-steps; each sub-step samples the continuous
/// displacement and feeds the quantizer, so sub-frame progress is not lost when a
/// frame is late.  The final sample is always taken exactly at the frame end.
/// </summary>
public static class NumericIntegrator
{
    public static int Advance(
        ImpulseTrajectory trajectory,
        Quantizer quantizer,
        long fromUs,
        long toUs,
        int refreshHz = FramePacer.DefaultRefreshHz,
        double baselinePixels = 0.0)
    {
        ArgumentNullException.ThrowIfNull(trajectory);
        ArgumentNullException.ThrowIfNull(quantizer);
        if (toUs <= fromUs) return 0;
        long sub = FramePacer.SubStepUs(refreshHz);
        int emitted = 0;
        long t = fromUs + sub;
        while (t < toUs)
        {
            int step = quantizer.Step(trajectory.Sample(t) - baselinePixels);
            emitted += step;
            t += sub;
        }
        emitted += quantizer.Step(trajectory.Sample(toUs) - baselinePixels);
        return emitted;
    }

    /// <summary>
    /// Full animation segment: begin at firstUs, integrate until the trajectory
    /// support of the last impulse has elapsed, then Finish() the quantizer.
    /// Returns total emitted pixels (= round(sum of impulses)).
    /// </summary>
    public static int RunSegment(
        ImpulseTrajectory trajectory,
        Quantizer quantizer,
        long startUs,
        long endUs,
        int refreshHz = FramePacer.DefaultRefreshHz)
    {
        ArgumentNullException.ThrowIfNull(trajectory);
        ArgumentNullException.ThrowIfNull(quantizer);
        quantizer.Begin(trajectory.FinalDisplacement);
        long sub = FramePacer.SubStepUs(refreshHz);
        long t = startUs + sub;
        while (t < endUs)
        {
            quantizer.Step(trajectory.Sample(t));
            t += sub;
        }
        quantizer.Step(trajectory.Sample(endUs));
        quantizer.Finish();
        return quantizer.EmittedTotal;
    }
}
