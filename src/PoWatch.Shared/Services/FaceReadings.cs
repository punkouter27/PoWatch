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
    PulseTelemetry? Pulse = null)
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

public sealed class FaceReadings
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

    public int Labelled => _labeler.Count;
    public bool HasRead { get; private set; }

    public IReadOnlyList<FaceReadout> InView =>
        [.. _faces.Select(pair => pair.Value.Readout(pair.Key))];

    /// <summary>The last landmark frame's per-face metrics, by slot (faces whose mesh could be analysed).</summary>
    public IReadOnlyList<(int Slot, FaceFrameMetrics Metrics)> LastFrame => _lastFrame;

    public void OnLandmarks(IReadOnlyList<double> slots, IReadOnlyList<double> meshes)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(meshes);
        _lastFrame.Clear();
        var seen = new HashSet<int>();
        var framePositions = new List<(int Slot, double CenterX, double YawDeg, double SmileScore, bool Looking)>();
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
                face.ObserveMetrics(m);
                _lastFrame.Add((slot, m));
                var cx = (meshes[offset + (234 * 2)] + meshes[offset + (454 * 2)]) * 0.5;
                framePositions.Add((slot, cx, m.YawDeg, m.SmileScore, m.LookingAtScreen));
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
            foreach (var pos in framePositions)
            {
                if (_faces.TryGetValue(pos.Slot, out var face))
                    face.ObserveSocial(facingLabel, sharedSmile);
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

    private sealed class Face
    {
        private readonly Queue<double> _mouthWindow = new();
        private readonly List<double> _ageEstimates = [];
        private readonly Queue<int> _blinkWindow = new();
        private readonly Queue<double> _energyWindow = new();
        private readonly Dictionary<string, int> _eyeColorVotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _hairColorVotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _undertoneVotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _hairLengthHints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _fringeHints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _facialHairHints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _eyewearHints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _headwearHints = new(StringComparer.Ordinal);
        private readonly WeightedProbabilities _eyewearModel = new(FaceFeatures.EyewearClasses.Length);
        private readonly WeightedProbabilities _facialHairModel = new(FaceFeatures.FacialHairClasses.Length);
        private readonly WeightedProbabilities _headwearModel = new(FaceFeatures.HeadwearClasses.Length);
        private readonly WeightedProbabilities _hairLengthModel = new(FaceFeatures.HairLengthClasses.Length);
        private readonly WeightedProbabilities _fringeModel = new(FaceFeatures.FringeClasses.Length);

        private double[]? _emotion;
        private double[]? _lastDepths;
        private int? _countedBlinks;
        private double? _smileNow;
        private double? _ratio;
        private int _frames;
        private int _lookingFrames;
        private int _closedFrames;
        private int _talkingFrames;
        private int _blinks;
        private bool _wasClosed;
        private double _concSum;

        // Appearance accumulators
        private string? _eyeHex;
        private double? _limbalScore;
        private string? _hairHex;
        private string? _skinHex;
        private double? _lightingEv;
        private string? _lightingLabel;
        private double? _glareShare;
        private int _eyewearFrames;
        private int _eyewearOnFrames;
        private bool _hasAppearance;
        private bool _styleModelReady;

        // Dynamic expression & gesture accumulators
        private string _smileType = "Neutral";
        private int _smilingFrames;
        private int _duchenneFrames;
        private bool _wasSmirk;
        private bool _wasWink;
        private bool _wasBrowRaise;
        private bool _wasLipPurse;
        private bool _wasCheekPuff;
        private int _smirkCount;
        private int _winkCount;
        private int _browRaiseCount;
        private int _lipPurseCount;
        private int _cheekPuffCount;
        private string? _activeQuirk;
        private bool _hasExpressions;

        // Head motion (nods, shakes, preferred side)
        private double _yawSum;
        private double? _prevPitch;
        private double? _prevYaw;
        private int _pitchDir;
        private int _yawDir;
        private double _pitchExtreme;
        private double _yawExtreme;
        private int _nodCount;
        private int _shakeCount;

        // Multi-face social accumulators
        private int _multiFaceFrames;
        private int _sharedSmileFrames;
        private string? _socialFacing;

        public string? Label { get; set; }
        public double? Beauty { get; set; }
        public double? Symmetry { get; set; }
        public double? Golden { get; set; }
        public double? Thirds { get; set; }
        public double? Fifths { get; set; }
        public FaceGeometryProfile? Features { get; private set; }
        public IReadOnlyList<double>? LastDepths => _lastDepths;
        public double LastQuality { get; private set; } = 1.0;
        public string? QualityLabel { get; private set; }
        public string? DistanceBand { get; private set; }
        public string? FaceShape { get; private set; }
        public double? HeadTiltDeg { get; private set; }
        public bool IsTalking { get; private set; }
        public int Readings { get; set; }

        public WeightedProbabilities Age { get; } = new(AgeBands.Length);
        public WeightedProbabilities Presentation { get; } = new(Presentations.Length);
        public PulseEstimator Pulse { get; } = new();

        /// <summary>Blinks so far: face-overlay.js's count from every landmarker frame when it sends one, else this side's.</summary>
        private int BlinkCount => _countedBlinks ?? _blinks;

        public void SetDepths(IReadOnlyList<double> depths, int offset)
        {
            _lastDepths ??= new double[MediaPipeFace.MeshPoints];
            for (var i = 0; i < MediaPipeFace.MeshPoints; i++) _lastDepths[i] = depths[offset + i];
        }

        public void ObserveFeatures(FaceGeometryProfile next)
        {
            if (Features is not { } prev)
            {
                Features = next;
                return;
            }
            const double a = 0.25;
            static double Blend(double oldVal, double newVal) => oldVal + (a * (newVal - oldVal));
            var tilt = Math.Round(Blend(prev.CanthalTiltDeg, next.CanthalTiltDeg), 1);
            var tiltLabel = tilt > 2.5 ? "Positive" : tilt < -2.0 ? "Negative" : "Neutral";
            var depth = next.FacialDepthScore is { } nd
                ? (prev.FacialDepthScore is { } od ? Math.Round(Blend(od, nd), 0) : nd)
                : prev.FacialDepthScore;
            var depthLabel = depth is { } d
                ? (d >= 65 ? "Sculpted" : d <= 35 ? "Flat" : "Balanced")
                : prev.FacialDepthLabel;

            Features = next with
            {
                CanthalTiltDeg = tilt,
                CanthalTiltLabel = tiltLabel,
                EyeSpacingRatio = Math.Round(Blend(prev.EyeSpacingRatio, next.EyeSpacingRatio), 2),
                LipRatio = Math.Round(Blend(prev.LipRatio, next.LipRatio), 2),
                LipFullnessRatio = Math.Round(Blend(prev.LipFullnessRatio, next.LipFullnessRatio), 2),
                PhiltrumToChinRatio = Math.Round(Blend(prev.PhiltrumToChinRatio, next.PhiltrumToChinRatio), 2),
                NasalIndex = Math.Round(Blend(prev.NasalIndex, next.NasalIndex), 2),
                JawTaperRatio = Math.Round(Blend(prev.JawTaperRatio, next.JawTaperRatio), 2),
                JawAngleDeg = Math.Round(Blend(prev.JawAngleDeg, next.JawAngleDeg), 0),
                Fwhr = Math.Round(Blend(prev.Fwhr, next.Fwhr), 2),
                MidfaceRatio = Math.Round(Blend(prev.MidfaceRatio, next.MidfaceRatio), 2),
                EyeSymmetry = Math.Round(Blend(prev.EyeSymmetry, next.EyeSymmetry), 3),
                BrowSymmetry = Math.Round(Blend(prev.BrowSymmetry, next.BrowSymmetry), 3),
                NoseSymmetry = Math.Round(Blend(prev.NoseSymmetry, next.NoseSymmetry), 3),
                MouthSymmetry = Math.Round(Blend(prev.MouthSymmetry, next.MouthSymmetry), 3),
                JawSymmetry = Math.Round(Blend(prev.JawSymmetry, next.JawSymmetry), 3),
                SmileLiftSide = next.SmileLiftSide != "Even" ? next.SmileLiftSide : prev.SmileLiftSide,
                FacialDepthScore = depth,
                FacialDepthLabel = depthLabel,
            };
        }

        public void UpdateSmileLift(string side)
        {
            if (Features is { } prev && side != "Even") Features = prev with { SmileLiftSide = side };
        }

        public void ObserveMetrics(FaceFrameMetrics m)
        {
            _frames++;
            LastQuality = m.Quality;
            QualityLabel = m.QualityLabel;
            DistanceBand = m.DistanceBand;
            FaceShape = m.FaceShape;
            HeadTiltDeg = m.RollDeg;
            _yawSum += m.YawDeg;
            TrackHeadGesture(m.PitchDeg, m.YawDeg);
            if (m.LookingAtScreen) _lookingFrames++;
            if (m.EyesClosed) _closedFrames++;
            if (m.EyesClosed && !_wasClosed) _blinks++;
            _wasClosed = m.EyesClosed;
            _blinkWindow.Enqueue(BlinkCount);
            if (_blinkWindow.Count > BlinkWindowFrames + 1) _blinkWindow.Dequeue();
            _smileNow = _smileNow is { } smile ? smile + (0.3 * (m.SmileScore - smile)) : m.SmileScore;
            if (m.LengthToWidth > 0) _ratio = m.LengthToWidth;
            _concSum += m.ConcentrationScore;
            _mouthWindow.Enqueue(m.MouthOpen);
            if (_mouthWindow.Count > 6) _mouthWindow.Dequeue();
            if (_mouthWindow.Count >= 3)
            {
                var mean = _mouthWindow.Average();
                var spread = _mouthWindow.Max() - _mouthWindow.Min();
                IsTalking = mean > 0.035 && spread > 0.025;
                if (IsTalking) _talkingFrames++;
            }
        }

        private void TrackHeadGesture(double pitch, double yaw)
        {
            if (_prevPitch is { } pp)
            {
                var dp = pitch - pp;
                if (Math.Abs(dp) >= 2.0)
                {
                    var dir = dp > 0 ? 1 : -1;
                    if (_pitchDir != 0 && dir != _pitchDir && Math.Abs(pitch - _pitchExtreme) >= 6.0)
                    {
                        _nodCount++;
                        _pitchExtreme = pitch;
                    }
                    else if (_pitchDir == 0)
                    {
                        _pitchExtreme = pp;
                    }
                    _pitchDir = dir;
                }
            }
            else
            {
                _pitchExtreme = pitch;
            }
            _prevPitch = pitch;

            if (_prevYaw is { } py)
            {
                var dy = yaw - py;
                if (Math.Abs(dy) >= 2.5)
                {
                    var dir = dy > 0 ? 1 : -1;
                    if (_yawDir != 0 && dir != _yawDir && Math.Abs(yaw - _yawExtreme) >= 8.0)
                    {
                        _shakeCount++;
                        _yawExtreme = yaw;
                    }
                    else if (_yawDir == 0)
                    {
                        _yawExtreme = py;
                    }
                    _yawDir = dir;
                }
            }
            else
            {
                _yawExtreme = yaw;
            }
            _prevYaw = yaw;
        }

        public void ObserveAppearance(FaceAppearanceSample s)
        {
            _hasAppearance = true;
            if (s.EyeColorLabel is { } ec) Vote(_eyeColorVotes, ec);
            if (s.EyeColorHex is { } eh) _eyeHex = eh;
            if (s.LimbalRingScore is { } lr) _limbalScore = _limbalScore is { } prev ? Math.Round(prev + (0.25 * (lr - prev)), 0) : lr;
            if (s.HairColorLabel is { } hc) Vote(_hairColorVotes, hc);
            if (s.HairColorHex is { } hh) _hairHex = hh;
            if (s.HairLengthHint is { } hl) Vote(_hairLengthHints, hl);
            if (s.FringeHint is { } fh) Vote(_fringeHints, fh);
            if (s.SkinHex is { } sh) _skinHex = sh;
            if (s.UndertoneLabel is { } ut) Vote(_undertoneVotes, ut);
            if (s.LightingEvDelta is { } ev) _lightingEv = _lightingEv is { } prev ? Math.Round(prev + (0.3 * (ev - prev)), 2) : ev;
            if (s.LightingLabel is { } ll) _lightingLabel = ll;
            if (s.GlareShare is { } gl) _glareShare = _glareShare is { } prev ? Math.Round(prev + (0.3 * (gl - prev)), 3) : gl;
            if (s.FacialHairHint is { } fhh) Vote(_facialHairHints, fhh);
            if (s.EyewearHint is { } ewh)
            {
                Vote(_eyewearHints, ewh);
                if (!_styleModelReady)
                {
                    _eyewearFrames++;
                    if (ewh != "None") _eyewearOnFrames++;
                }
            }
            if (s.HeadwearHint is { } hwh) Vote(_headwearHints, hwh);
        }

        public void ObserveStyle(IReadOnlyList<double> probs, double weight)
        {
            if (probs.Count != FaceFeatures.StyleVectorLength) return;
            var eyewear = Slice(probs, 0, 3);
            var facialHair = Slice(probs, 3, 5);
            var headwear = Slice(probs, 8, 5);
            var hairLength = Slice(probs, 13, 4);
            var fringe = Slice(probs, 17, 2);
            _eyewearModel.Add(eyewear, weight);
            _facialHairModel.Add(facialHair, weight);
            _headwearModel.Add(headwear, weight);
            _hairLengthModel.Add(hairLength, weight);
            _fringeModel.Add(fringe, weight);
            _styleModelReady = true;
            _hasAppearance = true;

            var (ewIdx, _) = _eyewearModel.Top();
            if (ewIdx >= 0)
            {
                _eyewearFrames++;
                if (ewIdx > 0) _eyewearOnFrames++;
            }
        }

        public void ObserveBlendshapes(double smile, double browDown, double blink, double jawOpen, double eyeWide, double? blinks = null)
        {
            if (_frames == 0) return;
            if (blinks is { } counted && double.IsFinite(counted) && counted >= 0) _countedBlinks = (int)counted;
            // MediaPipe's ARKit smile weight is the steadier read, so the current smile leans on it.
            var weighted = Math.Clamp(smile * 100.0, 0, 100);
            _smileNow = _smileNow is { } now ? now + (0.5 * (weighted - now)) : weighted;
            _concSum = (_concSum * 0.75) + (Math.Clamp(browDown * 100.0, 0, 100) * 0.25 * _frames);
            if (jawOpen > 0.55) QualityLabel = "Yawning";
            else if (eyeWide > 0.55) QualityLabel = "Surprised";
            _ = blink;
        }

        public void ObserveExtendedBlendshapes(
            double smile,
            double cheekEyeSquint,
            double smileLeft,
            double smileRight,
            double blinkLeft,
            double blinkRight,
            double browUpLeft,
            double browUpRight,
            double browInnerUp,
            double mouthPucker,
            double cheekPuff,
            double activityEnergy)
        {
            if (_frames == 0) return;
            _hasExpressions = true;

            // #15 Duchenne vs. polite smile
            if (smile >= 0.30)
            {
                _smilingFrames++;
                if (cheekEyeSquint >= 0.22)
                {
                    _duchenneFrames++;
                    _smileType = "Genuine";
                }
                else
                {
                    _smileType = "Polite";
                }
            }
            else
            {
                _smileType = "Neutral";
            }

            // #16 Expressiveness / Poker Face rolling energy window
            if (double.IsFinite(activityEnergy) && activityEnergy >= 0)
            {
                _energyWindow.Enqueue(activityEnergy);
                if (_energyWindow.Count > 30) _energyWindow.Dequeue();
            }

            // #17 Smirk, wink, brow raise, lip purse, cheek puff rising-edge counters
            var smirk = Math.Abs(smileLeft - smileRight) >= 0.24 && Math.Max(smileLeft, smileRight) >= 0.35;
            var wink = Math.Abs(blinkLeft - blinkRight) >= 0.38 && Math.Max(blinkLeft, blinkRight) >= 0.50 && Math.Min(blinkLeft, blinkRight) <= 0.25;
            var browRaise = Math.Max(Math.Max(browUpLeft, browUpRight), browInnerUp) >= 0.45;
            var lipPurse = mouthPucker >= 0.55;
            var cheek = cheekPuff >= 0.45;

            if (smirk && !_wasSmirk) _smirkCount++;
            if (wink && !_wasWink) _winkCount++;
            if (browRaise && !_wasBrowRaise) _browRaiseCount++;
            if (lipPurse && !_wasLipPurse) _lipPurseCount++;
            if (cheek && !_wasCheekPuff) _cheekPuffCount++;

            _wasSmirk = smirk;
            _wasWink = wink;
            _wasBrowRaise = browRaise;
            _wasLipPurse = lipPurse;
            _wasCheekPuff = cheek;

            _activeQuirk = wink ? "Winking"
                : smirk ? "Smirking"
                : cheek ? "Cheeks puffed"
                : lipPurse ? "Lips pursed"
                : browRaise ? "Brows raised"
                : null;
        }

        public void ObserveSocial(string facingLabel, bool sharedSmile)
        {
            _multiFaceFrames++;
            if (sharedSmile) _sharedSmileFrames++;
            _socialFacing = facingLabel;
        }

        /// <summary>One reading of the emotion classifier, in <see cref="Emotions"/> order, smoothed into the face's mix.</summary>
        public void ObserveEmotion(IReadOnlyList<double> probabilities)
        {
            if (probabilities.Count != Emotions.Length) return;
            var total = 0.0;
            foreach (var p in probabilities)
            {
                if (!double.IsFinite(p) || p < 0) return;
                total += p;
            }
            if (total <= 0) return;
            if (_emotion is null)
            {
                _emotion = [.. probabilities.Select(p => p / total)];
                return;
            }
            for (var i = 0; i < _emotion.Length; i++)
                _emotion[i] += EmotionSmoothing * ((probabilities[i] / total) - _emotion[i]);
        }

        private (string? Top, double? Confidence, double? Mood) ReadEmotion()
        {
            if (_emotion is null) return (null, null, null);
            var best = 0;
            var valence = 0.0;
            for (var i = 0; i < _emotion.Length; i++)
            {
                if (_emotion[i] > _emotion[best]) best = i;
                valence += _emotion[i] * EmotionValence[i];
            }
            return (Emotions[best], Math.Round(_emotion[best], 2), Math.Round(Math.Clamp(50 + (50 * valence), 0, 100), 0));
        }

        private FaceAppearanceReadout? ReadAppearance()
        {
            if (!_hasAppearance) return null;
            var (ewIdx, _) = _eyewearModel.Top();
            var (fhIdx, _) = _facialHairModel.Top();
            var (hwIdx, _) = _headwearModel.Top();
            var (hlIdx, _) = _hairLengthModel.Top();
            var (frIdx, _) = _fringeModel.Top();

            return new FaceAppearanceReadout(
                TopVote(_eyeColorVotes),
                _eyeHex,
                _limbalScore,
                TopVote(_hairColorVotes),
                _hairHex,
                hlIdx >= 0 ? FaceFeatures.HairLengthClasses[hlIdx] : TopVote(_hairLengthHints),
                frIdx >= 0 ? FaceFeatures.FringeClasses[frIdx] : TopVote(_fringeHints),
                fhIdx >= 0 ? FaceFeatures.FacialHairClasses[fhIdx] : TopVote(_facialHairHints),
                ewIdx >= 0 ? FaceFeatures.EyewearClasses[ewIdx] : TopVote(_eyewearHints),
                _eyewearFrames > 0 ? Math.Round((double)_eyewearOnFrames / _eyewearFrames, 2) : null,
                hwIdx >= 0 ? FaceFeatures.HeadwearClasses[hwIdx] : TopVote(_headwearHints),
                _skinHex,
                TopVote(_undertoneVotes),
                _lightingEv,
                _lightingLabel,
                _glareShare,
                _styleModelReady);
        }

        private FaceExpressionsReadout? ReadExpressions()
        {
            if (!_hasExpressions && _frames == 0) return null;
            double? exprScore = null;
            string? exprLabel = null;
            if (_energyWindow.Count >= 3)
            {
                var mean = _energyWindow.Average();
                var variance = _energyWindow.Average(v => (v - mean) * (v - mean));
                var std = Math.Sqrt(variance);
                // Combine dynamic movement (std) with overall activation level (mean).
                var score = Math.Clamp((std * 950.0) + ((mean - 0.08) * 180.0), 0, 100);
                exprScore = Math.Round(score, 0);
                exprLabel = score >= 70 ? "Animated" : score >= 45 ? "Expressive" : score >= 20 ? "Calm" : "Poker face";
            }

            var meanYaw = _frames > 0 ? _yawSum / _frames : 0;
            var preferredSide = meanYaw <= -6 ? "Left profile" : meanYaw >= 6 ? "Right profile" : "Center";

            return new FaceExpressionsReadout(
                _smileType,
                _smilingFrames > 0 ? Math.Round((double)_duchenneFrames / _smilingFrames, 2) : null,
                exprScore,
                exprLabel,
                _smirkCount,
                _winkCount,
                _browRaiseCount,
                _lipPurseCount,
                _cheekPuffCount,
                _activeQuirk,
                _nodCount,
                _shakeCount,
                preferredSide);
        }

        private FaceSocialReadout? ReadSocial() =>
            _multiFaceFrames == 0
                ? null
                : new FaceSocialReadout(
                    _socialFacing ?? "Facing screen",
                    Math.Round((double)_sharedSmileFrames / _multiFaceFrames, 2),
                    _multiFaceFrames);

        private static void Vote(Dictionary<string, int> votes, string key) =>
            votes[key] = votes.GetValueOrDefault(key) + 1;

        private static string? TopVote(Dictionary<string, int> votes) =>
            votes.Count == 0
                ? null
                : votes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;

        private static double[] Slice(IReadOnlyList<double> source, int start, int length)
        {
            var result = new double[length];
            for (var i = 0; i < length; i++) result[i] = source[start + i];
            return result;
        }

        private double? BlinkRate()
        {
            var frames = _blinkWindow.Count - 1;
            if (frames < MinBlinkFrames) return null;
            // OnLandmarks fires at ~2 Hz (every 500 ms), so 120 frames ≈ 1 minute.
            return Math.Round(Math.Max(0, _blinkWindow.Last() - _blinkWindow.Peek()) / (frames / 120.0), 1);
        }

        public void RecordExpectedAge(IReadOnlyList<double> probabilities)
        {
            if (probabilities.Count != AgeBandMiddles.Length) return;
            var total = 0.0;
            foreach (var p in probabilities)
            {
                if (!double.IsFinite(p) || p < 0) return;
                total += p;
            }
            if (total <= 0) return;
            var expected = 0.0;
            for (var i = 0; i < AgeBandMiddles.Length; i++) expected += (probabilities[i] / total) * AgeBandMiddles[i];
            _ageEstimates.Add(expected);
            if (_ageEstimates.Count > 25) _ageEstimates.RemoveAt(0);
        }

        private double? RobustAgeYears()
        {
            if (_ageEstimates.Count >= 3)
            {
                var sorted = _ageEstimates.OrderBy(v => v).ToList();
                return Math.Round(sorted[sorted.Count / 2], 1);
            }
            return Age.Expected(AgeBandMiddles) is { } years ? Math.Round(years, 1) : null;
        }

        public FaceReadout Readout(int slot)
        {
            var (age, ageP) = Age.Top();
            var (presentation, presentationP) = Presentation.Top();
            var (emotion, emotionP, mood) = ReadEmotion();
            return new FaceReadout(
                slot,
                Label,
                Beauty is { } b ? Math.Round(b, 1) : null,
                age < 0 ? null : AgeBands[age],
                Math.Round(ageP, 2),
                presentation < 0 || presentationP < MinPresentationConfidence ? null : Presentations[presentation],
                Math.Round(presentationP, 2),
                Readings,
                RobustAgeYears(),
                Symmetry,
                Golden,
                Thirds,
                Fifths,
                QualityLabel,
                _frames > 0 ? Math.Round((double)_lookingFrames / _frames, 2) : null,
                _smileNow is { } smile ? Math.Round(smile, 0) : null,
                _frames > 0 ? Math.Round(_concSum / _frames, 0) : null,
                BlinkRate(),
                _frames > 0 ? Math.Round((double)_closedFrames / _frames, 3) : null,
                IsTalking,
                _frames > 0 ? Math.Round((double)_talkingFrames / _frames, 2) : null,
                DistanceBand,
                FaceShape,
                HeadTiltDeg,
                _ratio,
                emotion,
                emotionP,
                _emotion is null ? null : [.. _emotion.Select(p => Math.Round(p, 3))],
                mood,
                Pulse.Bpm,
                // The presentation model's mean over every reading: how male- vs. female-looking the face
                // reads (0 female-looking, 1 male-looking). An appearance guess, not gender.
                Presentation.Expected([0.0, 1.0]) is { } maleLooking ? Math.Round(maleLooking, 2) : null,
                Features,
                ReadAppearance(),
                ReadExpressions(),
                ReadSocial(),
                Pulse.Telemetry);
        }
    }

    private sealed class WeightedProbabilities(int classes)
    {
        private readonly double[] _sum = new double[classes];
        private double _weightSum;

        public void Add(IReadOnlyList<double> probabilities, double weight)
        {
            if (probabilities.Count != _sum.Length || weight <= 0) return;
            var total = 0.0;
            foreach (var p in probabilities)
            {
                if (!double.IsFinite(p) || p < 0) return;
                total += p;
            }
            if (total <= 0) return;
            for (var i = 0; i < _sum.Length; i++) _sum[i] += (probabilities[i] / total) * weight;
            _weightSum += weight;
        }

        public double? Expected(IReadOnlyList<double> values)
        {
            if (_weightSum <= 0) return null;
            var sum = 0.0;
            for (var i = 0; i < _sum.Length; i++) sum += _sum[i] * values[i];
            return sum / _weightSum;
        }

        public (int Index, double Probability) Top()
        {
            if (_weightSum <= 0) return (-1, 0);
            var best = 0;
            for (var i = 1; i < _sum.Length; i++)
                if (_sum[i] > _sum[best]) best = i;
            return (best, _sum[best] / _weightSum);
        }
    }
}
