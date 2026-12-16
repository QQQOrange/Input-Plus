using System.Runtime.CompilerServices;

namespace InputPlus.Wheelflow;

/// <summary>
/// Mathematical core for the truncated, renormalised Gamma displacement kernel.
/// For shape a &gt; 0 and rate b &gt; 0 the normalised cumulative displacement on
/// u in [0, 1] is C(u) = P(a, b*u) / P(a, b), where P is the regularised lower
/// incomplete gamma function.  C(0) = 0, C(1) = 1 and C(1) is held for u &gt;= 1.
/// </summary>
public static class TruncatedGammaKernel
{
    private const double Eps = 1e-15;
    private const int MaxIterations = 100_000;

    /// <summary>Normalised cumulative displacement C(u; a, b).</summary>
    public static double Cumulative(double u, double a, double b)
    {
        if (u <= 0.0 || double.IsNaN(u)) return 0.0;
        if (u >= 1.0) return 1.0;
        double denom = RegularizedLower(a, b);
        if (denom <= 0.0) return 0.0;
        double value = RegularizedLower(a, b * u) / denom;
        return value < 0.0 ? 0.0 : (value > 1.0 ? 1.0 : value);
    }

    /// <summary>
    /// Speed shape V(u; a, b) = dC/du on (0, 1).  Strictly positive and
    /// integrating to one over [0, 1]; zero outside the open interval.
    /// </summary>
    public static double Speed(double u, double a, double b)
    {
        if (u <= 0.0 || u > 1.0) return 0.0;
        double denom = RegularizedLower(a, b);
        if (denom <= 0.0) return 0.0;
        double logShape = a * Math.Log(b) + (a - 1.0) * Math.Log(u) - b * u - LogGamma(a) - Math.Log(denom);
        return Math.Exp(logShape);
    }

    /// <summary>Regularised lower incomplete gamma P(a, x) for a &gt; 0, x &gt;= 0.</summary>
    public static double RegularizedLower(double a, double x)
    {
        if (a <= 0.0) throw new ArgumentOutOfRangeException(nameof(a));
        if (x <= 0.0) return 0.0;
        if (double.IsPositiveInfinity(x)) return 1.0;
        if (x < a + 1.0) return LowerBySeries(a, x);
        double upper = UpperByContinuedFraction(a, x);
        double p = 1.0 - upper;
        return p < 0.0 ? 0.0 : (p > 1.0 ? 1.0 : p);
    }

    private static double LowerBySeries(double a, double x)
    {
        double term = 1.0 / a;
        double sum = term;
        double denom = a;
        for (int n = 0; n < MaxIterations; n++)
        {
            denom += 1.0;
            term *= x / denom;
            sum += term;
            if (Math.Abs(term) <= Math.Abs(sum) * Eps) break;
        }
        double logPrefix = a * Math.Log(x) - x - LogGamma(a);
        return sum * Math.Exp(logPrefix);
    }

    private static double UpperByContinuedFraction(double a, double x)
    {
        // Modified Lentz evaluation of the upper incomplete gamma Q(a, x).
        const double Tiny = 1e-300;
        double b0 = x + 1.0 - a;
        double c = 1.0 / Tiny;
        double d = 1.0 / b0;
        double h = d;
        for (int i = 1; i <= MaxIterations; i++)
        {
            double an = -i * (i - a);
            double bi = b0 + 2.0 * i;
            d = an * d + bi;
            if (Math.Abs(d) < Tiny) d = Tiny;
            c = bi + an / c;
            if (Math.Abs(c) < Tiny) c = Tiny;
            d = 1.0 / d;
            double delta = d * c;
            h *= delta;
            if (Math.Abs(delta - 1.0) <= Eps) break;
        }
        double logPrefix = a * Math.Log(x) - x - LogGamma(a);
        return Math.Exp(logPrefix) * h;
    }

    /// <summary>Natural logarithm of the Gamma function (Lanczos approximation, g = 7).</summary>
    public static double LogGamma(double x)
    {
        if (x <= 0.0) throw new ArgumentOutOfRangeException(nameof(x));
        if (x < 0.5) return Math.Log(Math.PI / Math.Sin(Math.PI * x)) - LogGamma(1.0 - x);
        double shifted = x - 1.0;
        double[] coefficients =
        {
            0.99999999999980993,
            676.5203681218851,
            -1259.1392167224028,
            771.32342877765313,
            -176.61502916214059,
            12.507343278686905,
            -0.13857109526572012,
            9.9843695780195716e-6,
            1.5056327351493116e-7,
        };
        double series = coefficients[0];
        for (int i = 1; i < coefficients.Length; i++) series += coefficients[i] / (shifted + i);
        double t = shifted + 7.5;
        return 0.5 * Math.Log(2.0 * Math.PI) + (shifted + 0.5) * Math.Log(t) - t + Math.Log(series);
    }
}

/// <summary>Resolved kernel parameters for one pulse scale value.</summary>
public readonly record struct KernelParameters(double Shape, double Rate)
{
    public double Cdf(double u) => TruncatedGammaKernel.Cumulative(u, Shape, Rate);

    public double Density(double u) => TruncatedGammaKernel.Speed(u, Shape, Rate);
}

/// <summary>
/// Access to the frozen 79-entry kernel table (pulse scale 0.5 .. 20.0, step 0.25).
/// Values between entries are resolved by independent linear interpolation of
/// shape and rate against the neighbouring rows; inputs are clamped to the table
/// domain and never extrapolated.
/// </summary>
public static class GammaKernelTable
{
    public const double MinScale = 0.5;
    public const double MaxScale = 20.0;
    public const int EntryCount = 79;

    public static KernelParameters Resolve(double pulseScale)
    {
        if (double.IsNaN(pulseScale)) pulseScale = MinScale;
        double clamped = Math.Clamp(pulseScale, MinScale, MaxScale);
        double position = (clamped - GammaKernelTableData.FirstScale) / GammaKernelTableData.Step;
        int low = (int)Math.Floor(position);
        if (low >= EntryCount - 1) low = EntryCount - 2;
        if (low < 0) low = 0;
        double fraction = position - low;
        if (fraction <= 0.0)
        {
            return Read(low);
        }
        if (fraction >= 1.0)
        {
            return Read(low + 1);
        }
        KernelParameters left = Read(low);
        KernelParameters right = Read(low + 1);
        return new KernelParameters(
            left.Shape + (right.Shape - left.Shape) * fraction,
            left.Rate + (right.Rate - left.Rate) * fraction);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static KernelParameters Read(int index)
    {
        return new KernelParameters(GammaKernelTableData.Shapes[index], GammaKernelTableData.Rates[index]);
    }
}
