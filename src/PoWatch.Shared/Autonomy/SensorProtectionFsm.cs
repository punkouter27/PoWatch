namespace PoWatch.Shared.Autonomy;

/// <summary>Hardware protection state for shelf-phone and browser sensors (Item 2).</summary>
public enum SensorProtectionState
{
    Nominal = 0,
    PowerSave = 1,
    ThermalThrottle = 2,
    ThermalPause = 3,
    BumpStabilize = 4,
    DarkSleep = 5,
}

/// <summary>Hardware telemetry inputs for the sensor protection FSM.</summary>
public readonly record struct SensorHardwareTelemetry(
    double NowSeconds,
    int ThermalLevel,
    bool OnBattery,
    double BatteryCharge,
    double? AmbientLux,
    double? PressureHpa,
    bool DeviceBumped);

/// <summary>Protection output applied by mobile and browser sensing loops.</summary>
public readonly record struct SensorProtectionDecision(
    SensorProtectionState State,
    TimeSpan DetectorInterval,
    bool SuppressMotionAlarms,
    bool ResetPixelBaseline,
    bool PressureSwingDetected,
    string? ThrottleReason);

/// <summary>
/// Item 2: Thermal, Battery &amp; Bump-Gated Sensor Protection FSM (25 us cap).
/// Coordinates battery power-save (3 s), thermal throttling (5 s), thermal pause, dark-room sleep
/// (lux &lt; 1.0), barometer swing flags (&gt;= 2 hPa), and 2.5 s post-bump false-alarm suppression.
/// </summary>
public sealed class SensorProtectionFsm
{
    public const string ModuleId = "02.SensorProtectionFsm";
    public const double BudgetCapUs = 25.0;
    public const double BumpSuppressSeconds = 2.5;
    public const double DarkLuxThreshold = 1.0;
    public const double WakeLuxThreshold = 2.5;
    public const double PressureSwingHpa = 2.0;

    private SensorProtectionState _state = SensorProtectionState.Nominal;
    private double _bumpUntilSec = double.NegativeInfinity;
    private double? _baselinePressureHpa;

    public SensorProtectionState State => _state;

    public SensorProtectionDecision Evaluate(in SensorHardwareTelemetry telemetry)
    {
        var resetBaseline = false;
        if (telemetry.DeviceBumped)
        {
            _bumpUntilSec = telemetry.NowSeconds + BumpSuppressSeconds;
            resetBaseline = true;
        }

        var pressureSwing = false;
        if (telemetry.PressureHpa is { } hpa && double.IsFinite(hpa))
        {
            if (_baselinePressureHpa is null)
            {
                _baselinePressureHpa = hpa;
            }
            else if (Math.Abs(hpa - _baselinePressureHpa.Value) >= PressureSwingHpa)
            {
                pressureSwing = true;
                _baselinePressureHpa = hpa;
            }
        }

        var suppressingBump = telemetry.NowSeconds <= _bumpUntilSec;

        if (telemetry.ThermalLevel >= 4)
        {
            _state = SensorProtectionState.ThermalPause;
            return new SensorProtectionDecision(
                _state,
                TimeSpan.MaxValue,
                suppressingBump,
                resetBaseline,
                pressureSwing,
                "phone too hot — detector paused");
        }

        if (suppressingBump)
        {
            _state = SensorProtectionState.BumpStabilize;
            return new SensorProtectionDecision(
                _state,
                TimeSpan.FromSeconds(2),
                SuppressMotionAlarms: true,
                resetBaseline,
                pressureSwing,
                "camera bumped — stabilizing frame");
        }

        if (telemetry.ThermalLevel >= 3)
        {
            _state = SensorProtectionState.ThermalThrottle;
            return new SensorProtectionDecision(
                _state,
                TimeSpan.FromSeconds(5),
                SuppressMotionAlarms: false,
                resetBaseline,
                pressureSwing,
                "phone hot — detector slowed");
        }

        if (telemetry.AmbientLux is { } lux && double.IsFinite(lux))
        {
            var isDark = _state == SensorProtectionState.DarkSleep
                ? lux < WakeLuxThreshold
                : lux < DarkLuxThreshold;
            if (isDark)
            {
                _state = SensorProtectionState.DarkSleep;
                return new SensorProtectionDecision(
                    _state,
                    TimeSpan.FromSeconds(5),
                    SuppressMotionAlarms: false,
                    resetBaseline,
                    pressureSwing,
                    "dark room — detector slowed");
            }
        }

        if (telemetry.OnBattery && telemetry.BatteryCharge is >= 0 and < 0.30)
        {
            _state = SensorProtectionState.PowerSave;
            return new SensorProtectionDecision(
                _state,
                TimeSpan.FromSeconds(3),
                SuppressMotionAlarms: false,
                resetBaseline,
                pressureSwing,
                "battery low — detector slowed");
        }

        _state = SensorProtectionState.Nominal;
        return new SensorProtectionDecision(
            _state,
            TimeSpan.FromSeconds(1),
            SuppressMotionAlarms: false,
            resetBaseline,
            pressureSwing,
            ThrottleReason: null);
    }
}
