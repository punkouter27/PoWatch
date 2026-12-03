namespace PoWatch.Shared.Autonomy;

/// <summary>Network sync regime for the durable outbox planner (Item 9).</summary>
public enum OutboxSyncMode
{
    OnlineDirect = 0,
    CoalescedBatch = 1,
    OfflineBuffer = 2,
    DrainRecovery = 3,
}

/// <summary>Flush decision prioritizing compact 10 s ticks ahead of heavier highlight blobs.</summary>
public readonly record struct OutboxFlushDecision(
    OutboxSyncMode Mode,
    int MaxTickBatchesThisPass,
    bool AllowSnapshotBlobUpload,
    double NextFlushDelaySeconds,
    bool PruneLowestUtilityBlobs);

/// <summary>
/// Item 9: Bandwidth &amp; Outbox-Aware Tick-Flush Planner (30 us cap).
/// Uses a token-bucket planner over measured RTT, failure streak, and outbox fill ratio to keep
/// 10-second telemetry rollups continuous under degraded links while respecting the 2-day quota cap.
/// </summary>
public sealed class OutboxFlushPlanner
{
    public const string ModuleId = "09.OutboxFlushPlanner";
    public const double BudgetCapUs = 30.0;
    public const double MaxBackoffSeconds = 60.0;
    public const double QuotaPruneFillRatio = 0.90;

    private OutboxSyncMode _mode = OutboxSyncMode.OnlineDirect;
    private double _smoothedRttMs = 120.0;
    private double _tokens = 6.0;
    private int _consecutiveFailures;
    private double _lastRefillSec = double.NaN;

    public OutboxSyncMode Mode => _mode;

    public void RecordSuccess(double rttMs)
    {
        _consecutiveFailures = 0;
        if (double.IsFinite(rttMs) && rttMs > 0)
        {
            _smoothedRttMs = (0.3 * rttMs) + (0.7 * _smoothedRttMs);
        }
    }

    public void RecordTransportFailure() => _consecutiveFailures = Math.Min(10, _consecutiveFailures + 1);

    public OutboxFlushDecision Plan(
        double nowSeconds,
        int pendingTicks,
        int pendingBlobs,
        double storageFillRatio)
    {
        var dt = double.IsNaN(_lastRefillSec) ? 2.0 : Math.Clamp(nowSeconds - _lastRefillSec, 0.0, 30.0);
        _lastRefillSec = nowSeconds;

        var refillPerSec = _smoothedRttMs > 1000 ? 0.5 : _smoothedRttMs > 400 ? 1.5 : 3.0;
        _tokens = Math.Min(12.0, _tokens + (dt * refillPerSec));

        var fill = Math.Clamp(double.IsFinite(storageFillRatio) ? storageFillRatio : 0.0, 0.0, 1.0);
        var pruneBlobs = fill >= QuotaPruneFillRatio && pendingBlobs > 0;

        if (_consecutiveFailures >= 2)
        {
            _mode = OutboxSyncMode.OfflineBuffer;
            var backoff = Math.Min(MaxBackoffSeconds, Math.Pow(2, _consecutiveFailures) * 1.5);
            return new OutboxFlushDecision(_mode, 1, AllowSnapshotBlobUpload: false, backoff, pruneBlobs);
        }

        if (pendingTicks > 8)
        {
            _mode = OutboxSyncMode.DrainRecovery;
            var budget = Math.Clamp((int)Math.Floor(_tokens), 1, 8);
            _tokens = Math.Max(0.0, _tokens - budget);
            // Prioritize ticks strictly ahead of blobs during drain recovery.
            return new OutboxFlushDecision(_mode, budget, AllowSnapshotBlobUpload: pendingTicks <= 12 && _smoothedRttMs < 400, 1.5, pruneBlobs);
        }

        if (_smoothedRttMs >= 450.0 || _consecutiveFailures == 1)
        {
            _mode = OutboxSyncMode.CoalescedBatch;
            var budget = Math.Clamp((int)Math.Floor(_tokens), 1, 3);
            _tokens = Math.Max(0.0, _tokens - budget);
            return new OutboxFlushDecision(_mode, budget, AllowSnapshotBlobUpload: pendingTicks == 0, 4.0, pruneBlobs);
        }

        _mode = OutboxSyncMode.OnlineDirect;
        var directBudget = Math.Clamp((int)Math.Floor(_tokens), 1, 6);
        _tokens = Math.Max(0.0, _tokens - Math.Min(directBudget, Math.Max(1, pendingTicks)));
        return new OutboxFlushDecision(_mode, directBudget, AllowSnapshotBlobUpload: true, 2.0, pruneBlobs);
    }
}
