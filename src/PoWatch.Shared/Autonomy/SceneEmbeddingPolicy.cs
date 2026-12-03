namespace PoWatch.Shared.Autonomy;

/// <summary>Scalar novelty and room-drift signal produced off-thread by the visual scene encoder (Item 20).</summary>
public readonly record struct SceneEmbeddingSignal(
    double NoveltyScore,
    double DriftScore,
    int ClusterId,
    bool CameraDriftSustained,
    bool CaptionFreeHighlightRecommended,
    bool DeduplicateTimelapseFrame);

/// <summary>
/// Item 20: Async Self-Supervised Visual Scene-Embedding &amp; Drift-Aware Policy
/// (75 us cap: 45 us dispatch + 30 us ingest).
/// Consumes non-blocking low-priority visual scene embeddings to drive caption-free highlights,
/// &gt; 30 s sustained camera/room drift detection, and time-lapse frame deduplication.
/// Falls back deterministically to pixel-diff deltas on staleness (soft = 750 ms, max = 3000 ms),
/// GPU preemption, gpuLosses &gt;= 2, or ThermalThrottle.
/// </summary>
public sealed class SceneEmbeddingPolicy : ISensingPolicy
{
    public const string Id = "20.SceneEmbeddingPolicy";
    public const double DispatchCapUs = 45.0;
    public const double IngestCapUs = 30.0;
    public const double TotalBudgetCapUs = DispatchCapUs + IngestCapUs;
    public const double SoftStaleMs = 750.0;
    public const double MaxStaleMs = 3000.0;
    public const double DriftCosineThreshold = 0.38;
    public const double DriftSustainSeconds = 30.0;
    public const double CaptionFreeHighlightThreshold = 0.52;
    public const double TimelapseDuplicateThreshold = 0.10;

    private readonly DoubleBufferedActionSlot<SceneEmbeddingSignal> _signalSlot = new(SoftStaleMs, MaxStaleMs);
    private double? _driftStartedSec;
    private bool _disabledByHardware;

    public string ModuleId => Id;
    public PolicyMode Mode { get; private set; } = PolicyMode.Active;
    public CurriculumStage Stage { get; private set; } = CurriculumStage.CleanSingleSubject;
    public ushort PolicyEpoch { get; private set; } = 1;
    public double BudgetCapMicroseconds => TotalBudgetCapUs;
    public bool IsEnabledForHardware => !_disabledByHardware && Mode != PolicyMode.Deterministic;

    /// <summary>Updates hardware gating: auto-disables on gpuLosses &gt;= 2 or mobile ThermalThrottle/Pause.</summary>
    public bool CanDispatchVisualFrame(int gpuLosses, SensorProtectionState protectionState, bool allowLowPriorityGpu)
    {
        _disabledByHardware = gpuLosses >= CadenceGpuController.MaxGpuLossesBeforeWasm
            || protectionState is SensorProtectionState.ThermalThrottle or SensorProtectionState.ThermalPause;
        return IsEnabledForHardware && allowLowPriorityGpu;
    }

    /// <summary>Publishes a worker-computed embedding distance reading into the double-buffered slot.</summary>
    public void PublishWorkerSignal(
        uint frameSeq,
        double obsTimeMs,
        ushort epoch,
        double noveltyScore,
        double driftScore,
        int clusterId)
    {
        var nowSec = obsTimeMs / 1000.0;
        var clampedNovelty = Math.Clamp(double.IsFinite(noveltyScore) ? noveltyScore : 0.0, 0.0, 1.0);
        var clampedDrift = Math.Clamp(double.IsFinite(driftScore) ? driftScore : 0.0, 0.0, 1.0);

        if (clampedDrift >= DriftCosineThreshold)
        {
            _driftStartedSec ??= nowSec;
        }
        else
        {
            _driftStartedSec = null;
        }

        var driftSustained = _driftStartedSec is { } started && (nowSec - started) >= DriftSustainSeconds;
        var signal = new SceneEmbeddingSignal(
            Math.Round(clampedNovelty, 4),
            Math.Round(clampedDrift, 4),
            clusterId,
            driftSustained,
            CaptionFreeHighlightRecommended: clampedNovelty >= CaptionFreeHighlightThreshold && !driftSustained,
            DeduplicateTimelapseFrame: clampedNovelty <= TimelapseDuplicateThreshold);

        _signalSlot.Publish(frameSeq, obsTimeMs, epoch, signal);
    }

    /// <summary>
    /// Main-thread bounded ingest (&lt;= 30 us): applies stale decay and falls back deterministically
    /// to pixel-diff / 16x9 luma delta when worker output is stale or hardware-disabled.
    /// </summary>
    public StaleIngestResult<SceneEmbeddingSignal> Ingest(
        double nowMs,
        double pixelDiffScore,
        double lumaDelta,
        IFrameBudgetGovernor? governor = null)
    {
        var fallback = PixelDiffFallback(pixelDiffScore, lumaDelta);
        if (!IsEnabledForHardware)
        {
            return new StaleIngestResult<SceneEmbeddingSignal>(fallback, 1.0, 0.0, false, true, 0);
        }

        var result = _signalSlot.Ingest(
            nowMs,
            PolicyEpoch,
            fallback,
            blend: (fresh, fb, w) => new SceneEmbeddingSignal(
                Math.Round((fresh.NoveltyScore * w) + (fb.NoveltyScore * (1.0 - w)), 4),
                Math.Round((fresh.DriftScore * w) + (fb.DriftScore * (1.0 - w)), 4),
                fresh.ClusterId,
                fresh.CameraDriftSustained,
                fresh.CaptionFreeHighlightRecommended && w >= 0.5,
                fresh.DeduplicateTimelapseFrame && fb.DeduplicateTimelapseFrame));

        if (result.UsedFallback) governor?.RecordStaleDrop(Id);
        return result;
    }

    public bool TryPromote(double candidateUtility, double baselineUtility, int constraintViolations, int shadowSamples)
    {
        if (constraintViolations > 0 || shadowSamples < 25 || candidateUtility <= baselineUtility) return false;
        Stage = CurriculumStage.LongHorizonShadowActive;
        Mode = PolicyMode.Active;
        PolicyEpoch++;
        return true;
    }

    public void FallbackToDeterministic()
    {
        Mode = PolicyMode.Deterministic;
        PolicyEpoch++;
        _signalSlot.Clear();
        _driftStartedSec = null;
    }

    public static SceneEmbeddingSignal PixelDiffFallback(double pixelDiffScore, double lumaDelta)
    {
        var diff = Math.Clamp(double.IsFinite(pixelDiffScore) ? pixelDiffScore : 0.0, 0.0, 1.0);
        var luma = Math.Clamp(double.IsFinite(lumaDelta) ? Math.Abs(lumaDelta) : 0.0, 0.0, 1.0);
        var novelty = Math.Clamp((0.8 * diff) + (0.2 * luma), 0.0, 1.0);
        return new SceneEmbeddingSignal(
            Math.Round(novelty, 4),
            Math.Round(luma, 4),
            ClusterId: -1,
            CameraDriftSustained: false,
            CaptionFreeHighlightRecommended: diff >= 0.25,
            DeduplicateTimelapseFrame: diff < 0.015);
    }
}
