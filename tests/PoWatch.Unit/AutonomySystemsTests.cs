using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using PoWatch.Domain.Services;
using PoWatch.Shared.Autonomy;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Unit;

/// <summary>
/// Covers all 20 AI, autonomy, and RL systems plus the &lt;= 1.0 ms (990 us) frame budget governor,
/// bounded ring/double-buffer queues, stale-state deterministic fallbacks, curriculum promotion,
/// and ADR 0004 never-inferred guardrails.
/// </summary>
public sealed class AutonomySystemsTests
{
    [Fact]
    public void Frame_budget_governor_enforces_1ms_ledger_and_adr0004_blocklist()
    {
        var sum = FrameBudgetGovernor.DefaultModuleCapsUs.Values.Sum();
        Assert.Equal(20, FrameBudgetGovernor.DefaultModuleCapsUs.Count);
        Assert.Equal(990.0, sum);
        Assert.True(sum <= FrameBudgetGovernor.DefaultHardCapUs);

        var gov = new FrameBudgetGovernor();
        gov.BeginFrame();
        gov.RecordExecution(CadenceGpuController.ModuleId, 30.0);
        gov.RecordExecution(KalmanHungarianTracker.ModuleId, 830.0);
        Assert.True(gov.ShouldDegrade);
        Assert.False(gov.CanRun(SpatialFlowField.ModuleId, critical: false));
        Assert.True(gov.CanRun(SensorProtectionFsm.ModuleId, critical: true));

        gov.RecordStaleDrop(RlCaptionPolicy.Id);
        var stats = gov.Snapshot();
        Assert.Contains(stats, s => s.ModuleId == RlCaptionPolicy.Id && s.StaleDrops == 1);

        Assert.True(NeverInferredGuard.IsAllowedLabel("typing"));
        Assert.True(NeverInferredGuard.IsAllowedLabel("door_open"));
        Assert.False(NeverInferredGuard.IsAllowedLabel("cough"));
        Assert.False(NeverInferredGuard.IsAllowedLabel("ethnicity"));
        Assert.False(NeverInferredGuard.IsAllowedLabel("trustworthiness"));
        Assert.False(NeverInferredGuard.IsAllowedLabel("pregnancy"));
    }

    [Fact]
    public void Items_1_to_3_deterministic_control_fsms_enforce_hysteresis_and_physical_bounds()
    {
        // Item 1: Cadence & GPU-turn hysteresis + WASM fallback after 2 GPU losses.
        var cadence = new CadenceGpuController();
        var calm = cadence.Step(0, 0.02, 40, 10, gpuLosses: 0);
        var upshiftBlocked = cadence.Step(0.2, 0.12, 40, 10, gpuLosses: 0);
        var upshiftAllowed = cadence.Step(2.0, 0.25, 40, 10, gpuLosses: 0);
        var wasmFallback = cadence.Step(3.0, 0.12, 40, 10, gpuLosses: 2);
        Assert.Equal(CadenceRegime.Calm, calm.Regime);
        Assert.Equal(CadenceRegime.Calm, upshiftBlocked.Regime);
        Assert.True(upshiftAllowed.DetectorHz > calm.DetectorHz);
        Assert.True(wasmFallback.ForceWasm);
        Assert.InRange(wasmFallback.CaptionIntervalSeconds, AdaptiveCadence.ActiveCeilingSeconds, AdaptiveCadence.IdleFloorSeconds);

        // Item 2: Thermal, battery, dark sleep, barometer swing, and 2.5 s bump suppression.
        var fsm = new SensorProtectionFsm();
        var bumped = fsm.Evaluate(new SensorHardwareTelemetry(10, 0, false, 1.0, 100, 1012, DeviceBumped: true));
        Assert.Equal(SensorProtectionState.BumpStabilize, bumped.State);
        Assert.True(bumped.SuppressMotionAlarms);
        Assert.True(bumped.ResetPixelBaseline);

        var hot = fsm.Evaluate(new SensorHardwareTelemetry(15, 4, false, 1.0, 100, 1015, DeviceBumped: false));
        Assert.Equal(SensorProtectionState.ThermalPause, hot.State);
        Assert.Equal(TimeSpan.MaxValue, hot.DetectorInterval);
        Assert.True(hot.PressureSwingDetected);

        var dark = fsm.Evaluate(new SensorHardwareTelemetry(20, 0, false, 1.0, 0.4, 1015, DeviceBumped: false));
        Assert.Equal(SensorProtectionState.DarkSleep, dark.State);

        // Item 3: Leaky-bucket ergonomic nudge gatekeeper with jitter rejection and call deferral.
        var gate = new ErgonomicNudgeGatekeeper(tooCloseThresholdSec: 5.0, headDownThresholdSec: 10.0, sitBreakThresholdSec: 60.0);
        ErgonomicNudgeSnapshot snap = default;
        for (var t = 0.0; t <= 6.0; t += 1.0)
        {
            snap = gate.Step(t, facePresent: true, tooClose: true, pitchDeg: t == 2.0 ? 80.0 : 5.0, isSitting: false, inCall: true);
        }

        Assert.Equal(1, snap.RejectedJitterFrames);
        Assert.True(snap.DeferredByCall);
        Assert.False(snap.ShouldNudgeTooClose);

        var afterCall = gate.Step(7.0, facePresent: true, tooClose: true, pitchDeg: 5.0, isSitting: false, inCall: false);
        Assert.True(afterCall.ShouldNudgeTooClose);
    }

    [Fact]
    public void Items_4_to_6_utility_selection_arbitrates_stack_highlights_and_panel_salience()
    {
        // Item 4: Sensing stack arbiter respects hard overrides and parks idle face reader.
        var arbiter = new SensingStackArbiter();
        var decisions = arbiter.Evaluate(
            new SensingStackContext(30, PixelMotion: 0.01, PeopleInFrame: 0, SecondsSinceLastFace: 120, SecondsSinceLastPerson: 120, AudioRms: 0.01, GpuPressure: 0.7, ThermalPressure: 0.6),
            new SensingUserOverrides(AllowCaptions: false));
        var captions = decisions.Single(d => d.Pipeline == SensingPipeline.Captions);
        var faceReader = decisions.Single(d => d.Pipeline == SensingPipeline.FaceReader);
        Assert.True(captions.LockedByOverride);
        Assert.False(captions.Active);
        Assert.False(faceReader.Active);

        // Item 5: Submodular highlight scorer reserves 25% of hourly quota for high-score anomalies.
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture));
        var scorer = new SubmodularHighlightScorer(clock, maxPerHour: 4);
        for (var i = 0; i < 3; i++)
        {
            var r = scorer.Evaluate(new HighlightCandidate($"Event {i}", $"cat{i}", 0.65, 0.9, true));
            Assert.NotNull(r.Accepted);
        }

        var ordinaryInReserve = scorer.Evaluate(new HighlightCandidate("Ordinary", "cat9", 0.55, 0.8, false));
        Assert.Null(ordinaryInReserve.Accepted);
        Assert.True(ordinaryInReserve.UsedAnomalyReserve);

        var majorInReserve = scorer.Evaluate(new HighlightCandidate("Major anomaly", "anomaly", 0.95, 0.9, true));
        Assert.NotNull(majorInReserve.Accepted);
        Assert.True(majorInReserve.UsedAnomalyReserve);

        // Item 6: Panel salience selector promotes active alert widgets and locks order for 5 s.
        var salience = new PanelSalienceSelector();
        var widgets = new[]
        {
            new PanelWidgetSalience(".a", BasePriority: 0.9, LiveDelta: 0.1, ActiveAlert: false),
            new PanelWidgetSalience(".b", BasePriority: 0.2, LiveDelta: 0.1, ActiveAlert: false),
        };
        var first = salience.ComputeDropOrder("metrics", 1.0, widgets);
        Assert.Equal(".b", first[0]); // hide .b first

        var urgentWidgets = new[]
        {
            new PanelWidgetSalience(".a", BasePriority: 0.9, LiveDelta: 0.1, ActiveAlert: false),
            new PanelWidgetSalience(".b", BasePriority: 0.2, LiveDelta: 0.9, ActiveAlert: true),
        };
        var promoted = salience.ComputeDropOrder("metrics", 2.0, urgentWidgets);
        Assert.Equal(".a", promoted[0]); // active alert keeps .b visible longest
    }

    [Fact]
    public void Items_7_to_9_goal_planners_stage_startup_reels_and_outbox_drain()
    {
        // Item 7: HTN planner staggers secondary workers after detector and repairs denied mic.
        var htn = new ObservationHtnPlanner();
        var cold = htn.Plan(new ObservationWorldState(
            CameraOpen: false, CameraGranted: true, MicGranted: false, DetectorLoaded: false,
            FaceWorkerReady: false, BodyWorkerReady: false, WantFaces: true, WantPosture: true,
            WantAudio: true, WantCaptions: true, SceneStatic: false, DetectorFailed: false, LowVramMode: true));
        Assert.Equal("EstablishRoomBaseline", cold.RootGoal);
        Assert.True(cold.VisualOnlyAudioFallback);
        Assert.DoesNotContain(ObservationTaskStep.StartFaceWorker, cold.Steps);
        Assert.Equal(1200, cold.StaggerDelayMs);

        var warm = htn.Plan(new ObservationWorldState(
            CameraOpen: true, CameraGranted: true, MicGranted: true, DetectorLoaded: true,
            FaceWorkerReady: false, BodyWorkerReady: false, WantFaces: true, WantPosture: true,
            WantAudio: true, WantCaptions: true, SceneStatic: false, DetectorFailed: false, LowVramMode: false));
        Assert.Contains(ObservationTaskStep.StartFaceWorker, warm.Steps);
        Assert.Contains(ObservationTaskStep.ArmVlmCaptions, warm.Steps);

        // Item 8: Dynamic knapsack reel planner respects 300-frame budget and penalizes duplicates.
        var t0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
        var minutes = Enumerable.Range(0, 20).Select(i => new ReplayMinuteDto { AtUtc = t0.AddMinutes(i), Motion = (i % 5) * 0.2, Occupancy = 0.5, Peak = 1 }).ToList();
        var replay = new ReplayDayDto
        {
            Minutes = minutes,
            Events = [new ReplayEventDto { AtUtc = t0.AddMinutes(5), Kind = "moment", Text = "Cat jumped" }],
        };
        var sameVec = new float[] { 1f, 0f, 0f, 0f };
        var diffVec = new float[] { 0f, 1f, 0f, 0f };
        var feats = Enumerable.Range(0, 20).Select(i => new FrameFeature(t0.AddMinutes(i).ToUnixTimeMilliseconds(), i % 2 == 0 ? sameVec : diffVec)).ToList();
        var reel = DynamicReelPlanner.Plan(feats, replay, "Test Day", TimeZoneInfo.Utc);
        Assert.True(reel.Shots.Sum(s => s.Hold) <= ReelPlanner.Budget);
        Assert.Contains(reel.Shots, s => s.Star && s.Text == "Cat jumped");

        // Item 9: Outbox planner prioritizes ticks over blobs during drain recovery and offline backoff.
        var outbox = new OutboxFlushPlanner();
        var drain = outbox.Plan(nowSeconds: 10, pendingTicks: 25, pendingBlobs: 5, storageFillRatio: 0.95);
        Assert.Equal(OutboxSyncMode.DrainRecovery, drain.Mode);
        Assert.False(drain.AllowSnapshotBlobUpload);
        Assert.True(drain.PruneLowestUtilityBlobs);

        outbox.RecordTransportFailure();
        outbox.RecordTransportFailure();
        var offline = outbox.Plan(nowSeconds: 15, pendingTicks: 25, pendingBlobs: 5, storageFillRatio: 0.50);
        Assert.Equal(OutboxSyncMode.OfflineBuffer, offline.Mode);
        Assert.True(offline.NextFlushDelaySeconds >= 4.0);
    }

    [Fact]
    public void Items_10_to_12_search_and_prediction_prevent_swaps_forecast_rhythm_and_decode_calls()
    {
        // Item 10: Kalman + Hungarian tracker preserves distinct IDs as two people cross paths.
        var tracker = new KalmanHungarianTracker(gap: TimeSpan.FromSeconds(5), confirmAfter: TimeSpan.Zero);
        var t0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
        var sigA = new float[] { 1f, 0f, 0f, 0f };
        var sigB = new float[] { 0f, 1f, 0f, 0f };

        var f1 = tracker.Update(t0, [
            new Detection("person", 0.9, 0.10, 0.3, 0.25, 0.8, sigA),
            new Detection("person", 0.9, 0.70, 0.3, 0.85, 0.8, sigB),
        ]);
        var idA = f1.Active.Single(t => t.Box.CentreX < 0.5).TrackId;
        var idB = f1.Active.Single(t => t.Box.CentreX > 0.5).TrackId;

        tracker.Update(t0.AddSeconds(1), [
            new Detection("person", 0.9, 0.25, 0.3, 0.40, 0.8, sigA),
            new Detection("person", 0.9, 0.55, 0.3, 0.70, 0.8, sigB),
        ]);
        var f3 = tracker.Update(t0.AddSeconds(2), [
            new Detection("person", 0.9, 0.42, 0.3, 0.57, 0.8, sigA),
            new Detection("person", 0.9, 0.38, 0.3, 0.53, 0.8, sigB),
        ]);
        Assert.Equal(idA, f3.Active.Single(t => t.Box.Signature![0] > 0.5f).TrackId);
        Assert.Equal(idB, f3.Active.Single(t => t.Box.Signature![1] > 0.5f).TrackId);

        // Item 11: Seasonal Holt-Winters + Markov occupancy forecaster.
        var day = Enumerable.Range(0, 24).Select(h => h is >= 9 and <= 17 ? 0.85 : 0.05).ToList();
        Assert.Null(OccupancyRhythmForecaster.Forecast([day, day], day, 8, currentlyOccupied: false));
        var forecast = OccupancyRhythmForecaster.Forecast([day, day, day, day], day, 8, currentlyOccupied: false);
        Assert.NotNull(forecast);
        Assert.True(forecast!.Next30MinArrivalProbability >= 0.65);
        Assert.True(forecast.RecommendPreWarmWorkers);

        // Item 12: 4-state Viterbi beam decoder tracks self/remote speaker turns and visual-only fallback.
        var viterbi = new CallTurnViterbiPredictor();
        CallTurnSnapshot last = default;
        for (var i = 0; i < 8; i++)
        {
            last = viterbi.Step(new CallTurnObservation(i, MicVoicedShare: 0.85, MouthVelocity: 0.8, HeadNodEnergy: 0.1, LookingAtScreen: true));
        }

        Assert.Equal(CallTurnState.SelfSpeaking, last.State);
        for (var i = 8; i < 16; i++)
        {
            last = viterbi.Step(new CallTurnObservation(i, MicVoicedShare: 0.85, MouthVelocity: 0.02, HeadNodEnergy: 0.5, LookingAtScreen: true));
        }

        Assert.Equal(CallTurnState.RemoteSpeaking, last.State);
        Assert.True(last.InCall);
        Assert.True(last.SpeakerTurns >= 1);

        var visualFallback = viterbi.Step(new CallTurnObservation(17, MicVoicedShare: null, MouthVelocity: 0.9, HeadNodEnergy: 0.0, LookingAtScreen: true));
        Assert.True(visualFallback.VisualOnlyFallback);
    }

    [Fact]
    public void Items_13_to_17_spatial_quality_multivariate_anomaly_and_memory_structures_work()
    {
        // Item 13: 16x9 spatial flow field discovers desk zone and static false-positive mask.
        var field = new SpatialFlowField();
        var t0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
        var personTrack = new TrackState("T1", "person", new Detection("person", 0.9, 0.45, 0.45, 0.55, 0.65), t0, t0);
        var chairTrack = new TrackState("T2", "chair", new Detection("chair", 0.9, 0.10, 0.10, 0.20, 0.20), t0, t0);
        var frame = new TrackerFrame([personTrack, chairTrack], [], [], [72], new Dictionary<string, int> { ["person"] = 1, ["chair"] = 1 });
        SpatialFieldSnapshot? snap = null;
        for (var s = 1; s <= 12; s++) snap = field.Update(s, new float[144], frame);
        Assert.NotNull(snap);
        Assert.True(snap!.DeskCells >= 1);
        Assert.True(snap.StaticMaskedCells >= 1);
        Assert.True(field.IsStaticFalsePositiveCell(0.15, 0.15));

        // Item 14: Pose/lighting face quality gate enforces physiological BPM and optical thresholds.
        var clear = FaceQualityGate.Evaluate(new FaceQualityInput(3, 2, 1, 0.12, 0.5, 0.0, 0.9, 3.0, 15.0, 72.0));
        var bad = FaceQualityGate.Evaluate(new FaceQualityInput(40, 28, 20, 0.02, 0.05, 0.5, 0.2, 0.5, 8.0, 240.0));
        Assert.True(clear.AllowPrototypeLearn && clear.AllowPulseReading);
        Assert.False(bad.AllowPrototypeLearn);
        Assert.False(bad.AllowPulseReading);

        // Item 15: Regularized multivariate Mahalanobis + CUSUM detects compound anomalies & falls back when N < 5.
        var eval = new MultivariateAnomalyEvaluator();
        var baseline = new List<SceneFeatureVector>
        {
            new(0.5, 0.10, 0.10, 0.6, 0.1, 0.2),
            new(0.55, 0.12, 0.11, 0.58, 0.12, 0.22),
            new(0.48, 0.09, 0.09, 0.62, 0.11, 0.18),
            new(0.52, 0.11, 0.10, 0.60, 0.09, 0.21),
            new(0.50, 0.10, 0.12, 0.59, 0.10, 0.19),
            new(0.51, 0.11, 0.10, 0.61, 0.11, 0.20),
        };
        var small = eval.Evaluate(new SceneFeatureVector(0.5, 0.1, 0.1, 0.6, 0.1, 0.2), baseline.Take(3).ToList());
        Assert.True(small.UsedUnivariateFallback);

        var compound = eval.Evaluate(new SceneFeatureVector(0.0, 0.02, 0.95, 0.05, 0.0, 0.95), baseline);
        Assert.False(compound.UsedUnivariateFallback);
        Assert.True(compound.CompoundAnomalyFlagged);

        // Item 16: Dual-tier multi-prototype memory retains identity across angle/light and episodic re-entry.
        var mem = new MultiPrototypeMemory(threshold: 0.35);
        var p1 = mem.Observe([1f, 0f, 0f, 0f], nowSeconds: 1, quality: 0.9, AppearanceCluster.FrontalBright);
        Assert.NotNull(p1);
        mem.RecordExit(p1!.Value.Label, [0.98f, 0.15f, 0f, 0f], nowSeconds: 20);
        var returned = mem.Observe([0.97f, 0.18f, 0f, 0f], nowSeconds: 60, quality: 0.9, AppearanceCluster.FrontalDim);
        Assert.Equal(p1.Value.Label, returned!.Value.Label);
        Assert.True(returned.Value.FromEpisodicCache);

        // Item 17: Quantized int8 caption ring stays <= 32 KB and detects duplicate vs novel semantics.
        var ring = new QuantizedCaptionRing(capacity: 64, dimensions: 16, maxTopics: 8);
        Assert.True(ring.VectorMemoryBytes <= QuantizedCaptionRing.MaxMemoryBytes);
        var v1 = new float[16]; v1[0] = 1f;
        var v2 = new float[16]; v2[1] = 1f;
        var nov1 = ring.Add(1000, "Person working at laptop", v1);
        var novDup = ring.Add(2000, "Person typing at laptop", v1);
        var novNew = ring.Add(3000, "Cat sleeping on couch", v2);
        Assert.True(nov1 > 0.9);
        Assert.True(novDup < 0.05);
        Assert.True(novNew > 0.9);
        Assert.Equal(2, ring.Topics().Count);
    }

    [Fact]
    public void Items_18_to_20_async_ml_rl_queues_enforce_stale_fallbacks_curriculum_and_safety_rails()
    {
        var gov = new FrameBudgetGovernor();

        // Item 18: RL Caption Policy (4-slot SPSC ring, double-buffered action, stale fallback, shadow->active promotion).
        var rl = new RlCaptionPolicy(PolicyMode.Shadow, CurriculumStage.SyntheticSandbox);
        var obs = new RlCaptionObservation(0.18, 1.0, SecondsSinceLastCaption: 18, LastCaptionNovelty: 0.8, GpuLoad: 0.2, 0.5, 0.6, 0.2, 0.1, 1.0, SceneChanged: true);
        rl.DispatchObservation(1000.0, obs);
        Assert.True(rl.ProcessNextWorkerStep());

        // Shadow mode never overrides deterministic fallback before promotion.
        var shadowRes = rl.IngestDecision(1050.0, obs, governor: gov);
        Assert.True(shadowRes.UsedFallback);

        Assert.False(rl.TryPromote(candidateUtility: 0.9, baselineUtility: 0.5, constraintViolations: 1, shadowSamples: 50));
        Assert.True(rl.TryPromote(candidateUtility: 0.9, baselineUtility: 0.5, constraintViolations: 0, shadowSamples: 40));
        Assert.Equal(PolicyMode.Active, rl.Mode);
        Assert.Equal(CurriculumStage.LongHorizonShadowActive, rl.Stage);

        rl.DispatchObservation(2000.0, obs);
        rl.ProcessNextWorkerStep();
        var fresh = rl.IngestDecision(2100.0, obs, governor: gov);
        Assert.False(fresh.IsStale);

        // Stale > 1000 ms triggers deterministic fallback and increments stale drop telemetry.
        var stale = rl.IngestDecision(3500.0, obs, governor: gov);
        Assert.True(stale.IsStale);
        Assert.True(stale.UsedFallback);

        // Safety rail: never triggers faster than 5 s.
        var tooSoon = rl.IngestDecision(2100.0, obs with { SecondsSinceLastCaption = 2.0 }, governor: gov);
        Assert.Equal(RlCaptionActionKind.Skip, tooSoon.Value.Kind);

        // Item 19: Async Micro-Activity & Acoustic-Event Fusion strips ADR 0004 labels and decays stale packets.
        var activity = new MicroActivityFusion();
        var ctx = new MicroActivityInput(AudioRms: 0.3, VoicedShare: 0.1, MotionMean: 0.03, PersonSpeed: 0.0, Seated: true, PetInFrame: false);
        var seq = activity.Dispatch(1000.0, ctx);
        activity.PublishWorkerClassification(seq, 1000.0, activity.PolicyEpoch, [("cough", 0.99), ("keyboard typing", 0.70)], ctx);
        var actFresh = activity.Ingest(1200.0, 0.3, 0.1, gov);
        Assert.DoesNotContain(actFresh.Value.TopEvents, e => e.Label.Contains("cough", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(actFresh.Value.TopEvents, e => e.Label == "typing");

        var actDecayed = activity.Ingest(2250.0, 0.3, 0.1, gov);
        Assert.True(actDecayed.IsStale);
        Assert.InRange(actDecayed.ConfidenceWeight, 0.1, 0.9);

        var actExpired = activity.Ingest(4000.0, 0.3, 0.5, gov);
        Assert.True(actExpired.UsedFallback);
        Assert.True(actExpired.Value.VoicedFallback);

        // Item 20: Async Visual Scene Embedding policy detects sustained drift and falls back on GPU loss / staleness.
        var scene = new SceneEmbeddingPolicy();
        Assert.False(scene.CanDispatchVisualFrame(gpuLosses: 2, SensorProtectionState.Nominal, allowLowPriorityGpu: true));
        Assert.True(scene.CanDispatchVisualFrame(gpuLosses: 0, SensorProtectionState.Nominal, allowLowPriorityGpu: true));

        scene.PublishWorkerSignal(1, 1000.0, scene.PolicyEpoch, noveltyScore: 0.65, driftScore: 0.45, clusterId: 2);
        scene.PublishWorkerSignal(2, 32000.0, scene.PolicyEpoch, noveltyScore: 0.65, driftScore: 0.45, clusterId: 2);
        var sceneFresh = scene.Ingest(32200.0, pixelDiffScore: 0.02, lumaDelta: 0.01, gov);
        Assert.True(sceneFresh.Value.CameraDriftSustained);

        var sceneStale = scene.Ingest(37000.0, pixelDiffScore: 0.30, lumaDelta: 0.05, gov);
        Assert.True(sceneStale.UsedFallback);
        Assert.True(sceneStale.Value.CaptionFreeHighlightRecommended);
    }
}
