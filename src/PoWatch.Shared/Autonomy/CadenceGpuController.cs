using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Operating regime of the hysteretic cadence and GPU-turn controller (Item 1).</summary>
public enum CadenceRegime
{
    Idle = 0,
    Calm = 1,
    Active = 2,
    Burst = 3,
    GpuBackoff = 4,
}

/// <summary>Output control vector computed within the 35 us main-thread budget cap.</summary>
public readonly record struct CadenceControlDecision(
    CadenceRegime Regime,
    double DetectorHz,
    int CaptionIntervalSeconds,
    int PoseStride,
    bool ForceWasm,
    bool AllowLowPriorityGpu);

/// <summary>
/// Item 1: Hysteretic Multi-Model Cadence &amp; GPU-Turn Controller (35 us cap).
/// Uses a bounded PID latency/motion regulator plus a 5-state Schmitt-trigger FSM with asymmetric
/// dwell hysteresis (0.5 s upshift, 4.0 s downshift) to arbitrate RF-DETR, pose, landmarks, and VLM turns.
/// </summary>
public sealed class CadenceGpuController
{
    public const string ModuleId = "01.CadenceGpuController";
    public const double BudgetCapUs = 35.0;
    public const double MinDetectorHz = 0.2;
    public const double MaxDetectorHz = 2.0;
    public const double UpshiftDwellSeconds = 0.5;
    public const double DownshiftDwellSeconds = 4.0;
    public const int MaxGpuLossesBeforeWasm = 2;

    private const double TargetGpuWaitMs = 120.0;
    private const double Kp = 0.45;
    private const double Ki = 0.08;
    private const double Kd = 0.12;

    private CadenceRegime _regime = CadenceRegime.Calm;
    private double _regimeSinceSec;
    private double _smoothedMotion;
    private double _smoothedLatencyMs = 60.0;
    private double _integralError;
    private double _prevError;
    private double _lastStepSec = double.NaN;

    public CadenceRegime Regime => _regime;

    public CadenceControlDecision Step(
        double nowSeconds,
        double pixelMotion,
        double detectorLatencyMs,
        double gpuQueueWaitMs,
        int gpuLosses,
        int baseCaptionSeconds = 15)
    {
        var forceWasm = gpuLosses >= MaxGpuLossesBeforeWasm;
        var dt = double.IsNaN(_lastStepSec) ? 1.0 : Math.Clamp(nowSeconds - _lastStepSec, 0.01, 5.0);
        _lastStepSec = nowSeconds;

        var clampedMotion = Math.Clamp(double.IsFinite(pixelMotion) ? pixelMotion : 0, 0.0, 1.0);
        var clampedLatency = Math.Clamp(double.IsFinite(detectorLatencyMs) ? detectorLatencyMs : 60.0, 1.0, 5000.0);
        var clampedWait = Math.Clamp(double.IsFinite(gpuQueueWaitMs) ? gpuQueueWaitMs : 0.0, 0.0, 5000.0);

        _smoothedMotion = (0.25 * clampedMotion) + (0.75 * _smoothedMotion);
        _smoothedLatencyMs = (0.20 * clampedLatency) + (0.80 * _smoothedLatencyMs);

        // PID pressure term: positive when GPU/latency is under target, negative when saturated.
        var error = (TargetGpuWaitMs - (clampedWait + (_smoothedLatencyMs * 0.5))) / TargetGpuWaitMs;
        _integralError = Math.Clamp(_integralError + (error * dt), -1.5, 1.5);
        var derivative = (error - _prevError) / dt;
        _prevError = error;
        var pidScale = Math.Clamp(1.0 + (Kp * error) + (Ki * _integralError) + (Kd * derivative), 0.35, 1.6);

        var desired = ClassifyDesiredRegime(_smoothedMotion, clampedWait, _smoothedLatencyMs, forceWasm);
        TransitionWithHysteresis(desired, nowSeconds);

        var rawHz = _regime switch
        {
            CadenceRegime.Idle => 0.35,
            CadenceRegime.Calm => 0.85,
            CadenceRegime.Active => 1.35,
            CadenceRegime.Burst => 1.90,
            CadenceRegime.GpuBackoff => 0.30,
            _ => 0.85,
        };

        var detectorHz = Math.Clamp(rawHz * (forceWasm ? 0.65 : pidScale), MinDetectorHz, MaxDetectorHz);
        var motionNorm = Math.Clamp(_smoothedMotion / VlmScheduler.BusyMotion, 0.0, 1.0);
        var captionSeconds = AdaptiveCadence.ScoreToIntervalSeconds(motionNorm, baseCaptionSeconds);
        if (_regime == CadenceRegime.GpuBackoff || forceWasm)
        {
            captionSeconds = Math.Clamp(captionSeconds + 8, AdaptiveCadence.ActiveCeilingSeconds, AdaptiveCadence.IdleFloorSeconds);
        }

        var poseStride = _regime switch
        {
            CadenceRegime.Burst => 2,
            CadenceRegime.Active => 3,
            CadenceRegime.Calm => 4,
            CadenceRegime.Idle => 6,
            CadenceRegime.GpuBackoff => 8,
            _ => 3,
        };

        return new CadenceControlDecision(
            _regime,
            Math.Round(detectorHz, 3),
            captionSeconds,
            poseStride,
            forceWasm,
            AllowLowPriorityGpu: !forceWasm && _regime is CadenceRegime.Idle or CadenceRegime.Calm && clampedWait < 80.0);
    }

    private CadenceRegime ClassifyDesiredRegime(double motion, double waitMs, double latencyMs, bool forceWasm)
    {
        if (!forceWasm && (waitMs >= 450.0 || latencyMs >= 650.0)) return CadenceRegime.GpuBackoff;

        // Schmitt-trigger thresholds widen based on current state to avoid boundary chatter.
        return _regime switch
        {
            CadenceRegime.Idle when motion >= 0.025 => CadenceRegime.Calm,
            CadenceRegime.Calm when motion < 0.010 => CadenceRegime.Idle,
            CadenceRegime.Calm when motion >= 0.080 => CadenceRegime.Active,
            CadenceRegime.Active when motion < 0.045 => CadenceRegime.Calm,
            CadenceRegime.Active when motion >= 0.160 => CadenceRegime.Burst,
            CadenceRegime.Burst when motion < 0.105 => CadenceRegime.Active,
            CadenceRegime.GpuBackoff when waitMs < 200.0 && latencyMs < 320.0 => CadenceRegime.Calm,
            _ => _regime,
        };
    }

    private void TransitionWithHysteresis(CadenceRegime desired, double nowSeconds)
    {
        if (desired == _regime) return;
        var elapsed = nowSeconds - _regimeSinceSec;
        var isUrgent = desired == CadenceRegime.GpuBackoff || (int)desired > (int)_regime;
        var requiredDwell = isUrgent ? UpshiftDwellSeconds : DownshiftDwellSeconds;
        if (elapsed >= requiredDwell)
        {
            _regime = desired;
            _regimeSinceSec = nowSeconds;
        }
    }
}
