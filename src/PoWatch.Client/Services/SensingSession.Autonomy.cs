using System.Diagnostics;
using PoWatch.Shared.Autonomy;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>
/// Session-scoped orchestrator for the 20 AI, autonomy, and RL systems under a strict
/// &lt;= 1.0 ms (990 us allocated) per-frame main-thread execution budget.
/// </summary>
public sealed partial class SensingSession
{
    private FrameBudgetGovernor _budget = new();
    private CadenceGpuController _cadenceGpu = new();
    private SensorProtectionFsm _sensorProtection = new();
    private ErgonomicNudgeGatekeeper _ergonomicGate = new();
    private SensingStackArbiter _stackArbiter = new();
    private SubmodularHighlightScorer _submodularHighlights = new(TimeProvider.System);
    private PanelSalienceSelector _panelSalience = new();
    private ObservationHtnPlanner _htnPlanner = new();
    private OutboxFlushPlanner _outboxPlanner = new();
    private KalmanHungarianTracker _kalmanTracker = new();
    private CallTurnViterbiPredictor _callViterbi = new();
    private SpatialFlowField _spatialField = new();
    private MultiPrototypeMemory _prototypeMemory = new();
    private QuantizedCaptionRing _captionRing = new();
    private RlCaptionPolicy _rlCaptionPolicy = new();
    private MicroActivityFusion _microActivity = new();
    private SceneEmbeddingPolicy _sceneEmbedding = new();

    private long _autonomyStartTick = Stopwatch.GetTimestamp();
    private double _lastSoundRms;
    private double _lastVoicedShare;
    private double _lastPixelMotion;
    private double _lastLuminance;
    private double _lastFaceSeenSec = double.NegativeInfinity;
    private double _lastPersonSeenSec = double.NegativeInfinity;
    private double _lastCaptionSec;
    private double _lastCaptionNovelty = 1.0;

    public IFrameBudgetGovernor FrameBudget => _budget;
    public CadenceControlDecision LastCadenceDecision { get; private set; }
    public ErgonomicNudgeSnapshot LastErgonomicSnapshot { get; private set; }
    public CallTurnSnapshot LastCallTurnSnapshot { get; private set; }
    public SpatialFieldSnapshot? LastSpatialField { get; private set; }
    public ObservationPlan? LastObservationPlan { get; private set; }
    public OutboxFlushDecision LastOutboxPlan { get; private set; }
    public MicroActivityOutput? LastMicroActivity { get; private set; }
    public SceneEmbeddingSignal LastSceneEmbedding { get; private set; }
    public IReadOnlyList<SessionTopicCluster> SessionCaptionTopics => _captionRing.Topics();

    private double AutonomySeconds => Stopwatch.GetElapsedTime(_autonomyStartTick).TotalSeconds;
    private double AutonomyMs => AutonomySeconds * 1000.0;

    private void StartAutonomy()
    {
        _budget = new FrameBudgetGovernor();
        _cadenceGpu = new CadenceGpuController();
        _sensorProtection = new SensorProtectionFsm();
        _ergonomicGate = new ErgonomicNudgeGatekeeper(sitBreakThresholdSec: Math.Max(60.0, SitNudgeMinutes * 60.0));
        _stackArbiter = new SensingStackArbiter();
        _submodularHighlights = new SubmodularHighlightScorer(time);
        _panelSalience = new PanelSalienceSelector();
        _htnPlanner = new ObservationHtnPlanner();
        _outboxPlanner = new OutboxFlushPlanner();
        _kalmanTracker = new KalmanHungarianTracker();
        _callViterbi = new CallTurnViterbiPredictor();
        _spatialField = new SpatialFlowField();
        _prototypeMemory = new MultiPrototypeMemory();
        _captionRing = new QuantizedCaptionRing();
        _rlCaptionPolicy = new RlCaptionPolicy(PolicyMode.Shadow, CurriculumStage.CleanSingleSubject);
        _microActivity = new MicroActivityFusion();
        _sceneEmbedding = new SceneEmbeddingPolicy();

        _autonomyStartTick = Stopwatch.GetTimestamp();
        _lastFaceSeenSec = double.NegativeInfinity;
        _lastPersonSeenSec = double.NegativeInfinity;
        _lastCaptionSec = 0;
        _lastCaptionNovelty = 1.0;

        LastObservationPlan = RunBudgeted(ObservationHtnPlanner.ModuleId, critical: true, () =>
            _htnPlanner.Plan(new ObservationWorldState(
                CameraOpen: _scene is null,
                CameraGranted: true,
                MicGranted: Listening,
                DetectorLoaded: false,
                FaceWorkerReady: false,
                BodyWorkerReady: false,
                WantFaces: ReadFaces,
                WantPosture: ReadPosture,
                WantAudio: Listening,
                WantCaptions: Captions,
                SceneStatic: false,
                DetectorFailed: false,
                LowVramMode: false)));
    }

    private void StopAutonomy()
    {
        _ = js.TryInvokeVoidAsync("powatchAutonomy.stop");
    }

    private void StepAutonomyOnPixel(PixelSample sample)
    {
        _budget.BeginFrame();
        var nowSec = AutonomySeconds;
        var lumaDelta = Math.Abs(sample.Luminance - _lastLuminance);
        _lastPixelMotion = sample.Motion;
        _lastLuminance = sample.Luminance;

        LastCadenceDecision = RunBudgeted(CadenceGpuController.ModuleId, critical: true, () =>
            _cadenceGpu.Step(nowSec, sample.Motion, Live.DetectorLatencyMs, gpuQueueWaitMs: 0.0, gpuLosses: 0));

        if (_budget.CanRun(SpatialFlowField.ModuleId))
        {
            LastSpatialField = RunBudgeted(SpatialFlowField.ModuleId, critical: false, () =>
                _spatialField.Update(nowSec, sample.Grid, frame: null));
        }

        if (_budget.CanRun(SceneEmbeddingPolicy.Id))
        {
            var ingested = RunBudgeted(SceneEmbeddingPolicy.Id, critical: false, () =>
                _sceneEmbedding.Ingest(AutonomyMs, sample.Motion, lumaDelta, _budget));
            LastSceneEmbedding = ingested.Value;
        }
    }

    private void StepAutonomyOnDetections(DateTimeOffset atUtc, IReadOnlyList<Detection> detections, TrackerFrame trackerFrame)
    {
        _budget.BeginFrame();
        var nowSec = AutonomySeconds;
        var peopleCount = trackerFrame.Active.Count(t => string.Equals(t.Label, "person", StringComparison.OrdinalIgnoreCase));
        if (peopleCount > 0) _lastPersonSeenSec = nowSec;

        if (_budget.CanRun(KalmanHungarianTracker.ModuleId, critical: true))
        {
            _ = RunBudgeted(KalmanHungarianTracker.ModuleId, critical: true, () =>
                _kalmanTracker.Update(atUtc, detections));
        }

        if (_budget.CanRun(SpatialFlowField.ModuleId))
        {
            LastSpatialField = RunBudgeted(SpatialFlowField.ModuleId, critical: false, () =>
                _spatialField.Update(nowSec, motionGrid144: null, trackerFrame));
        }

        if (_budget.CanRun(SensingStackArbiter.ModuleId))
        {
            _ = RunBudgeted(SensingStackArbiter.ModuleId, critical: false, () =>
                _stackArbiter.Evaluate(
                    new SensingStackContext(
                        nowSec,
                        _lastPixelMotion,
                        peopleCount,
                        double.IsNegativeInfinity(_lastFaceSeenSec) ? 999 : nowSec - _lastFaceSeenSec,
                        double.IsNegativeInfinity(_lastPersonSeenSec) ? 999 : nowSec - _lastPersonSeenSec,
                        _lastSoundRms,
                        Math.Clamp(Live.DetectorLatencyMs / 500.0, 0.0, 1.0),
                        0.0),
                    new SensingUserOverrides(
                        AllowDetector: true,
                        AllowPose: ReadPosture,
                        AllowFaceMesh: ReadFaces,
                        AllowFaceReader: ReadFaces,
                        AllowAudio: Listening,
                        AllowCaptions: Captions)));
        }

        if (_budget.CanRun(RlCaptionPolicy.Id))
        {
            var obs = new RlCaptionObservation(
                _lastPixelMotion,
                trackerFrame.Entered.Count + trackerFrame.Exited.Count > 0 ? 1.0 : 0.0,
                Math.Max(0.0, nowSec - _lastCaptionSec),
                _lastCaptionNovelty,
                Math.Clamp(Live.DetectorLatencyMs / 500.0, 0.0, 1.0),
                0.5,
                Math.Clamp(peopleCount / 3.0, 0.0, 1.0),
                _lastSoundRms,
                0.0,
                1.0,
                trackerFrame.Entered.Count > 0 || trackerFrame.Exited.Count > 0);
            _ = RunBudgeted(RlCaptionPolicy.Id, critical: false, () =>
            {
                _rlCaptionPolicy.DispatchObservation(AutonomyMs, obs);
                return _rlCaptionPolicy.IngestDecision(AutonomyMs, obs, governor: _budget);
            });
        }
    }

    private void StepAutonomyOnDeskFace(FaceFrameMetrics metrics, double mouthVelocity)
    {
        var nowSec = AutonomySeconds;
        _lastFaceSeenSec = nowSec;

        if (_budget.CanRun(FaceQualityGate.ModuleId))
        {
            _ = RunBudgeted(FaceQualityGate.ModuleId, critical: false, () =>
                FaceQualityGate.Evaluate(new FaceQualityInput(
                    YawDeg: metrics.YawDeg,
                    PitchDeg: metrics.PitchDeg,
                    RollDeg: metrics.RollDeg,
                    InterOcularFraction: metrics.Quality * 0.12,
                    RoiMeanLuma: _lastLuminance > 0 ? _lastLuminance : 0.5,
                    ClippedPixelShare: 0.0,
                    BlurProxy: metrics.Quality,
                    ChromSnr: 2.0,
                    PulseSampleRateHz: 15.0,
                    CandidateHeartRateBpm: null)));
        }

        if (_budget.CanRun(CallTurnViterbiPredictor.ModuleId))
        {
            LastCallTurnSnapshot = RunBudgeted(CallTurnViterbiPredictor.ModuleId, critical: false, () =>
                _callViterbi.Step(new CallTurnObservation(
                    nowSec,
                    Listening ? _lastVoicedShare : null,
                    mouthVelocity,
                    Math.Clamp(Math.Abs(metrics.PitchDeg) / 25.0, 0.0, 1.0),
                    metrics.LookingAtScreen)));
        }

        if (_budget.CanRun(ErgonomicNudgeGatekeeper.ModuleId))
        {
            LastErgonomicSnapshot = RunBudgeted(ErgonomicNudgeGatekeeper.ModuleId, critical: false, () =>
                _ergonomicGate.Step(
                    nowSec,
                    facePresent: true,
                    tooClose: metrics.DistanceBand == "Too close",
                    pitchDeg: metrics.PitchDeg,
                    isSitting: Live.SittingFor > TimeSpan.Zero,
                    inCall: Desk.InCall || LastCallTurnSnapshot.InCall));
        }
    }

    private void StepAutonomyOnSound(double rms, double voicedShare)
    {
        _lastSoundRms = rms;
        _lastVoicedShare = voicedShare;

        if (_budget.CanRun(MicroActivityFusion.Id))
        {
            var res = RunBudgeted(MicroActivityFusion.Id, critical: false, () =>
                _microActivity.Ingest(AutonomyMs, rms, voicedShare, _budget));
            LastMicroActivity = res.Value;
        }
    }

    private void StepAutonomyOnCaption(DateTimeOffset atUtc, ParsedCaption caption, float[]? embedding)
    {
        _lastCaptionSec = AutonomySeconds;
        if (embedding is { Length: > 0 } && embedding.Length == _captionRing.Dimensions && _budget.CanRun(QuantizedCaptionRing.ModuleId))
        {
            _lastCaptionNovelty = RunBudgeted(QuantizedCaptionRing.ModuleId, critical: false, () =>
                _captionRing.Add(atUtc.ToUnixTimeMilliseconds(), caption.Text, embedding));
        }

        if (_budget.CanRun(SubmodularHighlightScorer.ModuleId))
        {
            _ = RunBudgeted(SubmodularHighlightScorer.ModuleId, critical: false, () =>
                _submodularHighlights.Evaluate(new HighlightCandidate(
                    caption.Text,
                    caption.Notable ? "notable" : "caption",
                    caption.Notable ? 0.9 : Math.Max(0.4, _lastCaptionNovelty),
                    VisualQuality: 0.8,
                    MultiModalCorroborated: _lastPixelMotion >= 0.05 || _lastSoundRms >= 0.1,
                    Embedding: embedding)));
        }
    }

    private OutboxFlushDecision PlanOutboxFlush(int pendingTicks) =>
        RunBudgeted(OutboxFlushPlanner.ModuleId, critical: true, () =>
            _outboxPlanner.Plan(AutonomySeconds, pendingTicks, pendingBlobs: 0, storageFillRatio: Math.Clamp(pendingTicks / 500.0, 0.0, 1.0)));

    private T RunBudgeted<T>(string moduleId, bool critical, Func<T> action)
    {
        var start = Stopwatch.GetTimestamp();
        var result = action();
        var elapsedUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        _budget.RecordExecution(moduleId, elapsedUs);
        return result;
    }
}
