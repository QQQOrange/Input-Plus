namespace InputPlus.Wheelflow;

/// <summary>
/// Configuration surface for the smooth wheel animation.  The eleven property
/// names are the persisted settings contract (see ScrollOptionsWire); values
/// are always normalised through <see cref="Normalize"/> before use.
/// </summary>
public sealed record WheelTuning
{
    public bool Enabled { get; init; } = true;
    public int StepSize { get; init; } = 120;
    public int AnimationTimeMs { get; init; } = 360;
    public double PulseScale { get; init; } = 4.0;
    public bool Acceleration { get; init; } = false;
    public int AccelerationDeltaMs { get; init; } = 70;
    public int AccelerationMax { get; init; } = 7;
    public bool Horizontal { get; init; } = true;
    public bool HorizontalShift { get; init; } = true;
    public bool Reverse { get; init; } = false;
    public bool IgnoreTouchpad { get; init; } = true;

    public static WheelTuning Default { get; } = new();

    public const int StepSizeMin = 1;
    public const int StepSizeMax = 1000;
    public const int AnimationTimeMinMs = 0;
    public const int AnimationTimeMaxMs = 5000;
    public const int AccelerationDeltaMinMs = 1;
    public const int AccelerationDeltaMaxMs = 1000;
    public const int AccelerationMaxMin = 1;
    public const int AccelerationMaxMax = 100;

    public WheelTuning Normalize()
    {
        return this with
        {
            StepSize = Math.Clamp(StepSize, StepSizeMin, StepSizeMax),
            AnimationTimeMs = Math.Clamp(AnimationTimeMs, AnimationTimeMinMs, AnimationTimeMaxMs),
            PulseScale = double.IsNaN(PulseScale) ? Default.PulseScale : Math.Clamp(PulseScale, GammaKernelTable.MinScale, GammaKernelTable.MaxScale),
            AccelerationDeltaMs = Math.Clamp(AccelerationDeltaMs, AccelerationDeltaMinMs, AccelerationDeltaMaxMs),
            AccelerationMax = Math.Clamp(AccelerationMax, AccelerationMaxMin, AccelerationMaxMax),
        };
    }

    public long SupportUs => (long)AnimationTimeMs * 1000L;
}

/// <summary>Pixel budget and acceleration for one wheel notch or touchpad delta.</summary>
public static class WheelStepUnits
{
    public const int NotchDelta = 120;

    public static double PixelsFor(int wheelDelta, WheelTuning tuning)
    {
        WheelTuning t = tuning.Normalize();
        return wheelDelta / (double)NotchDelta * t.StepSize;
    }

    /// <summary>
    /// Acceleration multiplier from the gap between consecutive notches.
    /// Shorter gaps accelerate more, bounded by [1, AccelerationMax].
    /// </summary>
    public static double AccelerationFactor(long gapUs, WheelTuning tuning)
    {
        WheelTuning t = tuning.Normalize();
        if (!t.Acceleration) return 1.0;
        double gapMs = Math.Max(0.0, gapUs / 1000.0);
        double factor = (gapMs / t.AccelerationDeltaMs + 1.0) * 0.5;
        return Math.Clamp(factor, 1.0, t.AccelerationMax);
    }
}
