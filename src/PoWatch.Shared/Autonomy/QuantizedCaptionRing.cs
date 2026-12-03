namespace PoWatch.Shared.Autonomy;

/// <summary>Result of querying the quantized semantic caption ring memory (Item 17).</summary>
public sealed record CaptionRingMatch(long TimestampMs, string Text, double Similarity);

/// <summary>Summary of one online topic cluster inside the session.</summary>
public sealed record SessionTopicCluster(int ClusterId, string RepresentativeText, int Hits);

/// <summary>
/// Item 17: Bounded Quantized Semantic Caption Ring Memory (45 us cap).
/// Stores up to 64 unit-length 384-D caption embeddings quantized to signed int8 (24.5 KB vector memory,
/// strictly &lt;= 32 KB total) plus an 8-cluster online k-means topic summary for full-session novelty
/// scoring and fast local semantic search. Embeddings stay strictly on-device.
/// </summary>
public sealed class QuantizedCaptionRing
{
    public const string ModuleId = "17.QuantizedCaptionRing";
    public const double BudgetCapUs = 45.0;
    public const int MaxMemoryBytes = 32 * 1024;
    public const double TopicAssignCosine = 0.55;

    private readonly int _capacity;
    private readonly int _dims;
    private readonly int _maxTopics;

    private readonly sbyte[] _ringVectors;
    private readonly float[] _ringScales;
    private readonly long[] _ringTimes;
    private readonly string[] _ringTexts;
    private int _head;
    private int _count;

    private readonly List<TopicCentroid> _topics = [];

    public QuantizedCaptionRing(int capacity = 64, int dimensions = 384, int maxTopics = 8)
    {
        _capacity = Math.Clamp(capacity, 8, 64);
        _dims = Math.Clamp(dimensions, 8, 384);
        _maxTopics = Math.Clamp(maxTopics, 2, 8);

        var bytes = (_capacity * _dims) + (_capacity * sizeof(float));
        if (bytes > MaxMemoryBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Ring memory exceeds 32 KB ceiling.");
        }

        _ringVectors = new sbyte[_capacity * _dims];
        _ringScales = new float[_capacity];
        _ringTimes = new long[_capacity];
        _ringTexts = new string[_capacity];
    }

    public int Count => _count;
    public int Dimensions => _dims;
    public int VectorMemoryBytes => _ringVectors.Length + (_ringScales.Length * sizeof(float));

    /// <summary>
    /// Quantizes and inserts a unit-length embedding into the ring, returning its novelty score
    /// (1 - max cosine similarity against the entire ring and topic clusters) in [0, 1].
    /// </summary>
    public double Add(long timestampMs, string text, ReadOnlySpan<float> embedding)
    {
        if (string.IsNullOrWhiteSpace(text) || embedding.Length != _dims) return 0.0;
        var norm = Normalize(embedding, out var unit);
        if (!norm) return 0.0;

        var maxSim = MaxSimilarity(unit);
        var scale = QuantizeInto(unit, _ringVectors.AsSpan(_head * _dims, _dims));
        _ringScales[_head] = scale;
        _ringTimes[_head] = timestampMs;
        _ringTexts[_head] = text;

        _head = (_head + 1) % _capacity;
        if (_count < _capacity) _count++;

        UpdateTopics(text, unit);
        return Math.Round(Math.Clamp(1.0 - maxSim, 0.0, 1.0), 4);
    }

    /// <summary>Computes maximum cosine similarity of <paramref name="embedding"/> across all stored entries.</summary>
    public double MaxSimilarity(ReadOnlySpan<float> embedding)
    {
        if (embedding.Length != _dims || _count == 0) return 0.0;
        if (!Normalize(embedding, out var unit)) return 0.0;
        return MaxSimilarityInternal(unit);
    }

    /// <summary>Returns the top-<paramref name="k"/> semantically closest ring captions above <paramref name="minScore"/>.</summary>
    public IReadOnlyList<CaptionRingMatch> Search(ReadOnlySpan<float> queryEmbedding, int k = 5, double minScore = 0.30)
    {
        if (queryEmbedding.Length != _dims || _count == 0 || k <= 0) return [];
        if (!Normalize(queryEmbedding, out var unit)) return [];

        var matches = new List<CaptionRingMatch>(_count);
        for (var i = 0; i < _count; i++)
        {
            var sim = DotQuantized(unit, _ringVectors.AsSpan(i * _dims, _dims), _ringScales[i]);
            if (sim >= minScore)
            {
                matches.Add(new CaptionRingMatch(_ringTimes[i], _ringTexts[i], Math.Round(sim, 4)));
            }
        }

        matches.Sort(static (a, b) => b.Similarity.CompareTo(a.Similarity));
        return matches.Count <= k ? matches : matches.GetRange(0, k);
    }

    public IReadOnlyList<SessionTopicCluster> Topics() =>
        _topics
            .OrderByDescending(t => t.Hits)
            .Select((t, i) => new SessionTopicCluster(i, t.RepresentativeText, t.Hits))
            .ToList();

    private double MaxSimilarityInternal(float[] unit)
    {
        var best = 0.0;
        for (var i = 0; i < _count; i++)
        {
            var sim = DotQuantized(unit, _ringVectors.AsSpan(i * _dims, _dims), _ringScales[i]);
            if (sim > best) best = sim;
        }

        foreach (var topic in _topics)
        {
            var sim = DotFloat(unit, topic.Centroid);
            if (sim > best) best = sim;
        }

        return Math.Clamp(best, -1.0, 1.0);
    }

    private void UpdateTopics(string text, float[] unit)
    {
        TopicCentroid? best = null;
        var bestSim = -1.0;
        foreach (var topic in _topics)
        {
            var sim = DotFloat(unit, topic.Centroid);
            if (sim > bestSim)
            {
                bestSim = sim;
                best = topic;
            }
        }

        if (best is not null && bestSim >= TopicAssignCosine)
        {
            best.Fold(unit);
            return;
        }

        if (_topics.Count < _maxTopics)
        {
            _topics.Add(new TopicCentroid(text, unit));
        }
        else if (best is not null)
        {
            best.Fold(unit);
        }
    }

    private static float QuantizeInto(float[] unit, Span<sbyte> dest)
    {
        var maxAbs = 0.0f;
        for (var i = 0; i < unit.Length; i++)
        {
            var a = MathF.Abs(unit[i]);
            if (a > maxAbs) maxAbs = a;
        }

        var scale = maxAbs <= 1e-7f ? 1.0f : maxAbs / 127.0f;
        var invScale = 1.0f / scale;
        for (var i = 0; i < unit.Length; i++)
        {
            dest[i] = (sbyte)Math.Clamp((int)MathF.Round(unit[i] * invScale), -127, 127);
        }

        return scale;
    }

    private static double DotQuantized(float[] unit, ReadOnlySpan<sbyte> quantized, float scale)
    {
        double dot = 0;
        for (var i = 0; i < unit.Length; i++)
        {
            dot += unit[i] * quantized[i];
        }

        return dot * scale;
    }

    private static double DotFloat(float[] a, float[] b)
    {
        double dot = 0;
        for (var i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    private static bool Normalize(ReadOnlySpan<float> input, out float[] unit)
    {
        unit = new float[input.Length];
        double sq = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var v = input[i];
            if (!float.IsFinite(v)) return false;
            unit[i] = v;
            sq += v * v;
        }

        var len = Math.Sqrt(sq);
        if (len <= 1e-9) return false;
        var inv = (float)(1.0 / len);
        for (var i = 0; i < unit.Length; i++) unit[i] *= inv;
        return true;
    }

    private sealed class TopicCentroid(string text, float[] initial)
    {
        public string RepresentativeText { get; } = text;
        public float[] Centroid { get; } = initial.ToArray();
        public int Hits { get; private set; } = 1;

        public void Fold(float[] unit)
        {
            var w = Math.Min(Hits, 24);
            double sq = 0;
            for (var i = 0; i < Centroid.Length; i++)
            {
                Centroid[i] = ((Centroid[i] * w) + unit[i]) / (w + 1);
                sq += Centroid[i] * Centroid[i];
            }

            Hits++;
            var len = Math.Sqrt(sq);
            if (len > 1e-9)
            {
                var inv = (float)(1.0 / len);
                for (var i = 0; i < Centroid.Length; i++) Centroid[i] *= inv;
            }
        }
    }
}
