namespace InputPlus.Gestures;

/// <summary>Result of one indexed scan, including deterministic work counters.</summary>
public readonly record struct GestureSearchOutcome(
    GestureMatch Match,
    int Total,
    int Evaluated,
    int PrunedBySketch,
    int AbortedByDp)
{
    /// <summary>Candidates whose alignment finished (short-circuited runs excluded).</summary>
    public int FullyAligned => Evaluated - AbortedByDp;
}

/// <summary>
/// Exact template search with two lossless filters: a proven sketch lower bound
/// skips candidates that cannot enter the top two, and the bounded DTW aborts a
/// row as soon as the still-running candidate cannot beat the runner-up.  The
/// returned match (best, runner-up, ambiguity verdict and action) is identical
/// to <see cref="DtwMatcher.TryMatch"/> over the same templates and tuning;
/// only the amount of work differs.  Templates must use the 64-sample
/// representation.
/// </summary>
public sealed class GestureIndex
{
    private readonly IReadOnlyList<GestureTemplate> _templates;
    private readonly SketchCode[] _sketches;
    private readonly ISketchLowerBound _bound;
    private readonly DtwMatcher _matcher;
    private readonly AlignTuning _tuning;

    public GestureIndex(IReadOnlyList<GestureTemplate> templates, AlignTuning? tuning = null, ISketchLowerBound? lowerBound = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        _templates = templates;
        _tuning = tuning ?? AlignTuning.Default;
        _bound = lowerBound ?? SketchLowerBound.Default;
        _sketches = new SketchCode[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            GestureTemplate template = templates[i]
                ?? throw new ArgumentException($"template at {i} is null", nameof(templates));
            if (template.Stroke.Count != StrokeSketch.SampleCount)
            {
                throw new ArgumentException($"template at {i} must have {StrokeSketch.SampleCount} samples, got {template.Stroke.Count}", nameof(templates));
            }
            _sketches[i] = StrokeSketch.Derive(template.Stroke);
        }
        _matcher = new DtwMatcher(Array.Empty<GestureTemplate>(), _tuning);
    }

    public int Count => _templates.Count;

    public AlignTuning Tuning => _tuning;

    public GestureSearchOutcome Search(ResampledStroke query, bool immediate = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Count == 0 || _templates.Count == 0)
        {
            return new GestureSearchOutcome(
                new GestureMatch(false, false, null, null, double.PositiveInfinity, double.PositiveInfinity),
                _templates.Count,
                0,
                0,
                0);
        }

        bool sketchable = query.Count == StrokeSketch.SampleCount;
        SketchCode querySketch = sketchable ? StrokeSketch.Derive(query) : default;
        GestureTemplate? best = null;
        double bestDistance = double.PositiveInfinity;
        double runnerUp = double.PositiveInfinity;
        int evaluated = 0;
        int prunedBySketch = 0;
        int abortedByDp = 0;

        for (int i = 0; i < _templates.Count; i++)
        {
            ResampledStroke candidate = _templates[i].Stroke;
            bool hasRunnerUp = !double.IsPositiveInfinity(runnerUp);
            if (sketchable && hasRunnerUp)
            {
                float lower = _bound.Bound(querySketch, _sketches[i]);
                if (lower >= runnerUp)
                {
                    prunedBySketch++;
                    continue;
                }
                evaluated++;
                double distance = _matcher.DistanceLimited(query, candidate, _tuning, runnerUp);
                if (double.IsPositiveInfinity(distance))
                {
                    abortedByDp++;
                    continue;
                }
                if (distance < bestDistance)
                {
                    runnerUp = bestDistance;
                    bestDistance = distance;
                    best = _templates[i];
                }
                else if (distance < runnerUp)
                {
                    runnerUp = distance;
                }
                continue;
            }

            evaluated++;
            double exact = _matcher.Distance(query, candidate, _tuning);
            if (exact < bestDistance)
            {
                runnerUp = bestDistance;
                bestDistance = exact;
                best = _templates[i];
            }
            else if (exact < runnerUp)
            {
                runnerUp = exact;
            }
        }

        if (best is null || bestDistance > RequiredThreshold(immediate))
        {
            return new GestureSearchOutcome(
                new GestureMatch(false, false, null, null, bestDistance, runnerUp),
                _templates.Count,
                evaluated,
                prunedBySketch,
                abortedByDp);
        }

        double requiredGap = immediate
            ? Math.Max(_tuning.TieMarginRatio * bestDistance, _tuning.ImmediateTieFloor)
            : Math.Max(_tuning.TieMarginRatio * bestDistance, 1e-6);
        if (runnerUp - bestDistance < requiredGap)
        {
            return new GestureSearchOutcome(
                new GestureMatch(false, true, null, null, bestDistance, runnerUp),
                _templates.Count,
                evaluated,
                prunedBySketch,
                abortedByDp);
        }

        return new GestureSearchOutcome(
            new GestureMatch(true, false, best, best.Action, bestDistance, runnerUp),
            _templates.Count,
            evaluated,
            prunedBySketch,
            abortedByDp);
    }

    private double RequiredThreshold(bool immediate)
        => immediate ? _tuning.ImmediateThreshold : _tuning.Threshold;
}
