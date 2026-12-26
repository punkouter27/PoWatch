namespace PoWatch.Shared.Services;

public sealed partial class FaceReadings
{
    private sealed partial class Face
    {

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
            var energy = _energyWindow.Count >= 3 ? _energyWindow : _landmarkEnergyWindow;
            if (energy.Count >= 3)
            {
                var mean = energy.Average();
                var variance = energy.Average(v => (v - mean) * (v - mean));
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
                preferredSide,
                _activeAus,
                _exprTransitions,
                _mouthPressCount,
                _noseSneerCount,
                _auVelocityCount > 0 ? Math.Round((_auVelocitySum / _auVelocityCount) * 100.0, 1) : null);
        }

        private FaceSocialReadout? ReadSocial() =>
            _multiFaceFrames == 0
                ? null
                : new FaceSocialReadout(
                    _socialFacing ?? "Facing screen",
                    Math.Round((double)_sharedSmileFrames / _multiFaceFrames, 2),
                    _multiFaceFrames,
                    Math.Round((double)_mutualGazeFrames / _multiFaceFrames, 2));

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
                Pulse.Telemetry,
                _gazeTarget,
                _gazeX is { } gx ? Math.Round(gx, 2) : null,
                _gazeY is { } gy ? Math.Round(gy, 2) : null,
                _focusStreakFrames > 0 ? Math.Round(_focusStreakFrames * 0.5, 1) : null,
                _glanceAwayCount,
                CenterX is { } cx ? Math.Round(cx, 3) : null,
                CenterY is { } cy ? Math.Round(cy, 3) : null,
                _pallettScore is { } ps ? Math.Round(ps, 1) : null,
                _duchenneScore is { } ds ? Math.Round(ds, 0) : null,
                _portraitPoseScore is { } pp ? Math.Round(pp, 0) : null,
                _portraitPoseLabel,
                _framingScore is { } fs ? Math.Round(fs, 0) : null,
                _framingLabel);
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
