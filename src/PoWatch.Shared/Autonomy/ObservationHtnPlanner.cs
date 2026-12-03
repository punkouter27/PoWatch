namespace PoWatch.Shared.Autonomy;

/// <summary>Ordered primitive steps emitted by the HTN observation-mode planner (Item 7).</summary>
public enum ObservationTaskStep
{
    OpenCameraAndPixelBaseline = 0,
    LoadDetectorWorker = 1,
    StartAudioLayer = 2,
    StartFaceWorker = 3,
    StartBodyPoseWorker = 4,
    ArmVlmCaptions = 5,
    TrackActiveOccupants = 6,
    ConsolidateQuietWindow = 7,
}

/// <summary>World state observed by the HTN planner for cold-start staging and fault repair.</summary>
public readonly record struct ObservationWorldState(
    bool CameraOpen,
    bool CameraGranted,
    bool MicGranted,
    bool DetectorLoaded,
    bool FaceWorkerReady,
    bool BodyWorkerReady,
    bool WantFaces,
    bool WantPosture,
    bool WantAudio,
    bool WantCaptions,
    bool SceneStatic,
    bool DetectorFailed,
    bool LowVramMode);

/// <summary>Compiled shallow HTN plan with explicit repair status.</summary>
public sealed record ObservationPlan(
    string RootGoal,
    IReadOnlyList<ObservationTaskStep> Steps,
    bool VisualOnlyAudioFallback,
    int StaggerDelayMs);

/// <summary>
/// Item 7: Hierarchical Task Network (HTN) Observation-Mode Planner (45 us cap).
/// Sequences cold-start worker warm-up to avoid peak VRAM/RAM spikes and deterministically repairs
/// plans when microphone/camera permissions are denied or a worker crashes.
/// </summary>
public sealed class ObservationHtnPlanner
{
    public const string ModuleId = "07.ObservationHtnPlanner";
    public const double BudgetCapUs = 45.0;

    public string LastGoal { get; private set; } = string.Empty;
    public int PlanRevisions { get; private set; }

    public ObservationPlan Plan(in ObservationWorldState world)
    {
        var steps = new List<ObservationTaskStep>(8);
        var visualOnlyAudioFallback = world.WantAudio && !world.MicGranted;

        if (!world.CameraGranted)
        {
            return Commit(new ObservationPlan("AwaitCameraPermission", steps, visualOnlyAudioFallback, 0));
        }

        var goal = !world.CameraOpen || (!world.DetectorLoaded && !world.DetectorFailed)
            ? "EstablishRoomBaseline"
            : world.SceneStatic
                ? "ConsolidateQuietWindow"
                : "TrackActiveOccupants";

        if (!world.CameraOpen)
        {
            steps.Add(ObservationTaskStep.OpenCameraAndPixelBaseline);
        }

        if (!world.DetectorLoaded && !world.DetectorFailed)
        {
            steps.Add(ObservationTaskStep.LoadDetectorWorker);
        }

        if (world.WantAudio && world.MicGranted)
        {
            steps.Add(ObservationTaskStep.StartAudioLayer);
        }

        // Stagger face and body workers after detector load (or immediately if detector failed) to cap peak VRAM.
        var canLoadSecondary = world.DetectorLoaded || world.DetectorFailed;
        if (canLoadSecondary)
        {
            if (world.WantFaces && !world.FaceWorkerReady)
            {
                steps.Add(ObservationTaskStep.StartFaceWorker);
            }

            if (world.WantPosture && !world.BodyWorkerReady)
            {
                steps.Add(ObservationTaskStep.StartBodyPoseWorker);
            }

            // Arm expensive VLM captions only once the scene is non-static and detector/secondary stage settled.
            if (world.WantCaptions && !world.SceneStatic)
            {
                steps.Add(ObservationTaskStep.ArmVlmCaptions);
            }
        }

        steps.Add(world.SceneStatic ? ObservationTaskStep.ConsolidateQuietWindow : ObservationTaskStep.TrackActiveOccupants);

        var staggerMs = world.LowVramMode ? 1200 : 400;
        return Commit(new ObservationPlan(goal, steps, visualOnlyAudioFallback, staggerMs));
    }

    private ObservationPlan Commit(ObservationPlan plan)
    {
        if (!string.Equals(LastGoal, plan.RootGoal, StringComparison.Ordinal))
        {
            LastGoal = plan.RootGoal;
            PlanRevisions++;
        }

        return plan;
    }
}
