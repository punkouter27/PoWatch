using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>View/lighting sub-prototype bucket per identity (Item 16).</summary>
public enum AppearanceCluster
{
    FrontalBright = 0,
    FrontalDim = 1,
    AngledLeft = 2,
    AngledRight = 3,
}

/// <summary>Match returned by the dual-tier episodic and multi-prototype appearance memory.</summary>
public readonly record struct PrototypeMatch(
    string Label,
    double Distance,
    AppearanceCluster Cluster,
    bool FromEpisodicCache);

/// <summary>
/// Item 16: Dual-Tier Episodic &amp; Prototype Appearance Memory (55 us cap).
/// Maintains up to MaxLabels = 20 session-local identities with K = 4 pose/lighting sub-prototypes
/// each plus a 5-minute episodic re-entry cache. Quality-weighted updates prevent identity drift
/// under turned heads or changing lamps without ever persisting raw face descriptors to ticks.
/// </summary>
public sealed class MultiPrototypeMemory(double threshold = FaceLabeler.MatchDistance)
{
    public const string ModuleId = "16.MultiPrototypeMemory";
    public const double BudgetCapUs = 55.0;
    public const int MaxLabels = FaceLabeler.MaxLabels;
    public const int PrototypesPerIdentity = 4;
    public const double EpisodicCacheSeconds = 300.0;

    private readonly double _threshold = threshold;
    private readonly List<IdentityEntry> _identities = [];
    private readonly Dictionary<string, (double[] Vector, double ExitedAtSec)> _episodic = new(StringComparer.Ordinal);
    private int _issued;

    public int Count => _identities.Count;
    public int EpisodicCount => _episodic.Count;

    public static AppearanceCluster ClassifyCluster(double yawDeg, double roiLuma)
    {
        if (yawDeg <= -12.0) return AppearanceCluster.AngledLeft;
        if (yawDeg >= 12.0) return AppearanceCluster.AngledRight;
        return roiLuma >= 0.42 ? AppearanceCluster.FrontalBright : AppearanceCluster.FrontalDim;
    }

    public void RecordExit(string label, IReadOnlyList<float> lastDescriptor, double nowSeconds)
    {
        if (string.IsNullOrWhiteSpace(label) || Unit(lastDescriptor) is not { } unit) return;
        _episodic[label] = (unit, nowSeconds);
    }

    public PrototypeMatch? Observe(
        IReadOnlyList<float> descriptor,
        double nowSeconds,
        double quality = 1.0,
        AppearanceCluster cluster = AppearanceCluster.FrontalBright,
        IReadOnlyCollection<string>? exclude = null)
    {
        if (Unit(descriptor) is not { } unit) return null;
        PruneEpisodic(nowSeconds);

        // Tier 1: Fast episodic re-entry cache (last 5 minutes of recently exited identities).
        string? bestEpisodicLabel = null;
        var bestEpisodicDist = double.MaxValue;
        foreach (var (label, entry) in _episodic)
        {
            if (entry.Vector.Length != unit.Length) return null;
            if (exclude?.Contains(label) == true) continue;
            var dist = 1.0 - Dot(entry.Vector, unit);
            if (dist < bestEpisodicDist)
            {
                bestEpisodicDist = dist;
                bestEpisodicLabel = label;
            }
        }

        if (bestEpisodicLabel is not null && bestEpisodicDist <= _threshold * 0.92)
        {
            var existing = _identities.Find(i => i.Label == bestEpisodicLabel);
            if (existing is not null)
            {
                if (quality >= FaceQualityGate.MinLearnReliability) existing.Learn(cluster, unit, quality);
                _episodic.Remove(bestEpisodicLabel);
                return new PrototypeMatch(existing.Label, Math.Round(bestEpisodicDist, 3), cluster, FromEpisodicCache: true);
            }
        }

        // Tier 2: Multi-prototype reservoir (best match across all K = 4 view/light sub-prototypes).
        IdentityEntry? nearest = null;
        var nearestDist = double.MaxValue;
        var matchedCluster = cluster;

        foreach (var identity in _identities)
        {
            if (identity.VectorWidth != unit.Length) return null;
            if (exclude?.Contains(identity.Label) == true) continue;
            var (dist, subCluster) = identity.MinDistance(unit);
            if (dist < nearestDist)
            {
                nearestDist = dist;
                nearest = identity;
                matchedCluster = subCluster;
            }
        }

        if (nearest is not null && nearestDist <= _threshold)
        {
            if (quality >= FaceQualityGate.MinLearnReliability)
            {
                nearest.Learn(cluster, unit, quality);
            }

            return new PrototypeMatch(nearest.Label, Math.Round(nearestDist, 3), matchedCluster, FromEpisodicCache: false);
        }

        if (_identities.Count >= MaxLabels) return null;

        var newLabel = $"Person {++_issued}";
        _identities.Add(new IdentityEntry(newLabel, cluster, unit));
        return new PrototypeMatch(newLabel, 0.0, cluster, FromEpisodicCache: false);
    }

    private void PruneEpisodic(double nowSeconds)
    {
        foreach (var key in _episodic.Keys.Where(k => nowSeconds - _episodic[k].ExitedAtSec > EpisodicCacheSeconds).ToList())
        {
            _episodic.Remove(key);
        }
    }

    private static double[]? Unit(IReadOnlyList<float> descriptor)
    {
        if (descriptor is null || descriptor.Count == 0) return null;
        var unit = new double[descriptor.Count];
        var sq = 0.0;
        for (var i = 0; i < descriptor.Count; i++)
        {
            var v = descriptor[i];
            if (!float.IsFinite(v)) return null;
            unit[i] = v;
            sq += v * v;
        }

        var len = Math.Sqrt(sq);
        if (len <= 1e-9) return null;
        for (var i = 0; i < unit.Length; i++) unit[i] /= len;
        return unit;
    }

    private static double Dot(double[] a, double[] b)
    {
        var sum = 0.0;
        for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    private sealed class IdentityEntry
    {
        private readonly double[]?[] _prototypes = new double[]?[PrototypesPerIdentity];
        private readonly double[] _weights = new double[PrototypesPerIdentity];

        public IdentityEntry(string label, AppearanceCluster initialCluster, double[] first)
        {
            Label = label;
            VectorWidth = first.Length;
            _prototypes[(int)initialCluster] = first.ToArray();
            _weights[(int)initialCluster] = 1.0;
        }

        public string Label { get; }
        public int VectorWidth { get; }

        public (double Distance, AppearanceCluster Cluster) MinDistance(double[] unit)
        {
            var best = double.MaxValue;
            var bestCluster = AppearanceCluster.FrontalBright;
            for (var i = 0; i < PrototypesPerIdentity; i++)
            {
                if (_prototypes[i] is not { } proto) continue;
                var d = 1.0 - Dot(proto, unit);
                if (d < best)
                {
                    best = d;
                    bestCluster = (AppearanceCluster)i;
                }
            }

            return (best, bestCluster);
        }

        public void Learn(AppearanceCluster cluster, double[] unit, double quality)
        {
            var idx = (int)cluster;
            var w = Math.Clamp(quality, 0.1, 1.0);
            if (_prototypes[idx] is not { } proto)
            {
                _prototypes[idx] = unit.ToArray();
                _weights[idx] = w;
                return;
            }

            var totalW = Math.Min(25.0, _weights[idx]);
            for (var i = 0; i < proto.Length; i++)
            {
                proto[i] = ((proto[i] * totalW) + (unit[i] * w)) / (totalW + w);
            }

            _weights[idx] = totalW + w;
            var sq = 0.0;
            for (var i = 0; i < proto.Length; i++) sq += proto[i] * proto[i];
            var len = Math.Sqrt(sq);
            if (len > 1e-9)
            {
                for (var i = 0; i < proto.Length; i++) proto[i] /= len;
            }
        }
    }
}
