using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Candidate highlight event evaluated by the submodular utility scorer (Item 5).</summary>
public readonly record struct HighlightCandidate(
    string Reason,
    string Category,
    double BaseScore,
    double VisualQuality,
    bool MultiModalCorroborated,
    float[]? Embedding = null);

/// <summary>Decision emitted by the submodular highlight scorer.</summary>
public readonly record struct HighlightSelectionResult(
    Highlight? Accepted,
    double MarginalGain,
    bool UsedAnomalyReserve,
    int HourlyUsed,
    int HourlyLimit);

/// <summary>
/// Item 5: Submodular Highlight &amp; Snapshot Budget Utility Scorer (50 us cap).
/// Replaces first-come hourly quota exhaustion with submodular marginal-gain scoring combining class rarity,
/// embedding novelty, multi-modal corroboration, visual quality, and a 25% reserve for high-score anomalies.
/// </summary>
public sealed class SubmodularHighlightScorer(TimeProvider time, int maxPerHour = 20)
{
    public const string ModuleId = "05.SubmodularHighlightScorer";
    public const double BudgetCapUs = 50.0;
    public const double AnomalyReserveShare = 0.25;
    public const double AnomalyReserveMinScore = 0.85;
    public const double MinAcceptanceGain = 0.42;

    private readonly int _maxPerHour = Math.Max(4, maxPerHour);
    private readonly List<KeptEntry> _kept = [];
    private readonly Dictionary<string, int> _categoryCounts = new(StringComparer.OrdinalIgnoreCase);

    public HighlightSelectionResult Evaluate(in HighlightCandidate candidate)
    {
        var now = time.GetUtcNow();
        PruneExpired(now);

        var reserveSlots = Math.Max(1, (int)Math.Ceiling(_maxPerHour * AnomalyReserveShare));
        var regularLimit = Math.Max(1, _maxPerHour - reserveSlots);

        var rarity = 1.0 / (1.0 + _categoryCounts.GetValueOrDefault(candidate.Category));
        var novelty = ComputeNovelty(candidate.Embedding);
        var quality = Math.Clamp(double.IsFinite(candidate.VisualQuality) ? candidate.VisualQuality : 0.7, 0.1, 1.0);
        var corroboration = candidate.MultiModalCorroborated ? 0.15 : 0.0;

        // Submodular diminishing-returns utility in [0, 1].
        var marginalGain = Math.Clamp(
            (0.45 * Math.Clamp(candidate.BaseScore, 0.0, 1.0))
            + (0.20 * rarity)
            + (0.20 * novelty)
            + (0.15 * quality)
            + corroboration,
            0.0,
            1.0);

        if (_kept.Count >= _maxPerHour)
        {
            return new HighlightSelectionResult(null, Math.Round(marginalGain, 4), false, _kept.Count, _maxPerHour);
        }

        var inReserve = _kept.Count >= regularLimit;
        if (inReserve)
        {
            var isHighAnomaly = candidate.BaseScore >= AnomalyReserveMinScore || marginalGain >= AnomalyReserveMinScore;
            if (!isHighAnomaly)
            {
                return new HighlightSelectionResult(null, Math.Round(marginalGain, 4), true, _kept.Count, _maxPerHour);
            }
        }
        else if (marginalGain < MinAcceptanceGain)
        {
            return new HighlightSelectionResult(null, Math.Round(marginalGain, 4), false, _kept.Count, _maxPerHour);
        }

        _kept.Add(new KeptEntry(now, candidate.Category, candidate.Embedding));
        _categoryCounts[candidate.Category] = _categoryCounts.GetValueOrDefault(candidate.Category) + 1;

        var highlight = new Highlight(candidate.Reason, Math.Round(marginalGain, 3));
        return new HighlightSelectionResult(highlight, Math.Round(marginalGain, 4), inReserve, _kept.Count, _maxPerHour);
    }

    private void PruneExpired(DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromHours(1);
        for (var i = _kept.Count - 1; i >= 0; i--)
        {
            if (_kept[i].AtUtc <= cutoff)
            {
                var cat = _kept[i].Category;
                if (_categoryCounts.TryGetValue(cat, out var count))
                {
                    if (count <= 1) _categoryCounts.Remove(cat);
                    else _categoryCounts[cat] = count - 1;
                }

                _kept.RemoveAt(i);
            }
        }
    }

    private double ComputeNovelty(float[]? embedding)
    {
        if (embedding is null || embedding.Length == 0 || _kept.Count == 0) return 1.0;

        var maxSim = 0.0;
        foreach (var entry in _kept)
        {
            if (entry.Embedding is not { } other || other.Length != embedding.Length) continue;
            var sim = Cosine(embedding, other);
            if (sim > maxSim) maxSim = sim;
        }

        return Math.Clamp(1.0 - maxSim, 0.0, 1.0);
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na <= 1e-9 || nb <= 1e-9 ? 0.0 : dot / Math.Sqrt(na * nb);
    }

    private sealed record KeptEntry(DateTimeOffset AtUtc, string Category, float[]? Embedding);
}
