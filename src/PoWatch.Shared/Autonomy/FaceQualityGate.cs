namespace PoWatch.Shared.Autonomy;

/// <summary>Optical and geometric inputs for one face observation (strictly physical, ADR 0004 compliant).</summary>
public readonly record struct FaceQualityInput(
    double YawDeg,
    double PitchDeg,
    double RollDeg,
    double InterOcularFraction,
    double RoiMeanLuma,
    double ClippedPixelShare,
    double BlurProxy,
    double ChromSnr,
    double PulseSampleRateHz,
    double? CandidateHeartRateBpm);

/// <summary>Continuous reliability score and downstream gating decisions (Item 14).</summary>
public readonly record struct FaceQualityAssessment(
    double Reliability,
    bool AllowPrototypeLearn,
    bool AllowTrendUpdate,
    bool AllowPulseReading,
    string Reason);

/// <summary>
/// Item 14: Pose-Gated Face-Quality &amp; Lighting Reliability Evaluator (55 us cap).
/// Scores continuous optical/pose reliability q in [0, 1] from head orientation, inter-ocular size,
/// ROI exposure clipping, blur, and CHROM SNR to gate FaceLabeler.Learn, FaceTrends, and PulseEstimator
/// (42-180 BPM physiological band, &gt;= 12 Hz sampling). Strictly physical validity — ADR 0004 compliant.
/// </summary>
public static class FaceQualityGate
{
    public const string ModuleId = "14.FaceQualityGate";
    public const double BudgetCapUs = 55.0;
    public const double MinLearnReliability = 0.55;
    public const double MinTrendReliability = 0.35;
    public const double MinPulseReliability = 0.50;
    public const double MinPulseSampleRateHz = 12.0;
    public const double MinPhysiologicalBpm = 42.0;
    public const double MaxPhysiologicalBpm = 180.0;

    public static FaceQualityAssessment Evaluate(in FaceQualityInput input)
    {
        var yawScore = Math.Clamp(1.0 - (Math.Abs(Safe(input.YawDeg)) / 42.0), 0.0, 1.0);
        var pitchScore = Math.Clamp(1.0 - (Math.Abs(Safe(input.PitchDeg)) / 35.0), 0.0, 1.0);
        var rollScore = Math.Clamp(1.0 - (Math.Abs(Safe(input.RollDeg)) / 30.0), 0.0, 1.0);
        var poseScore = (0.45 * yawScore) + (0.35 * pitchScore) + (0.20 * rollScore);

        var sizeScore = Math.Clamp((Safe(input.InterOcularFraction) - 0.03) / 0.09, 0.0, 1.0);

        // Ideal face ROI luminance sits in [0.22, 0.78] with minimal highlight/shadow clipping.
        var luma = Math.Clamp(Safe(input.RoiMeanLuma), 0.0, 1.0);
        var lumaDist = luma < 0.22 ? (0.22 - luma) / 0.22 : luma > 0.78 ? (luma - 0.78) / 0.22 : 0.0;
        var exposureScore = Math.Clamp((1.0 - lumaDist) * (1.0 - Math.Clamp(Safe(input.ClippedPixelShare) * 2.5, 0.0, 1.0)), 0.0, 1.0);

        var sharpnessScore = Math.Clamp(Safe(input.BlurProxy), 0.0, 1.0);
        var snrScore = Math.Clamp(Safe(input.ChromSnr) / 4.0, 0.0, 1.0);

        var reliability = Math.Clamp(
            (0.35 * poseScore)
            + (0.20 * sizeScore)
            + (0.25 * exposureScore)
            + (0.15 * sharpnessScore)
            + (0.05 * snrScore),
            0.0,
            1.0);

        var allowLearn = reliability >= MinLearnReliability && poseScore >= 0.45 && exposureScore >= 0.40;
        var allowTrend = reliability >= MinTrendReliability;

        var bpmOk = input.CandidateHeartRateBpm is null
            || (double.IsFinite(input.CandidateHeartRateBpm.Value)
                && input.CandidateHeartRateBpm.Value >= MinPhysiologicalBpm
                && input.CandidateHeartRateBpm.Value <= MaxPhysiologicalBpm);
        var allowPulse = reliability >= MinPulseReliability
            && Safe(input.PulseSampleRateHz) >= MinPulseSampleRateHz
            && Safe(input.ChromSnr) >= 1.5
            && bpmOk;

        var reason = poseScore < 0.40 ? "oblique-pose"
            : exposureScore < 0.35 ? "poor-lighting"
            : sizeScore < 0.30 ? "face-too-small"
            : sharpnessScore < 0.35 ? "motion-blur"
            : "clear";

        return new FaceQualityAssessment(
            Math.Round(reliability, 4),
            allowLearn,
            allowTrend,
            allowPulse,
            reason);
    }

    private static double Safe(double v) => double.IsFinite(v) ? v : 0.0;
}
