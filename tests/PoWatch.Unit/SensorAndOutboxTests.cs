using PoWatch.Shared.Services;
using Xunit;

namespace PoWatch.Unit;

public sealed class SensorAndOutboxTests
{
    [Fact]
    public void Sensor_protection_fsm_handles_bump_thermal_dark_and_battery()
    {
        var fsm = new SensorProtectionFsm();
        var bumped = fsm.Evaluate(new SensorHardwareTelemetry(10, 0, false, 1.0, 120, 1013.0, DeviceBumped: true));
        Assert.Equal(SensorProtectionState.BumpStabilize, bumped.State);
        Assert.True(bumped.SuppressMotionAlarms);
        Assert.True(bumped.ResetPixelBaseline);

        var hot = fsm.Evaluate(new SensorHardwareTelemetry(14, 4, false, 1.0, 120, 1016.0, DeviceBumped: false));
        Assert.Equal(SensorProtectionState.ThermalPause, hot.State);
        Assert.True(hot.PressureSwingDetected);
        Assert.Equal(TimeSpan.MaxValue, hot.DetectorInterval);

        var dark = fsm.Evaluate(new SensorHardwareTelemetry(20, 0, false, 1.0, 0.4, 1016.0, DeviceBumped: false));
        Assert.Equal(SensorProtectionState.DarkSleep, dark.State);
        Assert.Equal(TimeSpan.FromSeconds(5), dark.DetectorInterval);

        var lowBattery = fsm.Evaluate(new SensorHardwareTelemetry(25, 0, OnBattery: true, BatteryCharge: 0.20, 50.0, 1016.0, DeviceBumped: false));
        Assert.Equal(SensorProtectionState.PowerSave, lowBattery.State);
        Assert.Equal(TimeSpan.FromSeconds(3), lowBattery.DetectorInterval);
    }

    [Fact]
    public void Outbox_flush_planner_prioritizes_ticks_and_backs_off_when_offline()
    {
        var outbox = new OutboxFlushPlanner();
        var drain = outbox.Plan(10, pendingTicks: 20, pendingBlobs: 4, storageFillRatio: 0.95);
        Assert.Equal(OutboxSyncMode.DrainRecovery, drain.Mode);
        Assert.False(drain.AllowSnapshotBlobUpload);
        Assert.True(drain.PruneLowestUtilityBlobs);

        outbox.RecordTransportFailure();
        outbox.RecordTransportFailure();
        var offline = outbox.Plan(12, pendingTicks: 20, pendingBlobs: 4, storageFillRatio: 0.5);
        Assert.Equal(OutboxSyncMode.OfflineBuffer, offline.Mode);
        Assert.True(offline.NextFlushDelaySeconds >= 6.0);

        outbox.RecordSuccess(85);
        var online = outbox.Plan(18, pendingTicks: 2, pendingBlobs: 0, storageFillRatio: 0.1);
        Assert.Equal(OutboxSyncMode.OnlineDirect, online.Mode);
        Assert.True(online.AllowSnapshotBlobUpload);
    }
}
