namespace PoWatch.Shared.Services;

public sealed partial class FaceReadings
{
    private sealed partial class Face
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
    }
}
