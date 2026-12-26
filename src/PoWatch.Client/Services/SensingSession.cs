using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>
/// Runs one observation session in the browser: the pixel layer, the detector and the vision model
/// (or, in demo mode, a scripted <see cref="SyntheticScene"/>) feed the tracker and the tick batcher;
/// every closed batch goes into the durable outbox (outbox.js) and is posted from there, oldest first.
/// The Live page renders <see cref="Live"/> and listens to <see cref="Changed"/>.
/// </summary>
public sealed partial class SensingSession(PoWatchApiClient api, IJSRuntime js, TimeProvider time) : IAsyncDisposable
{
    private static readonly PoWatchJsonContext Json = PoWatchJsonContext.Default;
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DemoStep = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How often the server is asked to write the session's next story chapter (StoryService), offset
    /// by <see cref="ChapterSettle"/> so each ten minutes has closed and its last batches have landed.
    /// </summary>
    private static readonly TimeSpan ChapterEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ChapterSettle = TimeSpan.FromSeconds(30);

    private readonly CentroidTracker _tracker = CentroidTracker.ForLive();
    private TickBatcher _batcher = new(time);
    private VlmScheduler _vlm = new(time);
    private HighlightRules _highlights = new(time);
    private bool _capturing;
    private readonly HashSet<string> _observing = new(StringComparer.Ordinal);

    /// <summary>A track must be this old before we ask who it is, so the look has settled.</summary>
    private static readonly TimeSpan RecogniseAfter = TimeSpan.FromSeconds(3);

    private SyntheticScene? _scene;
    private DotNetObjectReference<SensingSession>? _self;

    /// <summary>The session the detector's boxes go to (<see cref="OnDetectorBoxes"/> is static, as [JSExport] needs).</summary>
    private static SensingSession? s_detecting;
    private ElementReference? _video;
    private CancellationTokenSource? _cts;
    private bool _vlmBusy;

    /// <summary>Labels the detector tracks right now; null until it reports, so captions then go ungrounded.</summary>
    private List<string>? _inFrame;
    private Task _sending = Task.CompletedTask;
    private int _demoStep;

    public LiveSensingState Live { get; private set; } = new();

    /// <summary>Active speaker attribution and conversation turn-taking tracker (session-only).</summary>
    public ConversationTracker Conversation { get; private set; } = new();

    /// <summary>Person–object interactions and temporal activity tracker (session-only).</summary>
    public SceneInteractions Interactions { get; private set; } = new();

    /// <summary>Live depth-aware 3D scene graph builder (session-only).</summary>
    public SceneGraph Graph { get; private set; } = new();

    /// <summary>The layout's always-mounted camera element (see MainLayout and feed-dock.js).</summary>
    public ElementReference? Feed { get; set; }

    public bool IsRunning => _cts is not null;

    /// <summary>Privacy shutter: pauses sensing inputs without stopping the session.</summary>
    public bool Paused { get; private set; }

    public void SetPaused(bool paused)
    {
        if (Paused == paused) return;
        Paused = paused;
        Notify();
    }

    /// <summary>Whether a camera session also runs the vision model for captions.</summary>
    public bool Captions
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _vlm = new(time);
            Notify();
        }
    } = true;

    /// <summary>Whether a camera session also listens: loudness, words (Whisper) and sounds, all heard on this machine.</summary>
    public bool Listening
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Notify();
        }
    } = true;

    /// <summary>
    /// Whether a camera session also reads people's posture (sitting, standing, lying) from body
    /// keypoints, on this machine, and nudges after <see cref="SitNudgeMinutes"/> of sitting. Applies at once.
    /// </summary>
    public bool ReadPosture
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (IsRunning && _scene is null)
            {
                _ = js.TryInvokeVoidAsync("powatchDetector.setPose", value);
                if (value && _video is { } v)
                {
                    StartBodies();
                    _ = StartBodiesAsync(v);
                }
                else if (!value)
                {
                    _ = js.TryInvokeVoidAsync("powatchBodies.stop");
                    StopBodies();
                }
            }
            Notify();
        }
    } = true;

    /// <summary>
    /// Whether a camera session also runs on-device face landmarks and face readings (and DeskHabits).
    /// Turning this off in Pet or Window presets skips the face worker to save CPU/GPU.
    /// </summary>
    public bool ReadFaces
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (IsRunning && _scene is null)
            {
                if (value && _video is { } v)
                {
                    StartFaces();
                    StartDesk();
                    _ = js.TryInvokeVoidAsync("powatchFaces.start", v);
                }
                else if (!value)
                {
                    _ = js.TryInvokeVoidAsync("powatchFaces.stop");
                    StopFaces();
                    StopDesk();
                }
            }
            Notify();
        }
    } = true;

    /// <summary>
    /// Full-body capture: while posture reading runs, the larger pose model follows one person as often
    /// as it keeps up with, and every frame showing them shoulders to feet is kept in this browser only
    /// (IndexedDB, seven days) for the Journal to export as BVH or GLB. Off by default. Applies at once.
    /// </summary>
    public bool FullBodyCapture
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (IsRunning && _scene is null) _ = js.TryInvokeVoidAsync("powatchBodies.setCapture", value);
            Notify();
        }
    }

    /// <summary>The nudge times offered in Settings, in minutes; 0 is never.</summary>
    public static readonly int[] SitNudgeChoices = [0, 30, 45, 60, 90];
    public const int DefaultSitNudgeMinutes = 45;

    /// <summary>
    /// How many minutes someone sits without a break before the "time to stand up" nudge, and between
    /// nudges after that (one of <see cref="SitNudgeChoices"/>; 0 never nudges). Applies at once, mid-sit too.
    /// </summary>
    public int SitNudgeMinutes
    {
        get;
        set
        {
            var minutes = SitNudgeChoices.Contains(value) ? value : DefaultSitNudgeMinutes;
            if (field == minutes) return;
            field = minutes;
            _sitting.NudgeAfter = TimeSpan.FromMinutes(minutes);
            Notify();
        }
    } = DefaultSitNudgeMinutes;

    private SittingStreak _sitting = new(TimeSpan.FromMinutes(DefaultSitNudgeMinutes));

    /// <summary>Which caption model runs (a <see cref="CaptionModels"/> key); read on every caption, so a change applies at once.</summary>
    public string CaptionModel
    {
        get;
        set
        {
            var model = CaptionModels.Normalize(value);
            if (field == model) return;
            field = model;
            _vlm = new(time);
            Notify();
        }
    } = CaptionModels.Default;

    /// <summary>Watch rules checked against everything that enters the frame (see <see cref="WatchRules"/>).</summary>
    public List<WatchRule> Rules { get; set; } = [];

    /// <summary>A rule may fire again only after this long, so someone pacing in and out is one alert.</summary>
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(1);
    private readonly Dictionary<WatchRule, DateTimeOffset> _lastAlert = [];

    /// <summary>The recap card to show (AwayCard): set when a session stops or the tab comes back; null once dismissed.</summary>
    public SessionRecap? Recap
    {
        get;
        set { field = value; Notify(); }
    }

    /// <summary>Raised whenever <see cref="Live"/> changes; handlers should marshal to the renderer.</summary>
    public event Action? Changed;

    /// <summary>Starts a server session and the sensing loops. Returns an error message, or null on success.</summary>
    public async Task<string?> StartAsync(ElementReference? video, bool demo, bool enableVlm, string timeZoneId)
    {
        if (IsRunning) return null;
        await SendOutboxAsync();

        if (!demo)
        {
            if (video is null) return "No video element to watch.";
            var preview = await js.TryInvokeAsync<string>("powatchInference.startPreview", video);
            if (preview != "OK") return preview ?? "The camera could not be started.";
        }

        SessionDto? session = null;
        try
        {
            session = await api.StartSessionAsync(new StartSessionRequestDto { SessionId = Guid.NewGuid(), TimeZoneId = timeZoneId });
        }
        finally
        {
            if (session is null && !demo) await js.TryInvokeVoidAsync("powatchInference.stopMonitor");
        }

        if (session is null)
        {
            return "The server could not be reached, so no session was started.";
        }

        _video = video;
        Captions = enableVlm;
        _batcher = new TickBatcher(time);
        _vlm = new VlmScheduler(time);
        _highlights = new HighlightRules(time);
        _sitting = new SittingStreak(TimeSpan.FromMinutes(SitNudgeMinutes));
        _observing.Clear();
        _calledFrom.Clear();
        _depthByTrack.Clear();
        _apparelByTrack.Clear();
        Conversation = new ConversationTracker();
        Interactions.Clear();
        Graph.Clear();
        _inFrame = null;
        _scene = demo ? new SyntheticScene() : null;
        _demoStep = 0;
        _cts = new CancellationTokenSource();
        Live = new LiveSensingState { Session = session, Demo = demo, StartedUtc = session.StartedUtc };
        // A new recording makes the last one's recap card stale.
        Recap = null;
        await js.TryInvokeVoidAsync("powatchOutbox.guard", session.Id.ToString());
        Rules = await WatchRules.LoadAsync(js);
        _lastAlert.Clear();
        Cue("start");

        if (!demo)
        {
            _self = DotNetObjectReference.Create(this);
            await js.TryInvokeVoidAsync("powatchPixels.start", video, _self, 250);
            // The face model's points, drawn straight over the camera and read on device (SensingSession.Faces.cs).
            if (ReadFaces)
            {
                StartFaces();
                StartDesk();
                await js.TryInvokeVoidAsync("powatchFaces.start", video);
            }
            // Body points the same way: a faint stick figure, read on device (SensingSession.Bodies.cs).
            if (ReadPosture)
            {
                StartBodies();
                await js.TryInvokeVoidAsync("powatchBodies.setCapture", FullBodyCapture);
                await js.TryInvokeVoidAsync("powatchBodies.start", video);
            }
            // Asked once per session: the browser shows its own microphone prompt the first time.
            if (Listening)
            {
                var heard = await js.TryInvokeAsync<string>("powatchAudio.start", _self);
                Live.AudioStatus = heard == "OK" ? "listening" : heard ?? "The microphone could not be started.";
            }
            _ = LoadDetectorAsync(video!.Value, _cts.Token);
        }

        _ = RunLoopAsync(FlushEvery, FlushAsync, _cts.Token);
        _ = RunLoopAsync(TimeSpan.FromSeconds(30), _ => SaveSummaryAsync(), _cts.Token);
        if (!demo) _ = RunLoopAsync(TimeSpan.FromMinutes(5), _ => CapturePeriodicSnapshotAsync(), _cts.Token);
        _ = ChapterLoopAsync(session.Id, _cts.Token);
        _ = RunLoopAsync(demo ? DemoStep : TimeSpan.FromSeconds(1), demo ? DemoTickAsync : VlmTickAsync, _cts.Token);
        Paused = false;
        Notify();
        return null;
    }

    /// <summary>Starts a camera (or demo) session with the <see cref="Captions"/> setting in the local time zone.</summary>
    public Task<string?> StartAsync(bool demo) => StartAsync(demo ? null : Feed, demo, Captions, TimeZoneInfo.Local.Id);

    /// <summary>Shows the camera over <paramref name="slot"/> while a camera session runs; hides it otherwise.</summary>
    public async Task DockFeedAsync(ElementReference slot)
    {
        if (Feed is { } feed && IsRunning && !Live.Demo)
            await js.TryInvokeVoidAsync("powatchFeed.dock", feed, slot);
        else
            await js.TryInvokeVoidAsync("powatchFeed.undock");
    }

    /// <summary>One metric's session mean, range and line for the Journal; null when it was never read.</summary>
    private static MetricSummaryDto? Summarise(MetricTrend trend, int digits) => trend.Mean is { } mean
        ? new MetricSummaryDto
        {
            Mean = Math.Round(mean, digits),
            Low = trend.Range?.Low,
            High = trend.Range?.High,
            History = [.. trend.History]
        }
        : null;

    /// <summary>Snapshots the current on-device face, body and (when opted in) desk session aggregates into a storable DTO.</summary>
    public SessionSummaryDto? BuildSummary()
    {
        var hasFaces = FaceTrends.SessionBeauty is not null || FaceTrends.SessionAge is not null || FaceTrends.FacesHistory.Count > 0 || FacesLabelled > 0 || _faces.SessionDominantGazeTarget is not null;
        var hasBodies = Bodies.ObservedSeconds >= 1 || Bodies.PostureScore is not null || Bodies.MeanEnergy is not null || Bodies.MeanNeckAngleDeg is not null;
        var desk = Desk.ToSummary();
        var conv = Conversation.Summary();
        var hasScene = Live.AllOcrText.Count > 0
            || Live.AllSceneRegions.Count > 0
            || Interactions.ActivitySeconds.Any(kv => kv.Value >= 1)
            || conv.TotalTurns > 0
            || Live.AllSoundsHeard.Count > 0
            || Live.MeanColorTempKelvin is not null
            || Live.AllApparelColors.Count > 0
            || Live.AllSpatialRelations.Count > 0;
        if (!hasFaces && !hasBodies && desk is null && !hasScene) return null;

        FaceSummaryDto? faces = hasFaces ? new FaceSummaryDto
        {
            MeanBeauty = FaceTrends.SessionBeauty is { } mb ? Math.Round(mb, 1) : null,
            BeautyLow = FaceTrends.BeautyRange?.Low,
            BeautyHigh = FaceTrends.BeautyRange?.High,
            MeanAge = FaceTrends.SessionAge is { } ma ? Math.Round(ma, 1) : null,
            AgeLow = FaceTrends.AgeRange?.Low,
            AgeHigh = FaceTrends.AgeRange?.High,
            MaxFacesAtOnce = FaceTrends.FacesHistory.Count > 0 ? (int)Math.Round(FaceTrends.FacesHistory.Max()) : 0,
            FacesLabelled = FacesLabelled,
            MaleShare = FaceTrends.SessionSexSplit?.Male,
            FemaleShare = FaceTrends.SessionSexSplit?.Female,
            BeautyHistory = [.. FaceTrends.BeautyHistory],
            AgeHistory = [.. FaceTrends.AgeHistory],
            Mood = Summarise(FaceTrends.Mood, 1),
            EmotionShares = FaceTrends.EmotionShares.ToDictionary(e => e.Emotion, e => e.Share),
            Smile = Summarise(FaceTrends.Smile, 1),
            Symmetry = Summarise(FaceTrends.Symmetry, 1),
            Proportions = Summarise(FaceTrends.Proportions, 1),
            BlinkRate = Summarise(FaceTrends.BlinkRate, 1),
            FaceShape = FaceTrends.CommonShape?.Shape,
            FaceShapeShare = FaceTrends.CommonShape?.Share,
            FaceRatio = Summarise(FaceTrends.FaceRatio, 3),
            HeartRate = Summarise(FaceTrends.HeartRate, 0),
            DominantGazeTarget = _faces.SessionDominantGazeTarget,
            GazeTargetShares = _faces.SessionGazeTargetShares(),
            LongestFocusStreakSec = _faces.SessionLongestFocusStreakSec,
            TotalGlancesAway = _faces.SessionTotalGlancesAway,
            MutualGazeShare = _faces.SessionMutualGazeShare,
            TopActionUnits = _faces.SessionTopActionUnits(),
            ExpressionTransitions = _faces.SessionExpressionTransitions,
            MeanExpressionVelocity = _faces.SessionMeanExpressionVelocity,
        } : null;

        BodySummaryDto? bodies = hasBodies ? new BodySummaryDto
        {
            ObservedSeconds = Math.Round(Bodies.ObservedSeconds, 1),
            PostureScore = Bodies.PostureScore is { } ps ? Math.Round(ps, 1) : null,
            UprightSeconds = Math.Round(Bodies.UprightSeconds, 1),
            SlumpedSeconds = Math.Round(Bodies.SlumpedSeconds, 1),
            LongestSlumpSeconds = Math.Round(Bodies.LongestSlumpSeconds, 1),
            MeanEnergy = Bodies.MeanEnergy is { } me ? Math.Round(me, 3) : null,
            FullBodySeen = Bodies.FullBodySeen,
            ArmBalance = Bodies.ArmBalance is { } ab ? Math.Round(ab, 3) : null,
            LegBalance = Bodies.LegBalance is { } lb ? Math.Round(lb, 3) : null,
            ShoulderTilt = Bodies.ShoulderTilt is { } st ? Math.Round(st, 1) : null,
            OpenSeconds = Math.Round(Bodies.OpenSeconds, 1),
            ActivitySeconds = Bodies.ActivitySeconds.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value, 1)),
            CueSeconds = Bodies.CueSeconds.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value, 1)),
            EnergyHistory = [.. Bodies.EnergyHistory.Select(v => Math.Round(v, 3))],
            MeanNeckAngleDeg = Bodies.MeanNeckAngleDeg,
            MeanTrunkAngleDeg = Bodies.MeanTrunkAngleDeg,
            MeanFidgetIndex = Bodies.MeanFidgetIndex,
            LongestStillStreakSeconds = Math.Round(Bodies.LongestStillStreakSeconds, 1),
            InterpersonalDistanceMeters = Bodies.InterpersonalDistanceMeters,
        } : null;

        SceneSummaryDto? scene = hasScene ? new SceneSummaryDto
        {
            VisibleTextOcr = [.. Live.AllOcrText],
            SceneRegions = [.. Live.AllSceneRegions],
            InteractionSeconds = Interactions.ActivitySeconds.Where(kv => kv.Value >= 1).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 1)),
            ConversationTurns = conv.TotalTurns,
            TurnSwitches = conv.TurnSwitches,
            SpeakerWordShares = conv.Shares.ToDictionary(s => s.Speaker, s => Math.Round(s.Share * 100.0, 1)),
            MeanWordsPerMin = Live.MeanWordsPerMin,
            MeanPitchHz = Live.MeanPitchHz,
            ConcurrentSounds = [.. Live.AllSoundsHeard],
            LightingTone = Live.MeanColorTempKelvin is { } mk ? (mk < 3800 ? "Warm" : mk > 5600 ? "Cool" : "Neutral") : null,
            MeanColorTempKelvin = Live.MeanColorTempKelvin,
            ApparelColors = [.. Live.AllApparelColors],
            SpatialRelations = [.. Live.AllSpatialRelations],
        } : null;

        return new SessionSummaryDto { Faces = faces, Bodies = bodies, Desk = desk, Scene = scene };
    }

    private async Task SaveSummaryAsync()
    {
        if (Live.Session is not { } session || BuildSummary() is not { } summary) return;
        await api.SaveSessionSummaryAsync(session.Id, summary);
    }

    /// <summary>Stops the session and leaves its recap in <see cref="Recap"/>, whichever control stopped it.</summary>
    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        _cts.Dispose();
        _cts = null;
        Paused = false;

        // Capture the final session-level on-device aggregates before tearing down face/body trackers.
        var finalSummary = BuildSummary();

        await js.TryInvokeVoidAsync("powatchPixels.stop");
        await js.TryInvokeVoidAsync("powatchAudio.stop");
        await js.TryInvokeVoidAsync("powatchFaces.stop");
        StopFaces();
        StopDesk();
        await js.TryInvokeVoidAsync("powatchBodies.stop");
        StopBodies();
        Conversation = new ConversationTracker();
        Interactions.Clear();
        Graph.Clear();
        _depthByTrack.Clear();
        _apparelByTrack.Clear();
        await js.TryInvokeVoidAsync("powatchDetector.stop");
        if (s_detecting == this) s_detecting = null;
        if (_scene is null) await js.TryInvokeVoidAsync("powatchInference.stopMonitor");

        await KeepAsync(_batcher.Flush(final: true));
        // A send cancelled with the session may still be finishing; then one last pass with the final batch.
        try
        {
            await _sending;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed pass must not keep the session from closing; the batches are still in the outbox.
            Console.Error.WriteLine($"Outbox pass failed: {ex.Message}");
        }
        await SendOutboxAsync();
        if (Live.Session is { } session)
        {
            if (finalSummary is not null)
                await api.SaveSessionSummaryAsync(session.Id, finalSummary);

            // Offline or refused: keep the page-exit guard so leaving still ends the session server-side.
            if (await api.StopSessionAsync(session.Id) is { } stopped)
            {
                Live.Session = stopped;
                await js.TryInvokeVoidAsync("powatchOutbox.unguard");
            }
            Recap = new SessionRecap(Live.Session, null);
        }

        Cue("stop");

        _self?.Dispose();
        _self = null;
        Notify();
    }

    /// <summary>Asks for a chapter every ten minutes; a missed one is written by the next call, or when the session ends.</summary>
    private async Task ChapterLoopAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ChapterSettle, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await RunLoopAsync(ChapterEvery, c => api.UpdateStoryAsync(sessionId, cancellationToken: c), ct);
    }

    private static async Task RunLoopAsync(TimeSpan period, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await step(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One bad pass must not end the loop for the rest of the session.
                    Console.Error.WriteLine($"Sensing loop step failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session stopped.
        }
    }

    private void Notify() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        if (IsRunning) await StopAsync();
        _self?.Dispose();
    }
}
