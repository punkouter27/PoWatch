namespace PoWatch.Shared.Services;

/// <summary>Optical pulse acquisition state for the telemetry HUD.</summary>
public enum PulseLockState
{
    Searching,
    Acquiring,
    Locked,
    Motion,
}

/// <summary>
/// Full on-device optical reflectance (rPPG) telemetry snapshot produced by <see cref="PulseEstimator"/>.
/// Strictly experimental optical reflectance telemetry — not medical diagnosis or lie detection.
/// </summary>
public sealed record PulseTelemetry(
    double? Bpm,
    double? InstantBpm,
    double? BaselineBpm,
    double? DeltaBpm,
    double PeakHz,
    double SnrDb,
    double PeakShare,
    double NoiseFloor,
    double DeltaGreenPct,
    double SampleHz,
    PulseLockState LockState,
    string Algorithm,
    double ForeheadWeight,
    double LeftCheekWeight,
    double RightCheekWeight,
    double? RespirationBpm,
    double? HrvRmssdMs,
    double? MeanIbiMs,
    IReadOnlyList<double> Waveform,
    IReadOnlyList<int> PeakIndices,
    IReadOnlyList<double> Spectrum,
    IReadOnlyList<double> NoiseCurve,
    double SpectrumMinHz,
    double SpectrumMaxHz,
    IReadOnlyList<double> BpmHistory,
    bool LowLightWarning,
    double? AmbientLux,
    double InstantPulsePhase);

/// <summary>
/// Experimental camera heart rate, respiration, and HRV estimator (remote photoplethysmography) for one
/// face. Samples the forehead and both cheeks at up to ~30 fps, gates glare/yaw/motion artifacts, runs
/// both POS (Plane-Orthogonal-to-Skin) and CHROM chrominance projection, selects the highest-SNR signal,
/// and exposes full waveform, FFT spectrum, SNR (dB), optical respiration (0.15–0.45 Hz), and beat-to-beat
/// HRV (RMSSD when SNR ≥ 8 dB). Everything stays on-device; poor light or motion withholds numbers rather
/// than reporting noise.
/// </summary>
public sealed class PulseEstimator
{
    public const double WindowSeconds = 12;
    public const double WaveformWindowSeconds = 5;
    public const double RespirationWindowSeconds = 22;
    public const double MinSeconds = 8;
    public const double MinRespirationSeconds = 12;
    public const double MinSampleHz = 6;
    public const double MinBpm = 45;
    public const double MaxBpm = 180;
    public const double SpectrumMinHz = 0.75;
    public const double SpectrumMaxHz = 3.50;
    public const int SpectrumBins = 56;

    /// <summary>Share of the band's power that must sit within ±<see cref="PeakHalfWidthBpm"/> of the peak.</summary>
    public const double MinPeakShare = 0.22;

    public const double PeakHalfWidthBpm = 6;
    public const double MinHrvSnrDb = 8.0;
    public const double LowLightLuxThreshold = 40.0;
    public const double LowLightLumaThreshold = 38.0;

    private const double MinLockSnrDb = 5.0;
    private const double HighMotionThreshold = 0.45;
    private const int Estimates = 5;
    private const int BaselineLockSamples = 8;
    private const int MaxBpmHistory = 48;
    private const int MaxWaveformPoints = 150;
    private const int MissesBeforeLost = 6;
    private const double DetrendSeconds = 1.5;

    private readonly List<MultiRoiSample> _samples = [];
    private readonly List<double> _estimates = [];
    private readonly List<double> _baselineSamples = [];
    private readonly List<double> _bpmHistory = [];
    private readonly List<ScalarSample> _respSamples = [];
    private readonly List<ScalarSample> _shoulderSamples = [];
    private int _misses;
    private double _lastHistoryT = double.NegativeInfinity;
    private double _lastRespSampleT = double.NegativeInfinity;
    private double? _ambientLux;
    private bool _lowSkinLuma;
    private double _deltaGreenPct;

    /// <summary>Median of the recent confident estimates, in beats per minute; null while the signal is poor.</summary>
    public double? Bpm { get; private set; }

    /// <summary>Resting baseline BPM settled from initial locked readings; null before lock.</summary>
    public double? BaselineBpm { get; private set; }

    /// <summary>How clearly the last peak stood out: its share of the band's power, 0–1.</summary>
    public double PeakShare { get; private set; }

    /// <summary>Signal-to-noise ratio of the dominant cardiac peak in dB.</summary>
    public double SnrDb { get; private set; }

    /// <summary>Experimental optical respiration rate in breaths/min (0.15–0.45 Hz); null until clear.</summary>
    public double? RespirationBpm { get; private set; }

    /// <summary>Experimental beat-to-beat HRV RMSSD in milliseconds (reported only when SNR ≥ 8 dB).</summary>
    public double? HrvRmssdMs { get; private set; }

    /// <summary>Latest full telemetry snapshot for live HUD rendering.</summary>
    public PulseTelemetry Telemetry { get; private set; } = EmptyTelemetry();

    /// <summary>True when ambient light sensor (&lt; 40 lux) or skin luma indicates dim conditions for optical lock.</summary>
    public bool LowLightWarning => (_ambientLux is { } lux && lux < LowLightLuxThreshold) || _lowSkinLuma;

    /// <summary>Sets the latest ambient light reading (e.g. Android lux sensor) to warn on dim lighting.</summary>
    public void SetAmbientLux(double? lux)
    {
        _ambientLux = lux is { } v && double.IsFinite(v) && v >= 0 ? v : null;
        Telemetry = Telemetry with { AmbientLux = _ambientLux, LowLightWarning = LowLightWarning };
    }

    /// <summary>One colour sample (combined ROI channel means, 0–255) at <paramref name="seconds"/> on any steady clock.</summary>
    public void Add(double seconds, double r, double g, double b) =>
        AddMultiRoi(seconds, r, g, b, 0, r, g, b, 0, r, g, b, 0, 0, 0);

    /// <summary>
    /// One multi-ROI skin sample at <paramref name="seconds"/> with independent forehead, left cheek,
    /// and right cheek RGB + glare shares, plus head motion (0–1) and yaw angle (degrees).
    /// </summary>
    public void AddMultiRoi(
        double seconds,
        double fhR, double fhG, double fhB, double fhGlare,
        double lcR, double lcG, double lcB, double lcGlare,
        double rcR, double rcG, double rcB, double rcGlare,
        double motionScore = 0,
        double yawDeg = 0)
    {
        if (!double.IsFinite(seconds)) return;
        if (_samples.Count > 0 && seconds <= _samples[^1].T) return;

        var fhValid = ValidRgb(fhR, fhG, fhB);
        var lcValid = ValidRgb(lcR, lcG, lcB);
        var rcValid = ValidRgb(rcR, rcG, rcB);
        if (!fhValid && !lcValid && !rcValid) return;

        var motion = double.IsFinite(motionScore) ? Math.Clamp(motionScore, 0, 1) : 0;
        var yaw = double.IsFinite(yawDeg) ? Math.Clamp(yawDeg, -90, 90) : 0;

        var fhQ = fhValid ? RoiQuality(fhGlare, 1.0) : 0;
        var lcYaw = yaw > 12 ? Math.Clamp(1.0 - ((yaw - 12) / 32.0), 0.12, 1.0) : 1.0;
        var rcYaw = yaw < -12 ? Math.Clamp(1.0 - ((-yaw - 12) / 32.0), 0.12, 1.0) : 1.0;
        var lcQ = lcValid ? RoiQuality(lcGlare, lcYaw) : 0;
        var rcQ = rcValid ? RoiQuality(rcGlare, rcYaw) : 0;

        var qSum = fhQ + lcQ + rcQ;
        if (qSum <= 1e-6) return;

        var combR = ((fhValid ? fhR * fhQ : 0) + (lcValid ? lcR * lcQ : 0) + (rcValid ? rcR * rcQ : 0)) / qSum;
        var combG = ((fhValid ? fhG * fhQ : 0) + (lcValid ? lcG * lcQ : 0) + (rcValid ? rcG * rcQ : 0)) / qSum;
        var combB = ((fhValid ? fhB * fhQ : 0) + (lcValid ? lcB * lcQ : 0) + (rcValid ? rcB * rcQ : 0)) / qSum;

        var luma = (0.2126 * combR) + (0.7152 * combG) + (0.0722 * combB);
        _lowSkinLuma = luma < LowLightLumaThreshold;

        _samples.Add(new MultiRoiSample(
            seconds,
            combR, combG, combB,
            fhValid ? fhR : combR, fhValid ? fhG : combG, fhValid ? fhB : combB, fhQ,
            lcValid ? lcR : combR, lcValid ? lcG : combG, lcValid ? lcB : combB, lcQ,
            rcValid ? rcR : combR, rcValid ? rcG : combG, rcValid ? rcB : combB, rcQ,
            motion, yaw, fhValid && lcValid && rcValid));

        var cutoff = seconds - WindowSeconds;
        var stale = _samples.FindIndex(s => s.T >= cutoff);
        if (stale > 0) _samples.RemoveRange(0, stale);

        // Instantaneous green-channel reflectance delta (%) against the recent 1.5 s running mean.
        _deltaGreenPct = ComputeDeltaGreenPct(seconds, combG);

        // Decimated ~5 Hz low-frequency green signal for optical respiration (0.15–0.45 Hz).
        if (seconds - _lastRespSampleT >= 0.18)
        {
            _lastRespSampleT = seconds;
            _respSamples.Add(new ScalarSample(seconds, combG));
            var respCutoff = seconds - RespirationWindowSeconds;
            var respStale = _respSamples.FindIndex(s => s.T >= respCutoff);
            if (respStale > 0) _respSamples.RemoveRange(0, respStale);
        }
    }

    /// <summary>Feeds a normalized shoulder midpoint Y landmark (from MediaPipe Pose) for optical respiration fusion.</summary>
    public void AddShoulderRise(double seconds, double normalizedShoulderY)
    {
        if (!double.IsFinite(seconds) || !double.IsFinite(normalizedShoulderY)) return;
        if (_shoulderSamples.Count > 0 && seconds <= _shoulderSamples[^1].T) return;
        _shoulderSamples.Add(new ScalarSample(seconds, normalizedShoulderY));
        var cutoff = seconds - RespirationWindowSeconds;
        var stale = _shoulderSamples.FindIndex(s => s.T >= cutoff);
        if (stale > 0) _shoulderSamples.RemoveRange(0, stale);
    }

    /// <summary>Re-reads the rolling window and refreshes <see cref="Bpm"/> and <see cref="Telemetry"/>.</summary>
    public void Estimate()
    {
        var n = _samples.Count;
        if (n < 2)
        {
            Telemetry = EmptyTelemetry() with { AmbientLux = _ambientLux, LowLightWarning = LowLightWarning, DeltaGreenPct = _deltaGreenPct };
            return;
        }

        var span = _samples[^1].T - _samples[0].T;
        var sampleHz = span > 0 ? (n - 1) / span : 0;

        // Recent motion and yaw artifact check over last 2 seconds.
        var recentCutoff = _samples[^1].T - 2.0;
        double motionSum = 0, yawSum = 0;
        int recentCount = 0;
        double fhQSum = 0, lcQSum = 0, rcQSum = 0;
        for (var i = n - 1; i >= 0; i--)
        {
            var s = _samples[i];
            if (s.T >= recentCutoff)
            {
                motionSum += s.Motion;
                yawSum += Math.Abs(s.YawDeg);
                recentCount++;
            }
            fhQSum += s.FhQ;
            lcQSum += s.LcQ;
            rcQSum += s.RcQ;
        }
        var meanMotion = recentCount > 0 ? motionSum / recentCount : 0;
        var meanAbsYaw = recentCount > 0 ? yawSum / recentCount : 0;
        var highMotion = meanMotion > HighMotionThreshold || meanAbsYaw > 42.0;

        var totalQ = Math.Max(1e-6, fhQSum + lcQSum + rcQSum);
        var fhWeight = Math.Round(fhQSum / totalQ, 2);
        var lcWeight = Math.Round(lcQSum / totalQ, 2);
        var rcWeight = Math.Round(rcQSum / totalQ, 2);

        if (span < MinSeconds || n < span * MinSampleHz)
        {
            var previewWave = ExtractPreviewWave();
            Telemetry = new PulseTelemetry(
                Bpm,
                null,
                BaselineBpm,
                Bpm is { } curB && BaselineBpm is { } baseB ? Math.Round(curB - baseB, 1) : null,
                0,
                0,
                0,
                0,
                Math.Round(_deltaGreenPct, 3),
                Math.Round(sampleHz, 1),
                highMotion ? PulseLockState.Motion : PulseLockState.Searching,
                "POS",
                fhWeight, lcWeight, rcWeight,
                RespirationBpm,
                null,
                null,
                previewWave,
                [],
                new double[SpectrumBins],
                new double[SpectrumBins],
                SpectrumMinHz,
                SpectrumMaxHz,
                [.. _bpmHistory],
                LowLightWarning,
                _ambientLux,
                previewWave.Length > 0 ? Math.Clamp(previewWave[^1] / 2.0, -1, 1) : 0);
            return;
        }

        // Evaluate POS and CHROM on the quality-weighted combined ROI, plus independent ROIs when distinct.
        var best = EvaluateStream(StreamKind.Combined, sampleHz);
        if (HasDistinctRois())
        {
            var fhEval = fhQSum / n > 0.25 ? EvaluateStream(StreamKind.Forehead, sampleHz) : null;
            var lcEval = lcQSum / n > 0.25 ? EvaluateStream(StreamKind.LeftCheek, sampleHz) : null;
            var rcEval = rcQSum / n > 0.25 ? EvaluateStream(StreamKind.RightCheek, sampleHz) : null;

            // Update displayed ROI weights using SNR quality when independent ROIs evaluated cleanly.
            var wFh = Math.Max(0.05, fhQSum / n) * (fhEval is { } fe ? Math.Max(0.2, fe.SnrDb + 4) : 0.2);
            var wLc = Math.Max(0.05, lcQSum / n) * (lcEval is { } le ? Math.Max(0.2, le.SnrDb + 4) : 0.2);
            var wRc = Math.Max(0.05, rcQSum / n) * (rcEval is { } re ? Math.Max(0.2, re.SnrDb + 4) : 0.2);
            var wSum = wFh + wLc + wRc;
            fhWeight = Math.Round(wFh / wSum, 2);
            lcWeight = Math.Round(wLc / wSum, 2);
            rcWeight = Math.Round(wRc / wSum, 2);

            // Only override combined multi-ROI if an individual clean patch beats it decisively (> +2 dB SNR).
            foreach (var candidate in new[] { fhEval, lcEval, rcEval })
            {
                if (candidate is not null && (best is null || candidate.SnrDb > best.SnrDb + 2.0))
                {
                    best = candidate;
                }
            }
        }

        if (best is null)
        {
            HandleMiss();
            Telemetry = Telemetry with
            {
                Bpm = Bpm,
                LockState = highMotion ? PulseLockState.Motion : PulseLockState.Searching,
                SampleHz = Math.Round(sampleHz, 1),
                DeltaGreenPct = Math.Round(_deltaGreenPct, 3),
                LowLightWarning = LowLightWarning,
                AmbientLux = _ambientLux,
            };
            return;
        }

        PeakShare = Math.Round(best.PeakShare, 3);
        SnrDb = Math.Round(best.SnrDb, 1);

        var isLocked = !highMotion && best.PeakShare >= MinPeakShare && best.SnrDb >= MinLockSnrDb;
        PulseLockState lockState;
        if (highMotion)
        {
            lockState = PulseLockState.Motion;
            HandleMiss();
        }
        else if (isLocked)
        {
            lockState = PulseLockState.Locked;
            _misses = 0;
            _estimates.Add(best.PeakBpm);
            if (_estimates.Count > Estimates) _estimates.RemoveAt(0);
            var sorted = _estimates.OrderBy(v => v).ToList();
            Bpm = Math.Round(sorted[sorted.Count / 2], 0);

            if (_baselineSamples.Count < BaselineLockSamples)
            {
                _baselineSamples.Add(Bpm.Value);
                var baseSorted = _baselineSamples.OrderBy(v => v).ToList();
                BaselineBpm = Math.Round(baseSorted[baseSorted.Count / 2], 0);
            }

            if (_samples[^1].T - _lastHistoryT >= 1.0)
            {
                _lastHistoryT = _samples[^1].T;
                _bpmHistory.Add(Bpm.Value);
                if (_bpmHistory.Count > MaxBpmHistory) _bpmHistory.RemoveAt(0);
            }
        }
        else
        {
            lockState = best.PeakShare >= 0.14 || best.SnrDb >= 1.5 ? PulseLockState.Acquiring : PulseLockState.Searching;
            HandleMiss();
        }

        // Extract last 5 s waveform and systolic peaks; compute HRV when SNR ≥ 8 dB and locked.
        var (wave, peakIndices, hrvRmssd, meanIbi) = ExtractWaveformAndHrv(best.Signal, Bpm ?? best.PeakBpm, lockState == PulseLockState.Locked && best.SnrDb >= MinHrvSnrDb);
        HrvRmssdMs = hrvRmssd;

        // Optical respiration rate (0.15–0.45 Hz) from rPPG low-frequency envelope + shoulder-rise landmarks.
        RespirationBpm = EstimateRespiration();

        var deltaBpm = Bpm is { } cur && BaselineBpm is { } baseline ? Math.Round(cur - baseline, 0) : (double?)null;
        var instantPhase = wave.Length > 0 ? Math.Clamp(wave[^1] / 2.2, -1, 1) : 0;

        Telemetry = new PulseTelemetry(
            Bpm,
            Math.Round(best.PeakBpm, 1),
            BaselineBpm,
            deltaBpm,
            Math.Round(best.PeakHz, 2),
            SnrDb,
            PeakShare,
            Math.Round(best.NoiseFloor, 3),
            Math.Round(_deltaGreenPct, 3),
            Math.Round(sampleHz, 1),
            lockState,
            best.Algorithm,
            fhWeight,
            lcWeight,
            rcWeight,
            RespirationBpm,
            hrvRmssd,
            meanIbi,
            wave,
            peakIndices,
            best.Spectrum,
            best.NoiseCurve,
            SpectrumMinHz,
            SpectrumMaxHz,
            [.. _bpmHistory],
            LowLightWarning,
            _ambientLux,
            Math.Round(instantPhase, 3));
    }

    private void HandleMiss()
    {
        if (++_misses >= MissesBeforeLost)
        {
            _estimates.Clear();
            Bpm = null;
        }
    }

    private bool HasDistinctRois()
    {
        if (_samples.Count == 0) return false;
        var last = _samples[^1];
        return Math.Abs(last.FhG - last.LcG) > 0.01 || Math.Abs(last.FhG - last.RcG) > 0.01;
    }

    private EvalResult? EvaluateStream(StreamKind kind, double sampleHz)
    {
        var n = _samples.Count;
        double mr = 0, mg = 0, mb = 0;
        for (var i = 0; i < n; i++)
        {
            var (r, g, b) = ReadRgb(_samples[i], kind);
            mr += r; mg += g; mb += b;
        }
        mr /= n; mg /= n; mb /= n;
        if (mr <= 1 || mg <= 1 || mb <= 1) return null;

        var rn = new double[n];
        var gn = new double[n];
        var bn = new double[n];
        for (var i = 0; i < n; i++)
        {
            var (r, g, b) = ReadRgb(_samples[i], kind);
            rn[i] = r / mr;
            gn[i] = g / mg;
            bn[i] = b / mb;
        }

        var chrom = ProjectChrom(rn, gn, bn, sampleHz);
        var pos = ProjectPos(rn, gn, bn, sampleHz);

        var chromEval = chrom is not null ? AnalyzeSpectrum(chrom, "CHROM") : null;
        var posEval = pos is not null ? AnalyzeSpectrum(pos, "POS") : null;

        if (chromEval is null) return posEval;
        if (posEval is null) return chromEval;
        // Prefer POS on comparable SNR (better under studio/motion illumination), or whichever wins SNR cleanly.
        return posEval.SnrDb >= chromEval.SnrDb - 0.3 ? posEval : chromEval;
    }

    private double[]? ProjectChrom(double[] rn, double[] gn, double[] bn, double sampleHz)
    {
        var n = rn.Length;
        var x = new double[n];
        var y = new double[n];
        for (var i = 0; i < n; i++)
        {
            x[i] = (3 * rn[i]) - (2 * gn[i]);
            y[i] = (1.5 * rn[i]) + gn[i] - (1.5 * bn[i]);
        }
        Detrend(x);
        Detrend(y);
        var sy = StdDev(y);
        var alpha = sy > 1e-12 ? StdDev(x) / sy : 0;
        var signal = new double[n];
        for (var i = 0; i < n; i++) signal[i] = x[i] - (alpha * y[i]);
        return BandpassClean(signal, sampleHz);
    }

    private double[]? ProjectPos(double[] rn, double[] gn, double[] bn, double sampleHz)
    {
        var n = rn.Length;
        var s1 = new double[n];
        var s2 = new double[n];
        for (var i = 0; i < n; i++)
        {
            s1[i] = gn[i] - bn[i];
            s2[i] = (-2 * rn[i]) + gn[i] + bn[i];
        }
        Detrend(s1);
        Detrend(s2);
        var std2 = StdDev(s2);
        var alpha = std2 > 1e-12 ? StdDev(s1) / std2 : 0;
        var signal = new double[n];
        for (var i = 0; i < n; i++) signal[i] = s1[i] + (alpha * s2[i]);
        return BandpassClean(signal, sampleHz);
    }

    private static double[]? BandpassClean(double[] signal, double sampleHz)
    {
        var n = signal.Length;
        // Light zero-phase low-pass smoothing only at high frame rates (>= 22 Hz), where [0.25, 0.5, 0.25]
        // leaves the 0.75–3.0 Hz cardiac band flat while damping >5 Hz camera sensor noise.
        if (sampleHz >= 22 && n >= 5)
        {
            var smooth = new double[n];
            smooth[0] = signal[0];
            smooth[^1] = signal[^1];
            for (var i = 1; i < n - 1; i++)
                smooth[i] = (0.25 * signal[i - 1]) + (0.5 * signal[i]) + (0.25 * signal[i + 1]);
            signal = smooth;
        }

        // Normalize without double-detrending (ProjectChrom/ProjectPos already detrend each component once).
        var std = StdDev(signal);
        if (std < 1e-9) return null;
        var mean = signal.Average();
        for (var i = 0; i < n; i++) signal[i] = (signal[i] - mean) / std;
        return signal;
    }

    private EvalResult? AnalyzeSpectrum(double[] signal, string algorithm)
    {
        var n = signal.Length;
        // Mild Tukey taper (12.5% edge cosine) suppresses boundary leakage while keeping the main lobe narrow.
        var windowed = new double[n];
        var taper = Math.Max(1, n / 8);
        for (var i = 0; i < n; i++)
        {
            var w = 1.0;
            if (i < taper) w = 0.5 * (1.0 - Math.Cos(Math.PI * i / taper));
            else if (i > n - 1 - taper) w = 0.5 * (1.0 - Math.Cos(Math.PI * (n - 1 - i) / taper));
            windowed[i] = signal[i] * w;
        }

        var bins = (int)(MaxBpm - MinBpm) + 1;
        var power = new double[bins];
        for (var k = 0; k < bins; k++)
        {
            var hz = (MinBpm + k) / 60.0;
            power[k] = DftPower(windowed, hz);
        }

        var peak = 0;
        for (var k = 1; k < bins; k++) if (power[k] > power[peak]) peak = k;
        var total = power.Sum();
        if (total <= 0) return null;

        // Parabolic peak interpolation for sub-BPM resolution.
        var deltaBin = 0.0;
        if (peak > 0 && peak < bins - 1)
        {
            var denom = power[peak - 1] - (2 * power[peak]) + power[peak + 1];
            if (Math.Abs(denom) > 1e-12)
                deltaBin = Math.Clamp(0.5 * (power[peak - 1] - power[peak + 1]) / denom, -0.5, 0.5);
        }
        var peakBpm = MinBpm + peak + deltaBin;
        var peakHz = peakBpm / 60.0;

        var half = (int)PeakHalfWidthBpm;
        double near = 0;
        for (var k = Math.Max(0, peak - half); k <= Math.Min(bins - 1, peak + half); k++)
        {
            near += power[k];
        }
        var peakShare = near / total;

        // SNR (dB): average power across full peak band width vs. mean noise power outside peak & 2nd harmonic.
        var harmonicBin = (int)Math.Round((peakBpm * 2) - MinBpm);
        double noiseSum = 0;
        int noiseCount = 0;
        for (var k = 0; k < bins; k++)
        {
            if (Math.Abs(k - peak) <= 10) continue;
            if (Math.Abs(k - harmonicBin) <= 10) continue;
            noiseSum += power[k];
            noiseCount++;
        }
        var peakMean = near / ((2 * half) + 1);
        var noiseMean = noiseCount > 0 ? noiseSum / noiseCount : total / bins;
        var snrDb = Math.Clamp(10.0 * Math.Log10((peakMean + 1e-12) / (noiseMean + 1e-12)), -10, 24);

        // Build UI 56-bin FFT spectrum (0.75–3.50 Hz, step 0.05 Hz) + smoothed noise floor curve.
        var uiSpec = new double[SpectrumBins];
        var uiMax = 1e-12;
        for (var b = 0; b < SpectrumBins; b++)
        {
            var hz = SpectrumMinHz + (b * (SpectrumMaxHz - SpectrumMinHz) / (SpectrumBins - 1));
            var p = DftPower(windowed, hz);
            uiSpec[b] = p;
            if (p > uiMax) uiMax = p;
        }
        for (var b = 0; b < SpectrumBins; b++) uiSpec[b] = Math.Round(uiSpec[b] / uiMax, 4);

        var uiNoise = BuildNoiseCurve(uiSpec, peakHz);
        var normalizedNoiseFloor = uiNoise.Length > 0 ? uiNoise.Average() : 0;

        return new EvalResult(algorithm, signal, peakBpm, peakHz, peakShare, snrDb, uiSpec, uiNoise, normalizedNoiseFloor);
    }

    private double DftPower(double[] windowed, double hz)
    {
        var w = 2.0 * Math.PI * hz;
        double re = 0, im = 0;
        for (var i = 0; i < windowed.Length; i++)
        {
            var phase = w * _samples[i].T;
            re += windowed[i] * Math.Cos(phase);
            im += windowed[i] * Math.Sin(phase);
        }
        return (re * re) + (im * im);
    }

    private static double[] BuildNoiseCurve(double[] spec, double peakHz)
    {
        var n = spec.Length;
        var masked = new double[n];
        var nonPeakVals = new List<double>(n);
        for (var i = 0; i < n; i++)
        {
            var hz = SpectrumMinHz + (i * (SpectrumMaxHz - SpectrumMinHz) / (n - 1));
            if (Math.Abs(hz - peakHz) > 0.22) nonPeakVals.Add(spec[i]);
        }
        var baseline = nonPeakVals.Count > 0 ? nonPeakVals.OrderBy(v => v).ElementAt(nonPeakVals.Count / 2) : 0.1;

        for (var i = 0; i < n; i++)
        {
            var hz = SpectrumMinHz + (i * (SpectrumMaxHz - SpectrumMinHz) / (n - 1));
            masked[i] = Math.Abs(hz - peakHz) <= 0.22 ? baseline : spec[i];
        }

        // Smooth noise curve over ±4 bins for the dashed noise-floor overlay.
        var curve = new double[n];
        for (var i = 0; i < n; i++)
        {
            double sum = 0;
            int cnt = 0;
            for (var j = Math.Max(0, i - 4); j <= Math.Min(n - 1, i + 4); j++)
            {
                sum += masked[j];
                cnt++;
            }
            curve[i] = Math.Round(sum / Math.Max(1, cnt), 4);
        }
        return curve;
    }

    private (double[] Wave, int[] PeakIndices, double? HrvRmssdMs, double? MeanIbiMs) ExtractWaveformAndHrv(
        double[] signal, double expectedBpm, bool allowHrv)
    {
        var n = signal.Length;
        if (n < 4) return ([], [], null, null);

        var tEnd = _samples[^1].T;
        var waveStart = tEnd - WaveformWindowSeconds;
        var startIdx = _samples.FindIndex(s => s.T >= waveStart);
        if (startIdx < 0) startIdx = 0;

        // Detect systolic peaks across full signal for HRV (up to 12 s) and map recent ones to the 5 s wave.
        var minPeakGapSec = Math.Clamp(0.62 * (60.0 / Math.Clamp(expectedBpm, MinBpm, MaxBpm)), 0.24, 0.95);
        var fullPeaks = new List<int>();
        for (var i = 1; i < n - 1; i++)
        {
            if (signal[i] > signal[i - 1] && signal[i] >= signal[i + 1] && signal[i] > 0.25)
            {
                if (fullPeaks.Count == 0 || _samples[i].T - _samples[fullPeaks[^1]].T >= minPeakGapSec)
                {
                    fullPeaks.Add(i);
                }
                else if (signal[i] > signal[fullPeaks[^1]])
                {
                    fullPeaks[^1] = i;
                }
            }
        }

        // Build decimated 5 s waveform for canvas rendering.
        var rawLen = n - startIdx;
        var stride = Math.Max(1, (int)Math.Ceiling(rawLen / (double)MaxWaveformPoints));
        var waveList = new List<double>(Math.Min(rawLen, MaxWaveformPoints));
        for (var i = startIdx; i < n; i += stride)
        {
            waveList.Add(Math.Round(Math.Clamp(signal[i], -2.8, 2.8), 3));
        }

        var wavePeaks = new List<int>();
        foreach (var p in fullPeaks)
        {
            if (p < startIdx) continue;
            var mapped = (p - startIdx) / stride;
            if (mapped >= 0 && mapped < waveList.Count && (wavePeaks.Count == 0 || wavePeaks[^1] != mapped))
                wavePeaks.Add(mapped);
        }

        if (!allowHrv || fullPeaks.Count < 5)
            return ([.. waveList], [.. wavePeaks], null, null);

        var expectedIbiMs = 60000.0 / Math.Clamp(expectedBpm, MinBpm, MaxBpm);
        var ibis = new List<double>(fullPeaks.Count - 1);
        for (var i = 1; i < fullPeaks.Count; i++)
        {
            var ibi = (_samples[fullPeaks[i]].T - _samples[fullPeaks[i - 1]].T) * 1000.0;
            if (ibi is >= 330 and <= 1350 && Math.Abs(ibi - expectedIbiMs) <= expectedIbiMs * 0.28)
                ibis.Add(ibi);
        }

        if (ibis.Count < 4)
            return ([.. waveList], [.. wavePeaks], null, null);

        double sqDiffSum = 0;
        for (var i = 1; i < ibis.Count; i++)
        {
            var d = ibis[i] - ibis[i - 1];
            sqDiffSum += d * d;
        }
        var rmssd = Math.Sqrt(sqDiffSum / (ibis.Count - 1));
        var meanIbi = ibis.Average();
        return ([.. waveList], [.. wavePeaks], Math.Round(Math.Clamp(rmssd, 4, 180), 1), Math.Round(meanIbi, 0));
    }

    /// <summary>
    /// Optical respiration rate (0.15–0.45 Hz = 9–27 breaths/min) fusing low-frequency facial rPPG
    /// intensity modulation with optional MediaPipe shoulder-rise landmarks.
    /// </summary>
    private double? EstimateRespiration()
    {
        var rppgResp = AnalyzeScalarBand(_respSamples, MinRespirationSeconds, 0.15, 0.45, 0.01);
        var shoulderResp = AnalyzeScalarBand(_shoulderSamples, 10.0, 0.15, 0.45, 0.01);

        if (rppgResp is null && shoulderResp is null) return null;
        if (rppgResp is not null && shoulderResp is not null)
        {
            // When both agree within 4 breaths/min, average; else pick whichever has clearer spectral peak.
            var rBpm = rppgResp.Value.PeakHz * 60.0;
            var sBpm = shoulderResp.Value.PeakHz * 60.0;
            if (Math.Abs(rBpm - sBpm) <= 4.0) return Math.Round((rBpm + sBpm) * 0.5, 1);
            return Math.Round(shoulderResp.Value.Share >= rppgResp.Value.Share ? sBpm : rBpm, 1);
        }

        var winner = shoulderResp ?? rppgResp!.Value;
        return Math.Round(winner.PeakHz * 60.0, 1);
    }

    private static (double PeakHz, double Share)? AnalyzeScalarBand(
        List<ScalarSample> samples, double minSpanSec, double minHz, double maxHz, double stepHz)
    {
        var n = samples.Count;
        if (n < 18) return null;
        var span = samples[^1].T - samples[0].T;
        if (span < minSpanSec) return null;

        // Linear detrend to remove slow drift while preserving 0.15–0.45 Hz breathing cycles.
        var vals = new double[n];
        var meanT = 0.0;
        var meanV = 0.0;
        for (var i = 0; i < n; i++) { meanT += samples[i].T; meanV += samples[i].V; }
        meanT /= n; meanV /= n;

        double num = 0, den = 0;
        for (var i = 0; i < n; i++)
        {
            var dt = samples[i].T - meanT;
            num += dt * (samples[i].V - meanV);
            den += dt * dt;
        }
        var slope = den > 1e-9 ? num / den : 0;
        for (var i = 0; i < n; i++)
        {
            var hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
            vals[i] = (samples[i].V - (meanV + (slope * (samples[i].T - meanT)))) * hann;
        }
        if (StdDev(vals) < 1e-7) return null;

        var bins = (int)Math.Round((maxHz - minHz) / stepHz) + 1;
        var power = new double[bins];
        for (var k = 0; k < bins; k++)
        {
            var hz = minHz + (k * stepHz);
            var w = 2.0 * Math.PI * hz;
            double re = 0, im = 0;
            for (var i = 0; i < n; i++)
            {
                var ph = w * samples[i].T;
                re += vals[i] * Math.Cos(ph);
                im += vals[i] * Math.Sin(ph);
            }
            power[k] = (re * re) + (im * im);
        }

        var peak = 0;
        for (var k = 1; k < bins; k++) if (power[k] > power[peak]) peak = k;
        var total = power.Sum();
        if (total <= 0) return null;

        double near = 0;
        for (var k = Math.Max(0, peak - 2); k <= Math.Min(bins - 1, peak + 2); k++) near += power[k];
        var share = near / total;
        return share >= 0.24 ? (minHz + (peak * stepHz), share) : null;
    }

    private double ComputeDeltaGreenPct(double nowT, double latestG)
    {
        var cutoff = nowT - 1.5;
        double sum = 0;
        int cnt = 0;
        for (var i = _samples.Count - 1; i >= 0 && _samples[i].T >= cutoff; i--)
        {
            sum += _samples[i].CombG;
            cnt++;
        }
        if (cnt < 2) return 0;
        var mean = sum / cnt;
        return mean > 1 ? Math.Clamp(((latestG - mean) / mean) * 100.0, -3.5, 3.5) : 0;
    }

    private double[] ExtractPreviewWave()
    {
        var n = _samples.Count;
        if (n < 4) return [];
        var vals = new double[n];
        for (var i = 0; i < n; i++) vals[i] = _samples[i].CombG;
        Detrend(vals);
        var std = StdDev(vals);
        if (std < 1e-9) return [];
        var result = new double[Math.Min(n, MaxWaveformPoints)];
        var start = n - result.Length;
        for (var i = 0; i < result.Length; i++) result[i] = Math.Round(Math.Clamp(vals[start + i] / std, -2.5, 2.5), 3);
        return result;
    }

    private static (double R, double G, double B) ReadRgb(MultiRoiSample s, StreamKind kind) => kind switch
    {
        StreamKind.Forehead => (s.FhR, s.FhG, s.FhB),
        StreamKind.LeftCheek => (s.LcR, s.LcG, s.LcB),
        StreamKind.RightCheek => (s.RcR, s.RcG, s.RcB),
        _ => (s.CombR, s.CombG, s.CombB),
    };

    private static bool ValidRgb(double r, double g, double b) =>
        double.IsFinite(r) && double.IsFinite(g) && double.IsFinite(b) && r > 1 && g > 1 && b > 1;

    private static double RoiQuality(double glare, double yawFactor)
    {
        var g = double.IsFinite(glare) ? Math.Clamp(glare, 0, 1) : 0;
        return Math.Clamp(1.0 - (g * 2.5), 0.05, 1.0) * yawFactor;
    }

    private void Detrend(double[] values)
    {
        var copy = (double[])values.Clone();
        var from = 0;
        var to = 0;
        var sum = 0.0;
        for (var i = 0; i < copy.Length; i++)
        {
            var t = _samples[i].T;
            while (to < copy.Length && _samples[to].T <= t + (DetrendSeconds / 2)) sum += copy[to++];
            while (_samples[from].T < t - (DetrendSeconds / 2)) sum -= copy[from++];
            values[i] = copy[i] - (sum / Math.Max(1, to - from));
        }
    }

    private static double StdDev(double[] values)
    {
        var mean = values.Average();
        var sum = 0.0;
        foreach (var v in values) sum += (v - mean) * (v - mean);
        return Math.Sqrt(sum / values.Length);
    }

    private static PulseTelemetry EmptyTelemetry() => new(
        null, null, null, null, 0, 0, 0, 0, 0, 0,
        PulseLockState.Searching, "POS", 0.34, 0.33, 0.33,
        null, null, null, [], [], new double[SpectrumBins], new double[SpectrumBins],
        SpectrumMinHz, SpectrumMaxHz, [], false, null, 0);

    private enum StreamKind { Combined, Forehead, LeftCheek, RightCheek }

    private sealed record EvalResult(
        string Algorithm,
        double[] Signal,
        double PeakBpm,
        double PeakHz,
        double PeakShare,
        double SnrDb,
        double[] Spectrum,
        double[] NoiseCurve,
        double NoiseFloor);

    private readonly record struct ScalarSample(double T, double V);

    private readonly record struct MultiRoiSample(
        double T,
        double CombR, double CombG, double CombB,
        double FhR, double FhG, double FhB, double FhQ,
        double LcR, double LcG, double LcB, double LcQ,
        double RcR, double RcG, double RcB, double RcQ,
        double Motion, double YawDeg, bool AllValid);
}
