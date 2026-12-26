namespace PoWatch.Shared.Services;

/// <summary>
/// What the camera reads from one face in view right now: pose-gated roll-aligned Beauty, quality-weighted
/// Age &amp; Presentation, plus blink rate (last minute), eye fatigue, iris gaze attention, smile (last few
/// seconds), concentration, talking, screen distance, geometric face shape, emotion mix and mood, and an
/// experimental camera heart rate.
/// </summary>
public sealed record FaceReadout(
    int Slot,
    string? Label,
    double? Beauty,
    string? AgeBand,
    double AgeConfidence,
    string? Presentation,
    double PresentationConfidence,
    int Readings,
    double? AgeYears = null,
    double? Symmetry = null,
    double? Golden = null,
    double? Thirds = null,
    double? Fifths = null,
    string? QualityLabel = null,
    double? AttentionShare = null,
    double? SmileScore = null,
    double? ConcentrationScore = null,
    double? BlinkRatePerMin = null,
    double? FatigueShare = null,
    bool IsTalking = false,
    double? TalkingShare = null,
    string? DistanceBand = null,
    string? FaceShape = null,
    double? HeadTiltDeg = null,
    double? FaceRatio = null,
    string? Emotion = null,
    double? EmotionConfidence = null,
    IReadOnlyList<double>? EmotionMix = null,
    double? Mood = null,
    double? HeartRateBpm = null,
    double? MaleLookingShare = null,
    FaceGeometryProfile? Features = null,
    FaceAppearanceReadout? Appearance = null,
    FaceExpressionsReadout? Expressions = null,
    FaceSocialReadout? Social = null,
    PulseTelemetry? Pulse = null,
    string? GazeTarget = null,
    double? GazeX = null,
    double? GazeY = null,
    double? FocusStreakSec = null,
    int GlanceAwayCount = 0,
    double? CenterX = null,
    double? CenterY = null,
    double? PallettScore = null,
    double? DuchenneScore = null,
    double? PortraitPoseScore = null,
    string? PortraitPoseLabel = null,
    double? FramingScore = null,
    string? FramingLabel = null)
{
    /// <summary>Mean of the φ, thirds and fifths proportion scores (0–1); null before any was read.</summary>
    public double? Proportions
    {
        get
        {
            var parts = new[] { Golden, Thirds, Fifths }.OfType<double>().ToList();
            return parts.Count == 0 ? null : Math.Round(parts.Average(), 3);
        }
    }

    public bool? Male => Presentation switch
    {
        "male" => true,
        "female" => false,
        _ => null,
    };
}

public sealed partial class FaceReadings
{
    public static readonly string[] AgeBands = ["0–2", "3–9", "10–19", "20–29", "30–39", "40–49", "50–59", "60–69", "70+"];
    public static readonly double[] AgeBandMiddles = [1, 6, 14.5, 24.5, 34.5, 44.5, 54.5, 64.5, 75];
    public static readonly string[] Presentations = ["female", "male"];

    /// <summary>The emotion classifier's classes, in the order face-reader-worker.js sends them.</summary>
    public static readonly string[] Emotions = ["happy", "neutral", "surprise", "sad", "angry", "fear", "disgust"];

    /// <summary>How pleasant each emotion reads, -1 to 1, for the 0–100 mood score (50 is neutral).</summary>
    private static readonly double[] EmotionValence = [1.0, 0.0, 0.2, -0.8, -1.0, -0.7, -0.9];

    public const double EmotionSmoothing = 0.4;

    /// <summary>Landmark frames (~2 per second) the blink rate is counted over: about a minute.</summary>
    public const int BlinkWindowFrames = 120;

    /// <summary>Frames before a blink rate is shown: about ten seconds.</summary>
    public const int MinBlinkFrames = 20;

    public const double MinPresentationConfidence = 0.8;
    public const double DescriptorMatchDistance = 0.2;
    public const double SwapDistance = 0.45;
    public const double BeautySmoothing = 0.2;
    public const int MeshValues = MediaPipeFace.MeshPoints * 2;

    private readonly FaceLabeler _labeler = new(DescriptorMatchDistance);
    private readonly SortedDictionary<int, Face> _faces = [];
    private readonly List<(int Slot, FaceFrameMetrics Metrics)> _lastFrame = [];
    private readonly Dictionary<string, int> _sessionGazeCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sessionAuCounts = new(StringComparer.Ordinal);
    private double _sessionLongestFocusSec;
    private int _sessionGlancesAway;
    private int _sessionMutualGazeCount;
    private int _sessionMultiFaceCount;
    private int _sessionExprTransitions;
    private double _sessionExprVelSum;
    private int _sessionExprVelCount;

    public int Labelled => _labeler.Count;
    public bool HasRead { get; private set; }

    /// <summary>Session-wide gaze target distribution (0–100%), sorted largest first.</summary>
    public Dictionary<string, double> SessionGazeTargetShares()
    {
        var total = _sessionGazeCounts.Values.Sum();
        if (total == 0) return [];
        return _sessionGazeCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => Math.Round((double)kv.Value / total * 100.0, 1));
    }

    public string? SessionDominantGazeTarget =>
        _sessionGazeCounts.Count == 0 ? null
            : _sessionGazeCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;

    public double? SessionLongestFocusStreakSec =>
        _sessionLongestFocusSec > 0 ? Math.Round(_sessionLongestFocusSec, 1) : null;

    public int SessionTotalGlancesAway => _sessionGlancesAway;

    public double? SessionMutualGazeShare =>
        _sessionMultiFaceCount == 0 ? null : Math.Round((double)_sessionMutualGazeCount / _sessionMultiFaceCount, 2);

    public List<string> SessionTopActionUnits(int max = 5) =>
        [.. _sessionAuCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(max).Select(kv => kv.Key)];

    public int SessionExpressionTransitions => _sessionExprTransitions;

    public double? SessionMeanExpressionVelocity =>
        _sessionExprVelCount == 0 ? null : Math.Round(_sessionExprVelSum / _sessionExprVelCount, 1);

    public IReadOnlyList<FaceReadout> InView =>
        [.. _faces.Select(pair => pair.Value.Readout(pair.Key))];

    /// <summary>The last landmark frame's per-face metrics, by slot (faces whose mesh could be analysed).</summary>
    public IReadOnlyList<(int Slot, FaceFrameMetrics Metrics)> LastFrame => _lastFrame;

    /// <summary>Current visual lip/jaw activity per face slot for audio–visual speaker attribution.</summary>
    public IReadOnlyList<(int Slot, double LipActivity, bool IsTalking)> LipActivities =>
        [.. _faces.Select(kv => (kv.Key, kv.Value.LatestLipActivity, kv.Value.IsTalking))];

    public void OnLandmarks(IReadOnlyList<double> slots, IReadOnlyList<double> meshes)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(meshes);
        _lastFrame.Clear();
        var seen = new HashSet<int>();
        var framePositions = new List<(int Slot, double CenterX, double YawDeg, double SmileScore, bool Looking, string GazeTarget)>();
        for (var i = 0; i < slots.Count; i++)
        {
            var offset = i * MeshValues;
            if (offset + MeshValues > meshes.Count || !double.IsFinite(slots[i])) break;
            var slot = (int)slots[i];
            seen.Add(slot);
            if (!_faces.TryGetValue(slot, out var face)) _faces[slot] = face = new Face();

            var metrics = FaceMetrics.Analyze(meshes, offset);
            if (metrics is { } m)
            {
                var prevGlances = face.GlanceAwayCount;
                face.ObserveMetrics(m);
                _sessionGazeCounts[m.GazeTarget] = _sessionGazeCounts.GetValueOrDefault(m.GazeTarget) + 1;
                if (face.GlanceAwayCount > prevGlances) _sessionGlancesAway++;
                if (face.FocusStreakSec > _sessionLongestFocusSec) _sessionLongestFocusSec = face.FocusStreakSec;
                _lastFrame.Add((slot, m));
                var cx = (meshes[offset + (234 * 2)] + meshes[offset + (454 * 2)]) * 0.5;
                var cy = (meshes[offset + (10 * 2) + 1] + meshes[offset + (152 * 2) + 1]) * 0.5;
                face.CenterX = double.IsFinite(cx) ? Math.Clamp(cx, 0, 1) : null;
                face.CenterY = double.IsFinite(cy) ? Math.Clamp(cy, 0, 1) : null;
                framePositions.Add((slot, cx, m.YawDeg, m.SmileScore, m.LookingAtScreen, m.GazeTarget));
                // Pose- and neutral-mouth-gated, roll-aligned Beauty & Geometry scoring (falls back on first frame so a score appears promptly).
                var allowBeauty = face.Beauty is null || (m.IsFrontal && m.IsNeutralMouth);
                if (allowBeauty && m.AlignedIbug68 is { } aligned && FaceGeometry.Read(aligned) is { } score)
                {
                    face.Beauty = face.Beauty is { } shown
                        ? shown + (BeautySmoothing * (score.Beauty - shown))
                        : score.Beauty;
                    face.Symmetry = score.Symmetry;
                    face.Golden = score.Golden;
                    face.Thirds = score.Thirds;
                    face.Fifths = score.Fifths;
                }
                var allowFeatures = face.Features is null
                    || (face.Features.FacialDepthScore is null && face.LastDepths is not null)
                    || (m.IsFrontal && m.IsNeutralMouth);
                if (allowFeatures && FaceFeatures.AnalyzeGeometry(meshes, offset, face.LastDepths, 0, m.SmileScore) is { } geom)
                {
                    face.ObserveFeatures(geom);
                }
                else if (face.Features is not null && m.SmileScore >= 25
                    && FaceFeatures.AnalyzeGeometry(meshes, offset, face.LastDepths, 0, m.SmileScore) is { } smileGeom)
                {
                    face.UpdateSmileLift(smileGeom.SmileLiftSide);
                }
            }
            else if (MediaPipeFace.ToIbug68(meshes, offset) is { } points && FaceGeometry.Read(points) is { } score)
            {
                var cx = (meshes[offset + (234 * 2)] + meshes[offset + (454 * 2)]) * 0.5;
                var cy = (meshes[offset + (10 * 2) + 1] + meshes[offset + (152 * 2) + 1]) * 0.5;
                face.CenterX = double.IsFinite(cx) ? Math.Clamp(cx, 0, 1) : null;
                face.CenterY = double.IsFinite(cy) ? Math.Clamp(cy, 0, 1) : null;
                face.Beauty = face.Beauty is { } shown
                    ? shown + (BeautySmoothing * (score.Beauty - shown))
                    : score.Beauty;
                face.Symmetry = score.Symmetry;
                face.Golden = score.Golden;
                face.Thirds = score.Thirds;
                face.Fifths = score.Fifths;
            }
        }
        if (framePositions.Count >= 2)
        {
            framePositions.Sort((a, b) => a.CenterX.CompareTo(b.CenterX));
            var smilingCount = framePositions.Count(p => p.SmileScore >= 35);
            var sharedSmile = smilingCount >= 2;
            var facingEachOther = false;
            for (var i = 0; i < framePositions.Count - 1; i++)
            {
                // Left face turned right (+yaw) and right face turned left (-yaw) => facing each other.
                if (framePositions[i].YawDeg >= 10 && framePositions[i + 1].YawDeg <= -10)
                {
                    facingEachOther = true;
                    break;
                }
            }
            var facingLabel = facingEachOther
                ? "Facing each other"
                : framePositions.All(p => p.Looking) ? "Facing screen" : "Looking away";
            var mutualGaze = facingEachOther
                || framePositions.All(p => p.GazeTarget is "Camera" or "Screen");
            _sessionMultiFaceCount++;
            if (mutualGaze) _sessionMutualGazeCount++;
            foreach (var pos in framePositions)
            {
                if (_faces.TryGetValue(pos.Slot, out var face))
                    face.ObserveSocial(facingLabel, sharedSmile, mutualGaze);
            }
        }
        foreach (var gone in _faces.Keys.Where(slot => !seen.Contains(slot)).ToList()) _faces.Remove(gone);
    }

    /// <summary>Per-slot 478 MediaPipe z-depth values in frame-width units for 3D nose bridge and facial convexity.</summary>
    public void OnDepths(IReadOnlyList<double> slots, IReadOnlyList<double> depths)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(depths);
        for (var i = 0; i < slots.Count; i++)
        {
            var offset = i * MediaPipeFace.MeshPoints;
            if (offset + MediaPipeFace.MeshPoints > depths.Count || !double.IsFinite(slots[i])) break;
            if (_faces.TryGetValue((int)slots[i], out var face))
                face.SetDepths(depths, offset);
        }
    }

    /// <summary>Per-slot 20-value pixel &amp; heuristic appearance vector from face-overlay.js.</summary>
    public void OnAppearance(IReadOnlyList<double> slots, IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(values);
        for (var i = 0; i < slots.Count; i++)
        {
            var offset = i * FaceFeatures.AppearanceStride;
            if (offset + FaceFeatures.AppearanceStride > values.Count || !double.IsFinite(slots[i])) break;
            if (_faces.TryGetValue((int)slots[i], out var face)
                && FaceFeatures.AnalyzeAppearance(values, offset) is { } sample)
            {
                face.ObserveAppearance(sample);
            }
        }
    }

    /// <summary>
    /// Per slot [smile, browDown, blink, jawOpen, eyeWide], optionally [5]=blinks counted on every landmarker
    /// frame, and optionally [6..16]=extended ARKit blendshapes (squint, L/R smile, L/R blink, L/R/inner brow up,
    /// mouth pucker, cheek puff, 52-channel RMS energy).
    /// </summary>
    public void OnBlendshapes(IReadOnlyList<double> slots, IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(values);
        if (slots.Count == 0) return;
        var stride = values.Count / slots.Count;
        if (stride < 5) return;
        for (var i = 0; i < slots.Count; i++)
        {
            var at = i * stride;
            if (_faces.TryGetValue((int)slots[i], out var face))
            {
                face.ObserveBlendshapes(values[at], values[at + 1], values[at + 2], values[at + 3], values[at + 4],
                    stride >= 6 ? values[at + 5] : null);
                if (stride >= 17)
                {
                    face.ObserveExtendedBlendshapes(
                        values[at],
                        values[at + 6],
                        values[at + 7],
                        values[at + 8],
                        values[at + 9],
                        values[at + 10],
                        values[at + 11],
                        values[at + 12],
                        values[at + 13],
                        values[at + 14],
                        values[at + 15],
                        values[at + 16]);
                }
                if (stride >= 29)
                {
                    var prevTrans = face.ExpressionTransitions;
                    var prevVelCount = face.ExpressionVelocityCount;
                    face.ObserveFullBlendshapes(
                        values[at + 17], values[at + 18], values[at + 19], values[at + 20],
                        values[at + 21], values[at + 22], values[at + 23], values[at + 24],
                        values[at + 25], values[at + 26], values[at + 27], values[at + 28],
                        values[at], values[at + 1], values[at + 4], values[at + 3],
                        values[at + 6], Math.Max(Math.Max(values[at + 11], values[at + 12]), values[at + 13]));
                    if (face.ExpressionTransitions > prevTrans) _sessionExprTransitions++;
                    if (face.ExpressionVelocityCount > prevVelCount && face.LastExpressionVelocity is { } vel)
                    {
                        _sessionExprVelSum += vel;
                        _sessionExprVelCount++;
                    }
                    foreach (var au in face.LatestActiveAus)
                        _sessionAuCounts[au] = _sessionAuCounts.GetValueOrDefault(au) + 1;
                }
            }
        }
    }

    /// <summary>
    /// Skin colour samples for the heart rate: per slot a count, then that many [seconds, r, g, b]
    /// samples, all slots' samples one after another.
    /// </summary>
    public void OnPulse(IReadOnlyList<double> slots, IReadOnlyList<double> counts, IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(samples);
        var at = 0;
        for (var i = 0; i < slots.Count && i < counts.Count; i++)
        {
            var count = (int)counts[i];
            if (count < 0 || at + (count * 4) > samples.Count) return;
            if (_faces.TryGetValue((int)slots[i], out var face))
            {
                for (var k = 0; k < count; k++)
                {
                    var o = at + (k * 4);
                    face.Pulse.Add(samples[o], samples[o + 1], samples[o + 2], samples[o + 3]);
                }
                if (count > 0) face.Pulse.Estimate();
            }
            at += count * 4;
        }
    }

    /// <summary>
    /// Multi-ROI skin colour samples for the optical pulse estimator: per slot a count, then that many
    /// 15-value samples [t, fhR, fhG, fhB, fhGlare, lcR, lcG, lcB, lcGlare, rcR, rcG, rcB, rcGlare, motion, yawDeg].
    /// </summary>
    public void OnPulseMultiRoi(IReadOnlyList<double> slots, IReadOnlyList<double> counts, IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(samples);
        const int stride = 15;
        var at = 0;
        for (var i = 0; i < slots.Count && i < counts.Count; i++)
        {
            var count = (int)counts[i];
            if (count < 0 || at + (count * stride) > samples.Count) return;
            if (_faces.TryGetValue((int)slots[i], out var face))
            {
                for (var k = 0; k < count; k++)
                {
                    var o = at + (k * stride);
                    face.Pulse.AddMultiRoi(
                        samples[o],
                        samples[o + 1], samples[o + 2], samples[o + 3], samples[o + 4],
                        samples[o + 5], samples[o + 6], samples[o + 7], samples[o + 8],
                        samples[o + 9], samples[o + 10], samples[o + 11], samples[o + 12],
                        samples[o + 13], samples[o + 14]);
                }
                if (count > 0) face.Pulse.Estimate();
            }
            at += count * stride;
        }
    }

    /// <summary>Feeds normalized shoulder Y from MediaPipe Pose into the active face's optical respiration estimator.</summary>
    public void OnShoulderRise(double seconds, double normalizedShoulderY, int? targetSlot = null)
    {
        if (_faces.Count == 0) return;
        if (targetSlot is { } slot && _faces.TryGetValue(slot, out var target))
        {
            target.Pulse.AddShoulderRise(seconds, normalizedShoulderY);
            return;
        }
        if (_faces.Count == 1)
        {
            _faces.Values.First().Pulse.AddShoulderRise(seconds, normalizedShoulderY);
        }
    }

    public bool OnReading(int slot, IReadOnlyList<double> age, IReadOnlyList<double> presentation, IReadOnlyList<float> descriptor,
        IReadOnlyList<double>? emotion = null, IReadOnlyList<double>? style = null)
    {
        ArgumentNullException.ThrowIfNull(age);
        ArgumentNullException.ThrowIfNull(presentation);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!_faces.TryGetValue(slot, out var face)) return false;

        if (face.Label is { } held && _labeler.DistanceTo(held, descriptor) > SwapDistance)
            _faces[slot] = face = new Face();

        var weight = Math.Clamp(face.LastQuality, 0.15, 1.0);
        face.Age.Add(age, weight);
        face.Presentation.Add(presentation, weight);
        face.RecordExpectedAge(age);
        if (emotion is not null) face.ObserveEmotion(emotion);
        if (style is { Count: FaceFeatures.StyleVectorLength }) face.ObserveStyle(style, weight);

        if (face.Label is null)
        {
            var inView = _faces.Values.Where(f => f != face && f.Label is not null).Select(f => f.Label!).ToList();
            face.Label = _labeler.Observe(descriptor, inView)?.Label;
        }
        else
        {
            _labeler.Learn(face.Label, descriptor);
        }
        face.Readings++;
        HasRead = true;
        return true;
    }

}
