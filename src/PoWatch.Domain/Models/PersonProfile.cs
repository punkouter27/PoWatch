namespace PoWatch.Domain.Models;

/// <summary>Running face and body appearance totals for one persistent anonymous person profile.</summary>
public sealed record PersonProfileStats
{
    public int FaceSamples { get; init; }
    public double BeautySum { get; init; }
    /// <summary>How many readings carried a beauty score (0 on profiles saved before this was counted).</summary>
    public int BeautyCount { get; init; }
    public double? BeautyLow { get; init; }
    public double? BeautyHigh { get; init; }
    public double SymmetrySum { get; init; }
    public int SymmetryCount { get; init; }
    public double GoldenSum { get; init; }
    public int GoldenCount { get; init; }
    public double ThirdsSum { get; init; }
    public int ThirdsCount { get; init; }
    public double FifthsSum { get; init; }
    public int FifthsCount { get; init; }
    public double AgeSum { get; init; }
    public int AgeCount { get; init; }
    public string? AgeBand { get; init; }
    public string? Presentation { get; init; }
    public string? FaceShape { get; init; }
    public double AttentionSum { get; init; }
    public int AttentionCount { get; init; }
    public double SmileSum { get; init; }
    public int SmileCount { get; init; }
    public double ConcentrationSum { get; init; }
    public int ConcentrationCount { get; init; }
    public double BlinkRateSum { get; init; }
    public int BlinkRateCount { get; init; }
    public double FatigueSum { get; init; }
    public int FatigueCount { get; init; }
    public double TalkingSum { get; init; }
    public int TalkingCount { get; init; }
    public string? DistanceBand { get; init; }
    public double MoodSum { get; init; }
    public int MoodCount { get; init; }
    public string? Emotion { get; init; }
    public double HeartRateSum { get; init; }
    public int HeartRateCount { get; init; }

    public int BodySamples { get; init; }
    public double UprightSum { get; init; }
    public int UprightCount { get; init; }
    public double EnergySum { get; init; }
    public int EnergyCount { get; init; }
    public double OpenPostureSum { get; init; }
    public int OpenPostureCount { get; init; }
    public double ArmBalanceSum { get; init; }
    public int ArmBalanceCount { get; init; }
    public double LegBalanceSum { get; init; }
    public int LegBalanceCount { get; init; }
    public double ShoulderTiltSum { get; init; }
    public int ShoulderTiltCount { get; init; }

    /// <summary>How often each face shape, emotion, age band, presentation and distance was read, so the most common one is shown, not the last.</summary>
    public Dictionary<string, int> FaceShapeVotes { get; init; } = [];
    public Dictionary<string, int> EmotionVotes { get; init; } = [];
    public Dictionary<string, int> AgeBandVotes { get; init; } = [];
    public Dictionary<string, int> PresentationVotes { get; init; } = [];
    public Dictionary<string, int> DistanceBandVotes { get; init; } = [];

    // Persisted stable facial geometry, colour/style, and expression totals & votes.
    public double CanthalTiltSum { get; init; }
    public int CanthalTiltCount { get; init; }
    public double LipRatioSum { get; init; }
    public int LipRatioCount { get; init; }
    public double NasalIndexSum { get; init; }
    public int NasalIndexCount { get; init; }
    public double JawTaperSum { get; init; }
    public int JawTaperCount { get; init; }
    public double JawAngleSum { get; init; }
    public int JawAngleCount { get; init; }
    public double FwhrSum { get; init; }
    public int FwhrCount { get; init; }
    public double FacialDepthSum { get; init; }
    public int FacialDepthCount { get; init; }
    public double EyeSymmetrySum { get; init; }
    public int EyeSymmetryCount { get; init; }
    public double BrowSymmetrySum { get; init; }
    public int BrowSymmetryCount { get; init; }
    public double MouthSymmetrySum { get; init; }
    public int MouthSymmetryCount { get; init; }
    public double JawSymmetrySum { get; init; }
    public int JawSymmetryCount { get; init; }
    public double EyewearShareSum { get; init; }
    public int EyewearShareCount { get; init; }
    public double DuchenneSmileSum { get; init; }
    public int DuchenneSmileCount { get; init; }
    public double ExpressivenessSum { get; init; }
    public int ExpressivenessCount { get; init; }
    public double PallettSum { get; init; }
    public int PallettCount { get; init; }
    public double PortraitPoseSum { get; init; }
    public int PortraitPoseCount { get; init; }
    public double FramingSum { get; init; }
    public int FramingCount { get; init; }

    public string? EyeColorHex { get; init; }
    public string? HairColorHex { get; init; }
    public string? SkinHex { get; init; }

    public Dictionary<string, int> CanthalTiltVotes { get; init; } = [];
    public Dictionary<string, int> EyeSpacingVotes { get; init; } = [];
    public Dictionary<string, int> EyeShapeVotes { get; init; } = [];
    public Dictionary<string, int> BrowArchVotes { get; init; } = [];
    public Dictionary<string, int> LipFullnessVotes { get; init; } = [];
    public Dictionary<string, int> CupidsBowVotes { get; init; } = [];
    public Dictionary<string, int> NoseWidthVotes { get; init; } = [];
    public Dictionary<string, int> NoseBridgeVotes { get; init; } = [];
    public Dictionary<string, int> JawLabelVotes { get; init; } = [];
    public Dictionary<string, int> ChinShapeVotes { get; init; } = [];
    public Dictionary<string, int> CheekboneHeightVotes { get; init; } = [];
    public Dictionary<string, int> EyeColorVotes { get; init; } = [];
    public Dictionary<string, int> HairColorVotes { get; init; } = [];
    public Dictionary<string, int> HairLengthVotes { get; init; } = [];
    public Dictionary<string, int> FringeVotes { get; init; } = [];
    public Dictionary<string, int> FacialHairVotes { get; init; } = [];
    public Dictionary<string, int> EyewearVotes { get; init; } = [];
    public Dictionary<string, int> HeadwearVotes { get; init; } = [];
    public Dictionary<string, int> UndertoneVotes { get; init; } = [];
    public Dictionary<string, int> PreferredSideVotes { get; init; } = [];
}

/// <summary>
/// One anonymous face-matched person ("Person 1", "Person 2", …) persisted in Azure Table Storage so
/// subsequent sessions recognise them even in different clothes and carry their face/body appearance stats.
/// </summary>
public sealed record PersonProfile
{
    public const double MatchDistance = 0.25;

    /// <summary>
    /// A settled person (named, and confirmed often enough) matches at this looser distance, so the camera
    /// stops splitting them into new "Person N" cards that have to be merged by hand.
    /// </summary>
    public const double SettledMatchDistance = 0.35;

    /// <summary>A face slot already matched to someone this session stays theirs up to this distance.</summary>
    public const double StickyMatchDistance = 0.40;

    /// <summary>Merges ("Same as") into a named person before they count as settled.</summary>
    public const int ConfirmationsToSettle = 3;

    /// <summary>Face readings after which a named person counts as settled without any merges.</summary>
    public const int DescriptorsToSettle = 40;

    /// <summary>Distinct looks kept per person (different light, angle, glasses), matched alongside the mean.</summary>
    public const int MaxExemplars = 8;

    /// <summary>A reading this far from every kept look is a new look worth keeping.</summary>
    public const double ExemplarNovelty = 0.12;

    public const int MaxProfiles = 100;

    /// <summary>Other people kept in <see cref="SeenWith"/>.</summary>
    public const int MaxSeenWith = 64;

    /// <summary>Two people whose looks are within this distance are offered on /people as a possible duplicate.</summary>
    public const double SuggestMergeDistance = 0.45;

    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required int Number { get; init; }
    public string? CustomName { get; init; }
    public string? ThumbnailDataUrl { get; init; }
    public required float[] Descriptor { get; init; }
    public int DescriptorCount { get; init; }

    /// <summary>Distinct looks of this person, newest last (at most <see cref="MaxExemplars"/>).</summary>
    public IReadOnlyList<float[]> Exemplars { get; init; } = [];

    /// <summary>How many times someone was merged into this person: each one teaches the matcher a look it missed.</summary>
    public int Confirmations { get; init; }
    public int SessionsSeen { get; init; }
    public Guid LastSessionId { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public PersonProfileStats Stats { get; init; } = new();

    /// <summary>
    /// People seen in the same frame as this one. Two people seen together are never the same person, so
    /// they are never offered as a duplicate to merge.
    /// </summary>
    public IReadOnlyList<string> SeenWith { get; init; } = [];

    public string DisplayName => !string.IsNullOrWhiteSpace(CustomName) ? CustomName.Trim() : $"Person #{Number}";

    /// <summary>Named and confirmed enough that the matcher trusts it at <see cref="SettledMatchDistance"/>.</summary>
    public bool IsSettled => !string.IsNullOrWhiteSpace(CustomName)
        && (Confirmations >= ConfirmationsToSettle || DescriptorCount >= DescriptorsToSettle);

    /// <summary>The distance this person may be matched at.</summary>
    public double MatchThreshold => IsSettled ? SettledMatchDistance : MatchDistance;

    /// <summary>Nearest distance between any look of this person and any look of <paramref name="other"/>.</summary>
    public double DistanceTo(PersonProfile other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var best = DistanceTo(other.Descriptor);
        foreach (var e in other.Exemplars) best = Math.Min(best, DistanceTo(e));
        return best;
    }

    /// <summary>Adds people to <paramref name="current"/>, newest kept past <see cref="MaxSeenWith"/>.</summary>
    public static IReadOnlyList<string> AddSeenWith(IReadOnlyList<string> current, IEnumerable<string> ids)
    {
        var list = current.ToList();
        foreach (var id in ids)
        {
            if (list.Contains(id, StringComparer.Ordinal)) continue;
            list.Add(id);
        }
        return list.Count > MaxSeenWith ? list[^MaxSeenWith..] : list;
    }

    /// <summary>Nearest distance from a unit descriptor to this person's mean or any of their kept looks.</summary>
    public double DistanceTo(IReadOnlyList<float> unit)
    {
        var best = CosineDistance(Descriptor, unit);
        foreach (var e in Exemplars) best = Math.Min(best, CosineDistance(e, unit));
        return best;
    }

    /// <summary>
    /// Adds the looks in <paramref name="incoming"/> that differ from every look already kept; the oldest
    /// drop off past <see cref="MaxExemplars"/>.
    /// </summary>
    public static IReadOnlyList<float[]> AddExemplars(IReadOnlyList<float[]> current, IEnumerable<float[]> incoming)
    {
        var list = current.ToList();
        foreach (var look in incoming)
        {
            if (look.Length == 0 || (list.Count > 0 && list[0].Length != look.Length)) continue;
            if (list.Any(e => CosineDistance(e, look) < ExemplarNovelty)) continue;
            list.Add(look);
        }
        return list.Count > MaxExemplars ? list[^MaxExemplars..] : list;
    }

    /// <summary>Adds one vote for <paramref name="value"/> (ignored when blank).</summary>
    public static Dictionary<string, int> Vote(Dictionary<string, int>? votes, string? value)
    {
        var current = votes ?? [];
        if (string.IsNullOrWhiteSpace(value)) return current;
        var next = new Dictionary<string, int>(current, StringComparer.Ordinal);
        next[value] = next.GetValueOrDefault(value) + 1;
        return next;
    }

    /// <summary>Sums two vote tallies.</summary>
    public static Dictionary<string, int> Votes(Dictionary<string, int>? a, Dictionary<string, int>? b)
    {
        var next = new Dictionary<string, int>(a ?? [], StringComparer.Ordinal);
        if (b is not null)
        {
            foreach (var (k, v) in b) next[k] = next.GetValueOrDefault(k) + v;
        }
        return next;
    }

    /// <summary>
    /// The most-read value. <paramref name="latest"/> (the last read) wins a tie, and stands alone on
    /// profiles saved before votes were kept.
    /// </summary>
    public static string? MostCommon(Dictionary<string, int>? votes, string? latest)
    {
        if (votes is null || votes.Count == 0) return latest;
        var top = votes.Values.Max();
        if (latest is not null && votes.GetValueOrDefault(latest) == top) return latest;
        return votes.Where(kv => kv.Value == top).Select(kv => kv.Key).Min(StringComparer.Ordinal);
    }

    /// <summary>Cosine distance in [0, 2]; returns 2 if lengths differ or either vector is zero.</summary>
    public static double CosineDistance(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count == 0 || a.Count != b.Count) return 2;
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        var denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom <= 1e-9 ? 2 : Math.Clamp(1.0 - (dot / denom), 0, 2);
    }

    public static float[] Normalize(IReadOnlyList<float> v)
    {
        double norm = 0;
        for (var i = 0; i < v.Count; i++) norm += v[i] * v[i];
        var len = Math.Sqrt(norm);
        var result = new float[v.Count];
        if (len <= 1e-9) return result;
        for (var i = 0; i < v.Count; i++) result[i] = (float)(v[i] / len);
        return result;
    }

    public static float[] Blend(float[] current, int currentCount, IReadOnlyList<float> incoming, int incomingCount = 1)
    {
        if (current.Length != incoming.Count) return Normalize(incoming);
        var wCur = Math.Clamp(currentCount, 1, 20);
        var wInc = Math.Clamp(incomingCount, 1, 20);
        var total = wCur + wInc;
        var blended = new float[current.Length];
        for (var i = 0; i < current.Length; i++)
            blended[i] = ((current[i] * wCur) + (incoming[i] * wInc)) / total;
        return Normalize(blended);
    }
}
