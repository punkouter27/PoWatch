namespace PoWatch.Shared.Autonomy;

/// <summary>Sensing worker pipelines managed by the utility arbiter (Item 4).</summary>
public enum SensingPipeline
{
    Detector = 0,
    Pose = 1,
    FaceMesh = 2,
    FaceReader = 3,
    Audio = 4,
    Captions = 5,
}

/// <summary>User hard overrides: false always disables the pipeline regardless of utility.</summary>
public readonly record struct SensingUserOverrides(
    bool AllowDetector = true,
    bool AllowPose = true,
    bool AllowFaceMesh = true,
    bool AllowFaceReader = true,
    bool AllowAudio = true,
    bool AllowCaptions = true);

/// <summary>Live scene telemetry driving marginal information-gain utility.</summary>
public readonly record struct SensingStackContext(
    double NowSeconds,
    double PixelMotion,
    int PeopleInFrame,
    double SecondsSinceLastFace,
    double SecondsSinceLastPerson,
    double AudioRms,
    double GpuPressure,
    double ThermalPressure);

/// <summary>Per-pipeline utility score and desired active state.</summary>
public readonly record struct PipelineUtilityDecision(
    SensingPipeline Pipeline,
    double Utility,
    bool Active,
    bool LockedByOverride);

/// <summary>
/// Item 4: Multi-Objective Sensing Stack &amp; Preset Utility Arbiter (45 us cap).
/// Scores each on-device sensing pipeline by marginal information gain minus compute/thermal cost
/// and enforces 15 s toggle hysteresis so workers never thrash model loads.
/// </summary>
public sealed class SensingStackArbiter
{
    public const string ModuleId = "04.SensingStackArbiter";
    public const double BudgetCapUs = 45.0;
    public const double ToggleHysteresisSeconds = 15.0;
    public const double ActivationThreshold = 0.05;

    private const double WeightInfo = 1.0;
    private const double WeightGpu = 0.45;
    private const double WeightThermal = 0.40;

    private readonly bool[] _active = [true, true, true, true, true, true];
    private readonly double[] _lastToggleSec = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];

    public IReadOnlyList<PipelineUtilityDecision> Evaluate(in SensingStackContext ctx, in SensingUserOverrides overrides)
    {
        var results = new PipelineUtilityDecision[6];
        for (var i = 0; i < 6; i++)
        {
            var pipeline = (SensingPipeline)i;
            var allowed = IsAllowed(pipeline, overrides);
            if (!allowed)
            {
                _active[i] = false;
                results[i] = new PipelineUtilityDecision(pipeline, double.NegativeInfinity, false, true);
                continue;
            }

            var (infoGain, gpuCost, powerCost) = ComputeFactors(pipeline, ctx);
            var utility = (WeightInfo * infoGain) - (WeightGpu * gpuCost * ctx.GpuPressure) - (WeightThermal * powerCost * ctx.ThermalPressure);

            var wantActive = utility >= ActivationThreshold;
            if (wantActive != _active[i] && ctx.NowSeconds - _lastToggleSec[i] >= ToggleHysteresisSeconds)
            {
                _active[i] = wantActive;
                _lastToggleSec[i] = ctx.NowSeconds;
            }

            results[i] = new PipelineUtilityDecision(pipeline, Math.Round(utility, 4), _active[i], false);
        }

        return results;
    }

    private static bool IsAllowed(SensingPipeline pipeline, in SensingUserOverrides o) => pipeline switch
    {
        SensingPipeline.Detector => o.AllowDetector,
        SensingPipeline.Pose => o.AllowPose,
        SensingPipeline.FaceMesh => o.AllowFaceMesh,
        SensingPipeline.FaceReader => o.AllowFaceReader,
        SensingPipeline.Audio => o.AllowAudio,
        SensingPipeline.Captions => o.AllowCaptions,
        _ => false,
    };

    private static (double Info, double GpuCost, double PowerCost) ComputeFactors(SensingPipeline pipeline, in SensingStackContext ctx) => pipeline switch
    {
        SensingPipeline.Detector => (0.65 + (0.35 * Math.Clamp(ctx.PixelMotion * 5.0, 0, 1)), 0.35, 0.35),
        SensingPipeline.Pose => (ctx.PeopleInFrame > 0 ? 0.80 : (ctx.SecondsSinceLastPerson < 30 ? 0.25 : 0.02), 0.35, 0.45),
        SensingPipeline.FaceMesh => (ctx.PeopleInFrame > 0 ? 0.85 : (ctx.SecondsSinceLastFace < 45 ? 0.20 : 0.02), 0.20, 0.30),
        SensingPipeline.FaceReader => (ctx.SecondsSinceLastFace < 60 && ctx.PeopleInFrame > 0 ? 0.75 : 0.01, 0.30, 0.65),
        SensingPipeline.Audio => (0.45 + (0.50 * Math.Clamp(ctx.AudioRms * 3.0, 0, 1)), 0.05, 0.15),
        SensingPipeline.Captions => (0.30 + (0.65 * Math.Clamp(ctx.PixelMotion * 6.0, 0, 1)) + (ctx.PeopleInFrame > 0 ? 0.15 : 0.0), 0.90, 0.85),
        _ => (0, 1, 1),
    };
}
