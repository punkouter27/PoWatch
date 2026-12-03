using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Discrete VLM scheduling action produced by the contextual-bandit / offline-RL policy (Item 18).</summary>
public enum RlCaptionActionKind
{
    Skip = 0,
    Defer10s = 1,
    RunFastCaption = 2,
    RunRichCaption = 3,
}

/// <summary>Action payload returned from the RL worker via the double-buffered register.</summary>
public readonly record struct RlCaptionAction(
    RlCaptionActionKind Kind,
    double Confidence,
    double ExpectedNovelty,
    int MaxTokens);

/// <summary>16-float observation vector dispatched to the off-thread RL policy worker.</summary>
public readonly record struct RlCaptionObservation(
    double SmoothedMotion,
    double DetectorClassDelta,
    double SecondsSinceLastCaption,
    double LastCaptionNovelty,
    double GpuLoad,
    double PresetNorm,
    double OccupancyNorm,
    double AudioRms,
    double LuminanceDelta,
    double RecentSuccessRate,
    bool SceneChanged)
{
    public const int FeatureCount = 16;

    public float[] ToFeatureVector() =>
    [
        1.0f, // bias
        (float)Math.Clamp(SmoothedMotion / VlmScheduler.BusyMotion, 0.0, 1.0),
        (float)Math.Clamp(DetectorClassDelta, 0.0, 1.0),
        (float)Math.Clamp(SecondsSinceLastCaption / 60.0, 0.0, 2.0),
        (float)Math.Clamp(LastCaptionNovelty, 0.0, 1.0),
        (float)Math.Clamp(GpuLoad, 0.0, 1.0),
        (float)Math.Clamp(PresetNorm, 0.0, 1.0),
        (float)Math.Clamp(OccupancyNorm, 0.0, 1.0),
        (float)Math.Clamp(AudioRms, 0.0, 1.0),
        (float)Math.Clamp(LuminanceDelta, 0.0, 1.0),
        (float)Math.Clamp(RecentSuccessRate, 0.0, 1.0),
        SceneChanged ? 1.0f : 0.0f,
        (float)Math.Clamp(SmoothedMotion * (SceneChanged ? 1.0 : 0.25), 0.0, 1.0),
        (float)Math.Clamp((SecondsSinceLastCaption / 120.0) * (1.0 - GpuLoad), 0.0, 1.0),
        (float)Math.Clamp(LastCaptionNovelty * OccupancyNorm, 0.0, 1.0),
        (float)Math.Clamp(1.0 - GpuLoad, 0.0, 1.0),
    ];
}

/// <summary>
/// Item 18: Async Contextual-Bandit / Offline-RL VLM Caption &amp; Cadence Policy
/// (75 us cap: 45 us dispatch + 30 us ingest).
/// Uses a 4-slot SPSC observation ring and double-buffered action register (soft = 250 ms, max = 1000 ms)
/// with deterministic fallback to AdaptiveCadence + SameSceneEvery (2 min) and hard [5 s, 30 s] safety rails.
/// </summary>
public sealed class RlCaptionPolicy : ISensingPolicy
{
    public const string Id = "18.RlCaptionPolicy";
    public const double DispatchCapUs = 45.0;
    public const double IngestCapUs = 30.0;
    public const double TotalBudgetCapUs = DispatchCapUs + IngestCapUs;
    public const double SoftStaleMs = 250.0;
    public const double MaxStaleMs = 1000.0;
    public const int MinPromotionShadowSamples = 30;

    // Compact diagonal-LinUCB weights per action (4 actions x 16 features = 64 floats, < 1 KB).
    private readonly double[][] _weights;
    private readonly double[][] _diagPrec;
    private readonly SpscObservationRing<float[]> _obsRing = new(capacity: 4);
    private readonly DoubleBufferedActionSlot<RlCaptionAction> _actionSlot = new(SoftStaleMs, MaxStaleMs);

    public RlCaptionPolicy(PolicyMode initialMode = PolicyMode.Shadow, CurriculumStage stage = CurriculumStage.SyntheticSandbox)
    {
        Mode = initialMode;
        Stage = stage;
        _weights = new double[4][];
        _diagPrec = new double[4][];
        for (var a = 0; a < 4; a++)
        {
            _weights[a] = new double[RlCaptionObservation.FeatureCount];
            _diagPrec[a] = new double[RlCaptionObservation.FeatureCount];
            Array.Fill(_diagPrec[a], 1.0);
        }

        // Offline-RL warm-start priors calibrated on Stage 0 synthetic traces.
        // Action 0 (Skip): preferred under high GPU load & unchanged scenes.
        _weights[0][0] = 0.20;
        _weights[0][5] = 0.55;
        _weights[0][11] = -0.50;
        // Action 1 (Defer10s): preferred when recently captioned.
        _weights[1][0] = 0.15;
        _weights[1][3] = -0.35;
        _weights[1][5] = 0.25;
        // Action 2 (RunFastCaption): preferred on scene change or moderate motion.
        _weights[2][1] = 0.55;
        _weights[2][2] = 0.45;
        _weights[2][3] = 0.35;
        _weights[2][11] = 0.65;
        _weights[2][15] = 0.30;
        // Action 3 (RunRichCaption): preferred on high novelty + occupancy + free GPU.
        _weights[3][1] = 0.45;
        _weights[3][4] = 0.65;
        _weights[3][7] = 0.40;
        _weights[3][11] = 0.70;
        _weights[3][14] = 0.50;
        _weights[3][15] = 0.50;
    }

    public string ModuleId => Id;
    public PolicyMode Mode { get; private set; }
    public CurriculumStage Stage { get; private set; }
    public ushort PolicyEpoch { get; private set; } = 1;
    public double BudgetCapMicroseconds => TotalBudgetCapUs;

    public SpscObservationRing<float[]> ObservationRing => _obsRing;
    public DoubleBufferedActionSlot<RlCaptionAction> ActionSlot => _actionSlot;

    /// <summary>Main-thread bounded dispatch (&lt;= 45 us): packs 16 floats into SPSC ring.</summary>
    public uint DispatchObservation(double nowMs, in RlCaptionObservation obs) =>
        _obsRing.Enqueue(nowMs, PolicyEpoch, obs.ToFeatureVector());

    /// <summary>Worker-side inference step (also callable synchronously in unit tests / Stage 0).</summary>
    public bool ProcessNextWorkerStep()
    {
        if (!_obsRing.TryTakeLatest(out var packet, out _)) return false;
        var action = EvaluateLinUcb(packet.Payload);
        _actionSlot.Publish(packet.FrameSeq, packet.ObsTimeMs, packet.PolicyEpoch, action);
        return true;
    }

    /// <summary>Publishes an action computed by the JS RL Web Worker into the double-buffered slot.</summary>
    public void PublishWorkerAction(uint frameSeq, double obsTimeMs, ushort epoch, RlCaptionAction action) =>
        _actionSlot.Publish(frameSeq, obsTimeMs, epoch, action);

    /// <summary>
    /// Main-thread bounded ingest (&lt;= 30 us): enforces staleness bounds, shadow-mode gating,
    /// and hard [5 s, 30 s] safety rails with deterministic AdaptiveCadence fallback.
    /// </summary>
    public StaleIngestResult<RlCaptionAction> IngestDecision(
        double nowMs,
        in RlCaptionObservation obs,
        int baseCaptionSeconds = 15,
        IFrameBudgetGovernor? governor = null)
    {
        var fallback = DeterministicFallback(obs, baseCaptionSeconds);

        // Hard safety rails: never trigger faster than 5 s; always allow past 30 s when active/changed.
        if (obs.SecondsSinceLastCaption < AdaptiveCadence.ActiveCeilingSeconds)
        {
            return new StaleIngestResult<RlCaptionAction>(
                new RlCaptionAction(RlCaptionActionKind.Skip, 1.0, 0.0, 64),
                1.0,
                0.0,
                false,
                true,
                0);
        }

        if (Mode == PolicyMode.Deterministic)
        {
            return new StaleIngestResult<RlCaptionAction>(fallback, 1.0, 0.0, false, true, 0);
        }

        var ingested = _actionSlot.Ingest(nowMs, PolicyEpoch, fallback);
        if (ingested.UsedFallback)
        {
            governor?.RecordStaleDrop(Id);
            return ingested;
        }

        // In Shadow mode, observe RL action without letting it override deterministic cadence.
        if (Mode == PolicyMode.Shadow)
        {
            return new StaleIngestResult<RlCaptionAction>(fallback, ingested.ConfidenceWeight, ingested.AgeMs, ingested.IsStale, true, ingested.FrameSeq);
        }

        // Safety rail: never starve captions past 30 s on an active/changed scene or 2 min SameSceneEvery.
        var mustCaption = (obs.SceneChanged && obs.SecondsSinceLastCaption >= AdaptiveCadence.IdleFloorSeconds)
            || obs.SecondsSinceLastCaption >= VlmScheduler.SameSceneEvery.TotalSeconds;
        if (mustCaption && ingested.Value.Kind is RlCaptionActionKind.Skip or RlCaptionActionKind.Defer10s)
        {
            return new StaleIngestResult<RlCaptionAction>(
                new RlCaptionAction(RlCaptionActionKind.RunFastCaption, 1.0, ingested.Value.ExpectedNovelty, 64),
                ingested.ConfidenceWeight,
                ingested.AgeMs,
                ingested.IsStale,
                UsedFallback: true,
                ingested.FrameSeq);
        }

        return ingested;
    }

    /// <summary>Online diagonal-LinUCB reward update (novelty - latency penalty - duplicate penalty).</summary>
    public void ObserveReward(RlCaptionActionKind action, float[] features, double semanticNovelty, double latencyMs, bool duplicateCaption)
    {
        if (features.Length != RlCaptionObservation.FeatureCount) return;
        var a = (int)action;
        var latencyPenalty = Math.Clamp(latencyMs / 3000.0, 0.0, 0.6);
        var dupPenalty = duplicateCaption ? 0.5 : 0.0;
        var reward = Math.Clamp(semanticNovelty - latencyPenalty - dupPenalty, -1.0, 1.0);

        const double lr = 0.08;
        var pred = 0.0;
        for (var i = 0; i < features.Length; i++) pred += _weights[a][i] * features[i];
        var err = reward - pred;

        for (var i = 0; i < features.Length; i++)
        {
            var x = features[i];
            _diagPrec[a][i] += x * x;
            _weights[a][i] = Math.Clamp(_weights[a][i] + ((lr * err * x) / _diagPrec[a][i]), -3.0, 3.0);
        }
    }

    public bool TryPromote(double candidateUtility, double baselineUtility, int constraintViolations, int shadowSamples)
    {
        if (constraintViolations > 0 || shadowSamples < MinPromotionShadowSamples || candidateUtility <= baselineUtility)
        {
            return false;
        }

        Stage = CurriculumStage.LongHorizonShadowActive;
        Mode = PolicyMode.Active;
        PolicyEpoch++;
        return true;
    }

    public void AdvanceStage(CurriculumStage nextStage)
    {
        if (nextStage > Stage) Stage = nextStage;
    }

    public void FallbackToDeterministic()
    {
        Mode = PolicyMode.Deterministic;
        PolicyEpoch++;
        _actionSlot.Clear();
    }

    public static RlCaptionAction DeterministicFallback(in RlCaptionObservation obs, int baseCaptionSeconds = 15)
    {
        var score = Math.Clamp(obs.SmoothedMotion / VlmScheduler.BusyMotion, 0.0, 1.0);
        var interval = AdaptiveCadence.ScoreToIntervalSeconds(score, baseCaptionSeconds);
        var due = obs.SecondsSinceLastCaption >= interval
            && (obs.SceneChanged || obs.SecondsSinceLastCaption >= VlmScheduler.SameSceneEvery.TotalSeconds);
        return due
            ? new RlCaptionAction(RlCaptionActionKind.RunFastCaption, 1.0, obs.LastCaptionNovelty, 96)
            : new RlCaptionAction(RlCaptionActionKind.Skip, 1.0, 0.0, 0);
    }

    private RlCaptionAction EvaluateLinUcb(float[] x)
    {
        const double alpha = 0.35;
        var bestAction = 0;
        var bestUcb = double.NegativeInfinity;
        var secondUcb = double.NegativeInfinity;

        for (var a = 0; a < 4; a++)
        {
            double mean = 0, varSum = 0;
            for (var i = 0; i < x.Length; i++)
            {
                mean += _weights[a][i] * x[i];
                varSum += (x[i] * x[i]) / _diagPrec[a][i];
            }

            var ucb = mean + (alpha * Math.Sqrt(varSum));
            if (ucb > bestUcb)
            {
                secondUcb = bestUcb;
                bestUcb = ucb;
                bestAction = a;
            }
            else if (ucb > secondUcb)
            {
                secondUcb = ucb;
            }
        }

        var margin = Math.Clamp(bestUcb - secondUcb, 0.0, 1.0);
        var kind = (RlCaptionActionKind)bestAction;
        var maxTokens = kind == RlCaptionActionKind.RunRichCaption ? 128 : kind == RlCaptionActionKind.RunFastCaption ? 64 : 0;
        return new RlCaptionAction(kind, Math.Round(0.5 + (0.5 * margin), 3), Math.Round(Math.Clamp(bestUcb, 0.0, 1.0), 3), maxTokens);
    }
}
