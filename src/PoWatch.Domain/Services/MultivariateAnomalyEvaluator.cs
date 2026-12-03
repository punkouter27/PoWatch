namespace PoWatch.Domain.Services;

/// <summary>6-dimensional scene state vector evaluated per 10 s tick or rollup slice (Item 15).</summary>
public readonly record struct SceneFeatureVector(
    double Occupancy,
    double Motion,
    double Sound,
    double Luminance,
    double PostureSlump,
    double CaptionNovelty)
{
    public const int Dimensions = 6;

    public void CopyTo(Span<double> dest)
    {
        dest[0] = Finite(Occupancy);
        dest[1] = Finite(Motion);
        dest[2] = Finite(Sound);
        dest[3] = Finite(Luminance);
        dest[4] = Finite(PostureSlump);
        dest[5] = Finite(CaptionNovelty);
    }

    private static double Finite(double v) => double.IsFinite(v) ? v : 0.0;
}

/// <summary>Combined Mahalanobis compound-anomaly and CUSUM regime-shift reading.</summary>
public sealed record MultivariateAnomalyResult(
    double MahalanobisDistance,
    double CusumScore,
    bool CompoundAnomalyFlagged,
    bool RegimeShiftFlagged,
    bool UsedUnivariateFallback,
    string DominantMetric);

/// <summary>
/// Item 15: Multivariate Mahalanobis &amp; Change-Point Scene Anomaly Evaluator (45 us cap).
/// Computes shrinkage-regularized 6x6 Mahalanobis distance plus two-sided CUSUM regime-shift tracking
/// across (occupancy, motion, sound, luminance, postureSlump, captionNovelty), falling back cleanly
/// to univariate AnomalyMath.Compare when baseline N &lt; 5.
/// </summary>
public sealed class MultivariateAnomalyEvaluator
{
    public const string ModuleId = "15.MultivariateAnomalyEvaluator";
    public const double BudgetCapUs = 45.0;
    public const int MinMultivariateSamples = 5;
    public const double MahalanobisFlagThreshold = 3.2;
    public const double CusumFlagThreshold = 4.5;
    public const double ShrinkageLambda = 0.25;

    private static readonly string[] MetricNames = ["occupancy", "motion", "sound", "luminance", "postureSlump", "captionNovelty"];

    private double _cusumPos;
    private double _cusumNeg;

    public MultivariateAnomalyResult Evaluate(
        in SceneFeatureVector current,
        IReadOnlyList<SceneFeatureVector> baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        Span<double> x = stackalloc double[SceneFeatureVector.Dimensions];
        current.CopyTo(x);

        if (baseline.Count < MinMultivariateSamples)
        {
            return EvaluateUnivariateFallback(x, baseline);
        }

        const int d = SceneFeatureVector.Dimensions;
        Span<double> mean = stackalloc double[d];
        Span<double> sample = stackalloc double[d];

        for (var n = 0; n < baseline.Count; n++)
        {
            baseline[n].CopyTo(sample);
            for (var i = 0; i < d; i++) mean[i] += sample[i];
        }

        for (var i = 0; i < d; i++) mean[i] /= baseline.Count;

        var cov = new double[d, d];
        for (var n = 0; n < baseline.Count; n++)
        {
            baseline[n].CopyTo(sample);
            for (var i = 0; i < d; i++)
            {
                var di = sample[i] - mean[i];
                for (var j = i; j < d; j++)
                {
                    cov[i, j] += di * (sample[j] - mean[j]);
                }
            }
        }

        var denom = Math.Max(1, baseline.Count - 1);
        for (var i = 0; i < d; i++)
        {
            for (var j = i; j < d; j++)
            {
                cov[i, j] /= denom;
                cov[j, i] = cov[i, j];
            }
        }

        // Shrinkage regularization: Sigma_reg = (1 - lambda) * Sigma + lambda * diag(Sigma) + eps * I.
        for (var i = 0; i < d; i++)
        {
            for (var j = 0; j < d; j++)
            {
                if (i == j) cov[i, j] = Math.Max(1e-4, cov[i, j] + 1e-4);
                else cov[i, j] *= 1.0 - ShrinkageLambda;
            }
        }

        var diff = new double[d];
        var dominantIdx = 0;
        var dominantZ = -1.0;
        for (var i = 0; i < d; i++)
        {
            diff[i] = x[i] - mean[i];
            var z = Math.Abs(diff[i]) / Math.Sqrt(cov[i, i]);
            if (z > dominantZ)
            {
                dominantZ = z;
                dominantIdx = i;
            }
        }

        // Solve Sigma_reg * sol = diff via Cholesky decomposition (6x6 SPD matrix, ~15 us).
        var sol = SolveSpd(cov, diff);
        var distSq = 0.0;
        for (var i = 0; i < d; i++) distSq += diff[i] * sol[i];
        var mahal = Math.Sqrt(Math.Max(0.0, distSq));

        // Two-sided CUSUM on standardized residual against expected E[D] ~ sqrt(6) = 2.45.
        var centered = mahal - 2.45;
        _cusumPos = Math.Max(0.0, _cusumPos + centered - 0.5);
        _cusumNeg = Math.Max(0.0, _cusumNeg - centered - 0.5);
        var cusum = Math.Max(_cusumPos, _cusumNeg);

        return new MultivariateAnomalyResult(
            Math.Round(mahal, 4),
            Math.Round(cusum, 4),
            mahal >= MahalanobisFlagThreshold,
            cusum >= CusumFlagThreshold,
            UsedUnivariateFallback: false,
            MetricNames[dominantIdx]);
    }

    public void ResetCusum()
    {
        _cusumPos = 0;
        _cusumNeg = 0;
    }

    private MultivariateAnomalyResult EvaluateUnivariateFallback(ReadOnlySpan<double> x, IReadOnlyList<SceneFeatureVector> baseline)
    {
        var maxAbsZ = 0.0;
        var dominantIdx = 0;
        var column = new double[baseline.Count];
        Span<double> tmp = stackalloc double[SceneFeatureVector.Dimensions];

        for (var i = 0; i < SceneFeatureVector.Dimensions; i++)
        {
            for (var n = 0; n < baseline.Count; n++)
            {
                baseline[n].CopyTo(tmp);
                column[n] = tmp[i];
            }

            var anomaly = AnomalyMath.Compare(MetricNames[i], x[i], column);
            var absZ = anomaly.Z is { } z ? Math.Abs(z) : 0.0;
            if (absZ > maxAbsZ)
            {
                maxAbsZ = absZ;
                dominantIdx = i;
            }
        }

        _cusumPos = Math.Max(0.0, _cusumPos + maxAbsZ - 1.0);
        return new MultivariateAnomalyResult(
            Math.Round(maxAbsZ, 4),
            Math.Round(_cusumPos, 4),
            maxAbsZ >= AnomalyMath.FlagThreshold,
            _cusumPos >= CusumFlagThreshold,
            UsedUnivariateFallback: true,
            MetricNames[dominantIdx]);
    }

    private static double[] SolveSpd(double[,] a, double[] b)
    {
        var n = b.Length;
        var l = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = a[i, j];
                for (var k = 0; k < j; k++) sum -= l[i, k] * l[j, k];
                l[i, j] = i == j ? Math.Sqrt(Math.Max(1e-6, sum)) : sum / l[j, j];
            }
        }

        // Forward substitution: L y = b
        var y = new double[n];
        for (var i = 0; i < n; i++)
        {
            var sum = b[i];
            for (var k = 0; k < i; k++) sum -= l[i, k] * y[k];
            y[i] = sum / l[i, i];
        }

        // Back substitution: L^T x = y
        var x = new double[n];
        for (var i = n - 1; i >= 0; i--)
        {
            var sum = y[i];
            for (var k = i + 1; k < n; k++) sum -= l[k, i] * x[k];
            x[i] = sum / l[i, i];
        }

        return x;
    }
}
