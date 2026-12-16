namespace InputPlus.Wheelflow;

public enum WheelReject
{
    None = 0,
    Injected = 1,
    Disabled = 2,
    DisabledForApplication = 3,
    Touchpad = 4,
    HorizontalDisabled = 5,
    ZeroDelta = 6,
}

public enum WheelAxis
{
    Vertical = 0,
    Horizontal = 1,
}

/// <summary>Normalised wheel event entering the router.</summary>
public sealed record WheelInput
{
    public int Delta { get; init; }
    public long AtUs { get; init; }
    public bool IsInjected { get; init; }
    public bool IsTouchpad { get; init; }
    public bool IsShift { get; init; }

    /// <summary>
    /// 这个事件本身就是横向滚轮（Windows 的 <c>MOUSEEVENTF_HWHEEL</c>），不是"按住 Shift 的
    /// 竖向滚轮"。宿主知道原始事件的 dwFlags，引擎不知道 —— 不把这一位传进来，横向事件
    /// 就会被按竖向换算（像素按垂直轴发出去，滚的方向全错）。
    /// </summary>
    public bool IsHorizontalWheel { get; init; }

    public string? Application { get; init; }
}

/// <summary>Per-application routing rule.  Null members inherit the global tuning.</summary>
public sealed record WheelRule
{
    public required string Pattern { get; init; }
    public bool? Enabled { get; init; }
    public int? StepSize { get; init; }
    public int? AnimationTimeMs { get; init; }
    public double? PulseScale { get; init; }
    public bool? Horizontal { get; init; }
    public bool? HorizontalShift { get; init; }
}

public class WheelRoutingTable
{
    private readonly List<WheelRule> _rules = new();

    public IReadOnlyList<WheelRule> Rules => _rules;

    public void Add(WheelRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        _rules.Add(rule);
    }

    /// <summary>
    /// First matching rule wins.  Exact matches (case-insensitive, full path or
    /// file name) take precedence over wildcard patterns regardless of order;
    /// within the same class the earliest rule wins.
    /// </summary>
    public virtual WheelRule? Match(string? application)
    {
        if (string.IsNullOrEmpty(application)) return null;
        string normalized = application.Replace('/', '\\').Trim();
        string fileName = normalized;
        int slash = normalized.LastIndexOf('\\');
        if (slash >= 0 && slash + 1 < normalized.Length) fileName = normalized[(slash + 1)..];

        WheelRule? wildcardHit = null;
        foreach (WheelRule rule in _rules)
        {
            string pattern = rule.Pattern.Replace('/', '\\').Trim();
            if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
            {
                if (string.Equals(pattern, normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pattern, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return rule;
                }
            }
            else if (wildcardHit is null && GlobMatch(pattern, normalized, StringComparison.OrdinalIgnoreCase))
            {
                wildcardHit = rule;
            }
        }
        return wildcardHit;
    }

    internal static bool GlobMatch(string pattern, string text, StringComparison comparison)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

public sealed record WheelRouteDecision
{
    public WheelReject Reject { get; init; }
    public WheelAxis Axis { get; init; }
    public double Pixels { get; init; }
    public double AccelerationFactor { get; init; } = 1.0;
    public WheelTuning Tuning { get; init; } = WheelTuning.Default;
    public string? MatchedRule { get; init; }

    public bool Accepted => Reject == WheelReject.None;
}

/// <summary>
/// Pure policy stage: turns a raw wheel event plus tuning (and optional
/// per-application rules) into an accepted pixel impulse or a typed rejection.
/// It keeps only the timestamp of the previous accepted notch for acceleration.
/// </summary>
public sealed class WheelRouter
{
    private long _lastNotchUs = long.MinValue;
    private bool _hasLastNotch;

    public WheelRouteDecision Route(WheelInput input, WheelTuning tuning, WheelRoutingTable? table = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(tuning);
        WheelTuning t = tuning.Normalize();
        WheelRule? rule = table?.Match(input.Application);
        if (rule is not null)
        {
            t = (t with
            {
                Enabled = rule.Enabled ?? t.Enabled,
                StepSize = rule.StepSize ?? t.StepSize,
                AnimationTimeMs = rule.AnimationTimeMs ?? t.AnimationTimeMs,
                PulseScale = rule.PulseScale ?? t.PulseScale,
                Horizontal = rule.Horizontal ?? t.Horizontal,
                HorizontalShift = rule.HorizontalShift ?? t.HorizontalShift,
            }).Normalize();
        }

        WheelRouteDecision Fail(WheelReject reason) => new()
        {
            Reject = reason,
            Tuning = t,
            MatchedRule = rule?.Pattern,
        };

        if (input.IsInjected) return Fail(WheelReject.Injected);
        if (!t.Enabled)
        {
            return Fail(rule is not null && rule.Enabled == false ? WheelReject.DisabledForApplication : WheelReject.Disabled);
        }
        if (input.Delta == 0) return Fail(WheelReject.ZeroDelta);
        if (input.IsTouchpad && t.IgnoreTouchpad) return Fail(WheelReject.Touchpad);

        WheelAxis axis = (input.IsHorizontalWheel || (input.IsShift && t.HorizontalShift))
            ? WheelAxis.Horizontal : WheelAxis.Vertical;
        if (axis == WheelAxis.Horizontal && !t.Horizontal) return Fail(WheelReject.HorizontalDisabled);

        double factor = 1.0;
        if (axis == WheelAxis.Vertical)
        {
            if (_hasLastNotch && input.AtUs >= _lastNotchUs)
            {
                factor = WheelStepUnits.AccelerationFactor(input.AtUs - _lastNotchUs, t);
            }
            _lastNotchUs = input.AtUs;
            _hasLastNotch = true;
        }

        double pixels = WheelStepUnits.PixelsFor(input.Delta, t) * factor;
        if (t.Reverse) pixels = -pixels;

        return new WheelRouteDecision
        {
            Reject = WheelReject.None,
            Axis = axis,
            Pixels = pixels,
            AccelerationFactor = factor,
            Tuning = t,
            MatchedRule = rule?.Pattern,
        };
    }

    public void ResetHistory()
    {
        _lastNotchUs = long.MinValue;
        _hasLastNotch = false;
    }
}

/// <summary>Monotonic counters for route outcomes and dispatches.</summary>
public sealed class WheelDiagnostics
{
    private readonly Dictionary<string, long> _counters = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, long> Snapshot => _counters;

    public void Increment(string key, long by = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _counters.TryGetValue(key, out long current);
        _counters[key] = current + by;
    }

    public long this[string key] => _counters.TryGetValue(key, out long value) ? value : 0;

    public void Record(WheelRouteDecision decision)
    {
        string outcome = decision.Accepted ? "route.accepted" : "route.reject." + decision.Reject;
        Increment(outcome);
        if (decision.Accepted)
        {
            Increment(decision.Axis == WheelAxis.Horizontal ? "axis.horizontal" : "axis.vertical");
            if (decision.MatchedRule is not null) Increment("rule.matched");
        }
    }

    /// <summary>Number of smooth frames produced by the engine.</summary>
    public long SmoothCount => this["frame.count"];

    /// <summary>Absolute pixels sent to the host across all frames and settlements.</summary>
    public long SentPixels => this["sent.pixels"];

    /// <summary>Events swallowed without echoing (injected wheel events).</summary>
    public long SwallowWithoutEcho => this["route.reject.Injected"];

    public long Rejected(WheelReject reason) => this["route.reject." + reason];

    public void RecordFrame(int vertical, int horizontal)
    {
        if (vertical == 0 && horizontal == 0) return;
        Increment("frame.count");
        Increment("sent.pixels", Math.Abs((long)vertical) + Math.Abs((long)horizontal));
    }

    public void RecordSettlement(WheelAxis axis, int pixels, string reason)
    {
        Increment("settle." + reason);
        if (pixels != 0)
        {
            Increment("sent.pixels", Math.Abs((long)pixels));
            Increment(axis == WheelAxis.Horizontal ? "settle.pixels.horizontal" : "settle.pixels.vertical", Math.Abs((long)pixels));
        }
    }
}
