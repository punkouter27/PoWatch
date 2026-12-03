namespace PoWatch.Shared.Autonomy;

/// <summary>Per-metric ergonomic nudge state (Item 3).</summary>
public enum ErgonomicNudgeState
{
    Neutral = 0,
    Accumulating = 1,
    NudgeArmed = 2,
    Cooldown = 3,
    Recovering = 4,
}

/// <summary>Snapshot of ergonomic nudge buckets and active advisories (strictly geometric, ADR 0004 compliant).</summary>
public readonly record struct ErgonomicNudgeSnapshot(
    ErgonomicNudgeState TooCloseState,
    ErgonomicNudgeState HeadDownState,
    ErgonomicNudgeState SittingState,
    bool ShouldNudgeTooClose,
    bool ShouldNudgeHeadDown,
    bool ShouldNudgeBreak,
    bool DeferredByCall,
    int RejectedJitterFrames);

/// <summary>
/// Item 3: Biomechanical &amp; Ergonomic Nudge Gatekeeper (30 us cap).
/// Uses leaky-bucket integration with posture-recovery hysteresis, frame-to-frame pitch jitter rejection
/// (&gt; 45 deg/frame), and automatic deferral of non-urgent nudges while a call is active.
/// </summary>
public sealed class ErgonomicNudgeGatekeeper(
    double tooCloseThresholdSec = 30.0,
    double headDownThresholdSec = 120.0,
    double sitBreakThresholdSec = 2700.0,
    double cooldownSec = 300.0)
{
    public const string ModuleId = "03.ErgonomicNudgeGatekeeper";
    public const double BudgetCapUs = 30.0;
    public const double MaxPitchJumpDeg = 45.0;
    public const double HeadDownDegrees = 18.0;

    private readonly LeakyBucket _tooClose = new(Math.Max(5.0, tooCloseThresholdSec), cooldownSec);
    private readonly LeakyBucket _headDown = new(Math.Max(10.0, headDownThresholdSec), cooldownSec);
    private readonly LeakyBucket _sitting = new(Math.Max(60.0, sitBreakThresholdSec), cooldownSec);

    private double? _lastPitchDeg;
    private double _lastStepSec = double.NaN;
    private int _rejectedJitterFrames;

    public ErgonomicNudgeSnapshot Step(
        double nowSeconds,
        bool facePresent,
        bool tooClose,
        double pitchDeg,
        bool isSitting,
        bool inCall)
    {
        var dt = double.IsNaN(_lastStepSec) ? 0.5 : Math.Clamp(nowSeconds - _lastStepSec, 0.0, 2.0);
        _lastStepSec = nowSeconds;

        var headDownActive = false;
        if (facePresent && double.IsFinite(pitchDeg))
        {
            if (_lastPitchDeg is { } prev && Math.Abs(pitchDeg - prev) > MaxPitchJumpDeg)
            {
                _rejectedJitterFrames++;
                headDownActive = prev >= HeadDownDegrees;
            }
            else
            {
                _lastPitchDeg = pitchDeg;
                headDownActive = pitchDeg >= HeadDownDegrees;
            }
        }
        else if (!facePresent)
        {
            _lastPitchDeg = null;
        }

        var nudgeTooClose = _tooClose.Step(nowSeconds, dt, facePresent && tooClose, inCall);
        var nudgeHeadDown = _headDown.Step(nowSeconds, dt, facePresent && headDownActive, inCall);
        var nudgeBreak = _sitting.Step(nowSeconds, dt, isSitting, inCall);

        var deferred = inCall && (_tooClose.IsArmed || _headDown.IsArmed || _sitting.IsArmed);

        return new ErgonomicNudgeSnapshot(
            _tooClose.State,
            _headDown.State,
            _sitting.State,
            nudgeTooClose,
            nudgeHeadDown,
            nudgeBreak,
            deferred,
            _rejectedJitterFrames);
    }

    private sealed class LeakyBucket(double thresholdSec, double cooldownSec)
    {
        private double _levelSec;
        private double _cooldownUntilSec = double.NegativeInfinity;

        public ErgonomicNudgeState State { get; private set; } = ErgonomicNudgeState.Neutral;
        public bool IsArmed => State == ErgonomicNudgeState.NudgeArmed;

        public bool Step(double nowSec, double dt, bool active, bool deferNudge)
        {
            if (active)
            {
                _levelSec = Math.Min(thresholdSec * 1.25, _levelSec + dt);
            }
            else
            {
                // Leaky recovery drains at 2x rate so brief posture resets recover cleanly without instant zeroing.
                _levelSec = Math.Max(0.0, _levelSec - (dt * 2.0));
            }

            if (nowSec < _cooldownUntilSec)
            {
                State = _levelSec <= 0.1 ? ErgonomicNudgeState.Neutral : ErgonomicNudgeState.Cooldown;
                return false;
            }

            if (_levelSec >= thresholdSec)
            {
                if (deferNudge)
                {
                    State = ErgonomicNudgeState.NudgeArmed;
                    return false;
                }

                State = ErgonomicNudgeState.Cooldown;
                _cooldownUntilSec = nowSec + cooldownSec;
                _levelSec = thresholdSec * 0.25;
                return true;
            }

            if (_levelSec <= 0.05)
            {
                State = ErgonomicNudgeState.Neutral;
            }
            else
            {
                State = active ? ErgonomicNudgeState.Accumulating : ErgonomicNudgeState.Recovering;
            }

            return false;
        }
    }
}
