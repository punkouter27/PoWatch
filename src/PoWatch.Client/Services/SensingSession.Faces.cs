using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>One aligned on-device multi-modal behavioral telemetry sample (never uploaded).</summary>
public sealed record BehavioralTelemetryPoint(
    double ElapsedSeconds,
    double? Bpm,
    double? DeltaBpm,
    double DeltaGreenPct,
    double SnrDb,
    double? RespirationBpm,
    double? HrvRmssdMs,
    double? BlinkRatePerMin,
    bool BlinksHalted,
    double? SmileScore,
    double? ConcentrationScore,
    double? AttentionShare,
    bool IsTalking,
    string? ActiveQuirk,
    string? BodyCueSummary,
    string? AlignmentTag);

/// <summary>
/// What the camera reads from the faces in front of it (face-overlay.js): landmarks scored for
/// traditional beauty, age band, presentation, and cross-session matching against Azure Table Storage
/// (<c>POST /api/people/observe</c>) so returning people keep their anonymous "Person N" label and
/// bring their historical face &amp; body appearance stats into the new session.
/// </summary>
public sealed partial class SensingSession
{
    private static readonly TimeSpan PersonSyncEvery = TimeSpan.FromSeconds(15);

    /// <summary>The session the face overlay's readings go to ([JSExport] methods are static).</summary>
    private static SensingSession? s_faces;

    private FaceReadings _faces = new();
    private FaceTrends _faceTrends = new();
    private long _facesStarted = Stopwatch.GetTimestamp();
    private string _faceLabelKey = string.Empty;
    private readonly Dictionary<int, PersonProfileDto> _personBySlot = [];
    private readonly HashSet<int> _returningSlots = [];
    private readonly Dictionary<int, DateTimeOffset> _lastPersonSync = [];

    /// <summary>A face's portrait, kept until its person has one (a new person is only saved with a portrait).</summary>
    private readonly Dictionary<int, string> _thumbBySlot = [];
    private readonly List<BehavioralTelemetryPoint> _behavioralHistory = [];
    private double _lastBehavioralSampleSec = double.NegativeInfinity;
    private DateTimeOffset _lastPulseVisualsPush;
    private DateTimeOffset _lastPulseNotify;
    private double? _baselineBlinkRate;
    private int? _lockedPulseSlot;

    /// <summary>The faces in view right now, in slot order.</summary>
    public IReadOnlyList<FaceReadout> Faces => _faces.InView;

    /// <summary>Pinned face slot for the Optical Pulse console; null auto-selects the primary face.</summary>
    public int? LockedPulseSlot => _lockedPulseSlot;

    /// <summary>The face currently feeding the Optical Pulse telemetry console.</summary>
    public FaceReadout? ActivePulseFace
    {
        get
        {
            var faces = _faces.InView;
            if (faces.Count == 0) return null;
            if (_lockedPulseSlot is { } locked && faces.FirstOrDefault(f => f.Slot == locked) is { } match)
                return match;
            return faces.OrderByDescending(f => f.Pulse?.SnrDb ?? double.NegativeInfinity).First();
        }
    }

    /// <summary>Rolling on-device multi-modal behavioral telemetry strip (last ~90 samples, never uploaded).</summary>
    public IReadOnlyList<BehavioralTelemetryPoint> BehavioralHistory => _behavioralHistory;

    /// <summary>Locks the Optical Pulse console and HUD reticule onto a specific face slot (or null for auto).</summary>
    public void SelectPulseSlot(int? slot)
    {
        if (_lockedPulseSlot == slot) return;
        _lockedPulseSlot = slot;
        _behavioralHistory.Clear();
        _baselineBlinkRate = null;
        _lastBehavioralSampleSec = double.NegativeInfinity;
        _ = js.TryInvokeVoidAsync("powatchFaces.setLockedSlot", slot);
        Notify();
    }

    /// <summary>Matched persistent anonymous person profile for a face slot, if matched in Azure Table Storage.</summary>
    public PersonProfileDto? PersonProfileFor(int slot) => _personBySlot.GetValueOrDefault(slot);

    /// <summary>True when this face slot matched a person seen in a previous session.</summary>
    public bool IsReturningPerson(int slot) => _returningSlots.Contains(slot);

    /// <summary>Mean beauty, age and face count over this session, in 5-second stretches.</summary>
    public FaceTrends FaceTrends => _faceTrends;

    /// <summary>Whether the face models have read anyone this session, so they have loaded.</summary>
    public bool FacesRead => _faces.HasRead;

    /// <summary>How many people this session has given a temporary label.</summary>
    public int FacesLabelled => _faces.Labelled;

    /// <summary>Starts this session's face readings from nobody known.</summary>
    private void StartFaces()
    {
        _faces = new FaceReadings();
        _faceTrends = new FaceTrends();
        _facesStarted = Stopwatch.GetTimestamp();
        _faceLabelKey = string.Empty;
        _personBySlot.Clear();
        _returningSlots.Clear();
        _lastPersonSync.Clear();
        _thumbBySlot.Clear();
        _behavioralHistory.Clear();
        _baselineBlinkRate = null;
        _lastBehavioralSampleSec = double.NegativeInfinity;
        _lockedPulseSlot = null;
        s_faces = this;
    }

    private void StopFaces()
    {
        if (s_faces == this) s_faces = null;
        _faces = new FaceReadings();
        _faceTrends = new FaceTrends();
        _faceLabelKey = string.Empty;
        _personBySlot.Clear();
        _returningSlots.Clear();
        _lastPersonSync.Clear();
        _thumbBySlot.Clear();
        _behavioralHistory.Clear();
        _baselineBlinkRate = null;
        _lastBehavioralSampleSec = double.NegativeInfinity;
        _lockedPulseSlot = null;
    }

    /// <summary>
    /// Pairs each face in view to its closest person track (1-to-1 greedy horizontal matching) so
    /// 2+ people each get their own regular named accurately instead of falling back to single-person only.
    /// </summary>
    private void LinkFaceToRegular(IReadOnlyList<FaceReadout> faces)
    {
        var people = Live.Tracks.Where(t => t.Label == "person").ToList();
        if (faces.Count == 0 || people.Count == 0) return;

        if (faces.Count == 1 && people.Count == 1)
        {
            if (_personBySlot.GetValueOrDefault(faces[0].Slot) is { } singlePerson
                && Live.RegularFor(people[0].TrackId) is { } singleRegular)
            {
                Live.NameRegular(singleRegular.Id, singlePerson.DisplayName);
            }
            return;
        }

        var candidates = (from face in faces
                          let person = _personBySlot.GetValueOrDefault(face.Slot)
                          where person is not null && face.CenterX.HasValue
                          let fx = face.CenterX.GetValueOrDefault()
                          from track in people
                          let dist = Math.Abs(fx - track.Box.CentreX)
                          let inside = fx >= track.Box.X0 - 0.08 && fx <= track.Box.X1 + 0.08
                          where inside || dist <= 0.15
                          orderby inside descending, dist
                          select (face.Slot, person.DisplayName, track.TrackId)).ToList();

        var usedFaces = new HashSet<int>();
        var usedTracks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (slot, name, trackId) in candidates)
        {
            if (!usedFaces.Add(slot) || !usedTracks.Add(trackId)) continue;
            if (Live.RegularFor(trackId) is { } regular) Live.NameRegular(regular.Id, name);
        }
    }

    private void ConsiderPortrait(FaceReadout face)
    {
        var portraitName = _personBySlot.GetValueOrDefault(face.Slot)?.DisplayName ?? face.Label;
        Consider(_highlights.OnFacePortrait(face, portraitName), time.GetUtcNow());
    }

    private BodyReadout? MatchBodyForFace(FaceReadout face)
    {
        var bodies = Bodies.InView;
        if (bodies.Count == 0) return null;
        if (bodies.Count == 1 && _faces.InView.Count == 1) return bodies[0];
        if (face.CenterX is not { } fx) return null;

        return bodies
            .Where(b => b.HeadX is not null)
            .Select(b => (Body: b, Dist: Math.Abs(b.HeadX!.Value - fx)))
            .Where(x => x.Dist <= 0.25)
            .OrderBy(x => x.Dist)
            .Select(x => x.Body)
            .FirstOrDefault();
    }

    /// <summary>
    /// Hands face-overlay.js the label of every face in view, preferring the persistent cross-session
    /// "Person N" label when matched in Azure Table Storage.
    /// </summary>
    private void PushFaceLabels(IReadOnlyList<FaceReadout> faces)
    {
        LinkFaceToRegular(faces);
        var resolved = faces.Select(f => (f.Slot, Name: _personBySlot.GetValueOrDefault(f.Slot)?.DisplayName ?? f.Label ?? string.Empty)).ToList();
        var key = string.Join(',', resolved.Select(f => $"{f.Slot}:{f.Name}"));
        if (key == _faceLabelKey) return;
        _faceLabelKey = key;
        _ = js.TryInvokeVoidAsync("powatchFaces.labels",
            resolved.Select(f => (double)f.Slot).ToArray(),
            resolved.Select(f => f.Name).ToArray());
    }

    /// <summary>
    /// One frame's faces: a slot number each, and per slot 478 points as x, y in units of the frame's
    /// width (<see cref="FaceReadings.OnLandmarks"/>).
    /// </summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceLandmarks(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] meshes)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnLandmarks(slots, meshes);
        session.FeedDeskFaces(session._faces.LastFrame);
        var faces = session._faces.InView;
        var activeSlots = faces.Select(f => f.Slot).ToHashSet();
        foreach (var gone in session._personBySlot.Keys.Where(s => !activeSlots.Contains(s)).ToList())
        {
            session._personBySlot.Remove(gone);
            session._returningSlots.Remove(gone);
            session._lastPersonSync.Remove(gone);
            session._thumbBySlot.Remove(gone);
        }
        session._faceTrends.Observe(faces, Stopwatch.GetElapsedTime(session._facesStarted).TotalSeconds);
        session.FeedConversationVisuals();
        session.PushFaceLabels(faces);
        if (faces.OrderByDescending(f => (f.PortraitPoseScore ?? 0) + (f.DuchenneScore ?? 0)).FirstOrDefault() is { } bestPortrait)
        {
            session.ConsiderPortrait(bestPortrait);
        }
        session.Notify();
    }

    /// <summary>Per-slot 478 MediaPipe z-depth values in frame-width units (<see cref="FaceReadings.OnDepths"/>).</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceDepths(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] depths)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnDepths(slots, depths);
    }

    /// <summary>Per-slot 20-value pixel &amp; heuristic appearance vector (<see cref="FaceReadings.OnAppearance"/>).</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceAppearance(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] values)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnAppearance(slots, values);
    }

    /// <summary>MediaPipe blendshape summary [smile, brow, blink, jawOpen, eyeWide, blinks, …] per face slot.</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceBlendshapes(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] values)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnBlendshapes(slots, values);
        session.FeedDeskJaw(slots, values);
        session.FeedConversationVisuals();
    }

    /// <summary>Forehead and cheek colour samples for the experimental heart rate (<see cref="FaceReadings.OnPulse"/>).</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFacePulse(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] counts,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] samples)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnPulse(slots, counts, samples);
        session.AfterPulseUpdated();
    }

    /// <summary>Multi-ROI (forehead + left/right cheek + glare + motion + yaw) samples at up to 30 fps.</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFacePulseMultiRoi(
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] slots,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] counts,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] samples)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        session._faces.OnPulseMultiRoi(slots, counts, samples);
        session.AfterPulseUpdated();
    }

    /// <summary>Called when the user clicks a face chip on the video overlay to lock the Optical Pulse console onto it.</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceSelected(double slot)
    {
        if (s_faces is not { IsRunning: true } session) return;
        var id = (int)Math.Round(slot);
        session.SelectPulseSlot(session._lockedPulseSlot == id ? null : id);
    }

    private void FeedConversationVisuals()
    {
        var now = time.GetUtcNow();
        foreach (var (slot, lip, talking) in _faces.LipActivities)
        {
            var label = _personBySlot.GetValueOrDefault(slot)?.DisplayName
                ?? _faces.InView.FirstOrDefault(f => f.Slot == slot)?.Label
                ?? $"Face {slot}";
            Conversation.ObserveVisualSpeech(now, slot, label, lip, talking);
        }
    }

    private void AfterPulseUpdated()
    {
        var faces = _faces.InView;
        if (faces.Count == 0) return;

        // If the locked slot left the frame, release lock back to auto.
        if (_lockedPulseSlot is { } locked && faces.All(f => f.Slot != locked))
            _lockedPulseSlot = null;

        var active = ActivePulseFace;
        RecordBehavioralPoint(active);
        var now = DateTimeOffset.UtcNow;
        if (now - _lastPulseVisualsPush >= TimeSpan.FromMilliseconds(100))
        {
            _lastPulseVisualsPush = now;
            PushFacePulseVisuals(faces, active?.Slot);
        }
        if (now - _lastPulseNotify >= TimeSpan.FromMilliseconds(150))
        {
            _lastPulseNotify = now;
            Notify();
        }
    }

    private void PushFacePulseVisuals(IReadOnlyList<FaceReadout> faces, int? activeSlot)
    {
        var slotArr = new double[faces.Count];
        var bpmArr = new double[faces.Count];
        var dgArr = new double[faces.Count];
        var phaseArr = new double[faces.Count];
        var stateArr = new string[faces.Count];
        for (var i = 0; i < faces.Count; i++)
        {
            var f = faces[i];
            slotArr[i] = f.Slot;
            bpmArr[i] = f.Pulse?.Bpm ?? -1;
            dgArr[i] = f.Pulse?.DeltaGreenPct ?? 0;
            phaseArr[i] = f.Pulse?.InstantPulsePhase ?? 0;
            stateArr[i] = f.Pulse?.LockState.ToString().ToUpperInvariant() ?? "SEARCHING";
        }
        _ = js.TryInvokeVoidAsync("powatchFaces.setPulseVisuals", slotArr, bpmArr, dgArr, phaseArr, stateArr, activeSlot);
    }

    private void RecordBehavioralPoint(FaceReadout? face)
    {
        if (face is null) return;
        var elapsed = Stopwatch.GetElapsedTime(_facesStarted).TotalSeconds;
        if (elapsed - _lastBehavioralSampleSec < 0.9) return;
        _lastBehavioralSampleSec = elapsed;

        var p = face.Pulse;
        if (face.BlinkRatePerMin is { } br && br >= 4 && _baselineBlinkRate is null)
            _baselineBlinkRate = br;
        else if (face.BlinkRatePerMin is { } br2 && _baselineBlinkRate is { } baseBr)
            _baselineBlinkRate = (_baselineBlinkRate.Value * 0.95) + (br2 * 0.05);

        var blinksHalted = face.BlinkRatePerMin is { } curBr
            && ((_baselineBlinkRate is { } b && b >= 8 && curBr <= b * 0.45) || curBr < 3);

        var bodyCues = MatchBodyForFace(face)?.Cues ?? BodyCues.None;
        var bodyText = FormatBodyCues(bodyCues);
        var quirk = face.Expressions?.ActiveQuirk;

        var tags = new List<string>(4);
        if (p?.DeltaBpm is { } db && Math.Abs(db) >= 8)
            tags.Add($"BPM {(db >= 0 ? "+" : "")}{db:0}");
        if (blinksHalted)
            tags.Add("blinks halted");
        else if (face.BlinkRatePerMin is { } highBr && _baselineBlinkRate is { } b2 && highBr >= b2 * 1.5 && highBr >= 24)
            tags.Add("rapid blinks");
        if (!string.IsNullOrEmpty(quirk))
            tags.Add(quirk.ToLowerInvariant());
        else if (face.ConcentrationScore is >= 65)
            tags.Add("brow furrow");
        if (face.AttentionShare is < 0.45)
            tags.Add("gaze away");
        if (face.IsTalking)
            tags.Add("talking");
        if (!string.IsNullOrEmpty(bodyText))
            tags.Add(bodyText);

        _behavioralHistory.Add(new BehavioralTelemetryPoint(
            Math.Round(elapsed, 1),
            p?.Bpm,
            p?.DeltaBpm,
            p?.DeltaGreenPct ?? 0,
            p?.SnrDb ?? 0,
            p?.RespirationBpm,
            p?.HrvRmssdMs,
            face.BlinkRatePerMin,
            blinksHalted,
            face.SmileScore,
            face.ConcentrationScore,
            face.AttentionShare,
            face.IsTalking,
            quirk,
            bodyText,
            tags.Count > 0 ? string.Join(" · ", tags.Take(3)) : null));

        if (_behavioralHistory.Count > 90)
            _behavioralHistory.RemoveAt(0);
    }

    private static string? FormatBodyCues(BodyCues cues)
    {
        if (cues == BodyCues.None) return null;
        if (cues.HasFlag(BodyCues.HandToFace)) return "hand to face";
        if (cues.HasFlag(BodyCues.ArmsCrossed)) return "arms crossed";
        if (cues.HasFlag(BodyCues.LeaningIn)) return "leaning in";
        if (cues.HasFlag(BodyCues.LeaningBack)) return "leaning back";
        if (cues.HasFlag(BodyCues.HandsBehindHead)) return "hands behind head";
        if (cues.HasFlag(BodyCues.HandsOnHips)) return "hands on hips";
        return null;
    }

    /// <summary>The face models' reading of one slot's face (<see cref="FaceReadings.OnReading"/>).</summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnFaceReading(
        double slot,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] age,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] presentation,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] descriptor,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] emotion,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] style,
        string? thumbnail)
    {
        if (s_faces is not { IsRunning: true, Paused: false } session) return;
        var slotId = (int)slot;
        var desc = Array.ConvertAll(descriptor, v => (float)v);
        if (!string.IsNullOrEmpty(thumbnail)) session._thumbBySlot[slotId] = thumbnail;
        if (!session._faces.OnReading(slotId, age, presentation, desc,
            emotion.Length > 0 ? emotion : null,
            style.Length == FaceFeatures.StyleVectorLength ? style : null)) return;
        session.PushFaceLabels(session._faces.InView);
        session.Notify();

        var now = DateTimeOffset.UtcNow;
        if (!session._lastPersonSync.TryGetValue(slotId, out var last) || now - last >= PersonSyncEvery)
        {
            session._lastPersonSync[slotId] = now;
            _ = session.SyncPersonProfileAsync(slotId, desc);
        }
    }

    /// <summary>The people the other faces in view have matched: never this face's person too.</summary>
    private List<string> OtherSlotsPeople(int slot) =>
        [.. _personBySlot.Where(kv => kv.Key != slot).Select(kv => kv.Value.Id).Distinct()];

    private async Task SyncPersonProfileAsync(int slot, float[] descriptor)
    {
        var known = _personBySlot.GetValueOrDefault(slot);
        // The portrait goes with every reading until the matched person has one saved.
        var thumbnail = string.IsNullOrEmpty(known?.ThumbnailDataUrl) ? _thumbBySlot.GetValueOrDefault(slot) : null;
        var face = _faces.InView.FirstOrDefault(f => f.Slot == slot);
        if (face is null || Live.Session is not { } session) return;

        var bodies = Bodies.InView;
        var singleBody = bodies.Count == 1;
        // Match face to its own body skeleton spatially so 2+ people each get accurate activity attribution.
        var matchedBody = MatchBodyForFace(face);
        var activity = matchedBody?.Activity.ToString();
        var request = new ObservePersonRequestDto
        {
            SessionId = session.Id,
            TimeZoneId = string.IsNullOrEmpty(session.TimeZoneId) ? TimeZoneInfo.Local.Id : session.TimeZoneId,
            Activity = activity,
            IsTalking = face.IsTalking,
            PersonId = known?.Id,
            ExcludePersonIds = OtherSlotsPeople(slot),
            Descriptor = [.. descriptor],
            ThumbnailDataUrl = thumbnail,
            Beauty = face.Beauty,
            Symmetry = face.Symmetry,
            Golden = face.Golden,
            Thirds = face.Thirds,
            Fifths = face.Fifths,
            AgeYears = face.AgeYears,
            AgeBand = face.AgeBand,
            Presentation = face.Presentation,
            FaceShape = face.FaceShape,
            AttentionShare = face.AttentionShare,
            SmileScore = face.SmileScore,
            ConcentrationScore = face.ConcentrationScore,
            BlinkRatePerMin = face.BlinkRatePerMin,
            FatigueShare = face.FatigueShare,
            TalkingShare = face.TalkingShare,
            DistanceBand = face.DistanceBand,
            Mood = face.Mood,
            Emotion = face.Emotion,
            HeartRateBpm = face.HeartRateBpm,
            UprightScore = singleBody ? Bodies.PostureScore : null,
            MeanEnergy = singleBody ? Bodies.MeanEnergy : null,
            OpenPostureShare = singleBody && Bodies.ObservedSeconds >= 5 ? Bodies.OpenSeconds / Bodies.ObservedSeconds : null,
            ArmBalance = singleBody ? Bodies.ArmBalance : null,
            LegBalance = singleBody ? Bodies.LegBalance : null,
            ShoulderTilt = singleBody ? Bodies.ShoulderTilt : null,
            CanthalTiltDeg = face.Features?.CanthalTiltDeg,
            CanthalTiltLabel = face.Features?.CanthalTiltLabel,
            EyeSpacing = face.Features?.EyeSpacingLabel,
            EyeShape = face.Features?.EyeShapeLabel,
            BrowArch = face.Features?.BrowArchLabel,
            LipRatio = face.Features?.LipRatio,
            LipFullness = face.Features?.LipFullnessLabel,
            CupidsBow = face.Features?.CupidsBowLabel,
            NasalIndex = face.Features?.NasalIndex,
            NoseWidth = face.Features?.NoseWidthLabel,
            NoseBridge = face.Features?.NoseBridgeLabel,
            JawTaper = face.Features?.JawTaperRatio,
            JawAngleDeg = face.Features?.JawAngleDeg,
            JawLabel = face.Features?.JawLabel,
            ChinShape = face.Features?.ChinShapeLabel,
            Fwhr = face.Features?.Fwhr,
            CheekboneHeight = face.Features?.CheekboneHeightLabel,
            FacialDepthScore = face.Features?.FacialDepthScore,
            EyeSymmetry = face.Features?.EyeSymmetry,
            BrowSymmetry = face.Features?.BrowSymmetry,
            MouthSymmetry = face.Features?.MouthSymmetry,
            JawSymmetry = face.Features?.JawSymmetry,
            EyeColor = face.Appearance?.EyeColorLabel,
            EyeColorHex = face.Appearance?.EyeColorHex,
            HairColor = face.Appearance?.HairColorLabel,
            HairColorHex = face.Appearance?.HairColorHex,
            HairLength = face.Appearance?.HairLengthLabel,
            Fringe = face.Appearance?.FringeLabel,
            FacialHair = face.Appearance?.FacialHairLabel,
            Eyewear = face.Appearance?.EyewearLabel,
            EyewearShare = face.Appearance?.EyewearShare,
            Headwear = face.Appearance?.HeadwearLabel,
            Undertone = face.Appearance?.UndertoneLabel,
            SkinHex = face.Appearance?.SkinHex,
            DuchenneSmileShare = face.Expressions?.DuchenneSmileShare,
            ExpressivenessScore = face.Expressions?.ExpressivenessScore,
            PreferredSide = face.Expressions?.PreferredSideLabel,
            PallettScore = face.PallettScore,
            PortraitPoseScore = face.PortraitPoseScore,
            FramingScore = face.FramingScore
        };

        var result = await api.ObservePersonAsync(request);
        if (result is null || !IsRunning) return;

        // Two faces' readings can be in flight together, each unaware of the other's match. If another
        // face took this person meanwhile, drop the answer and ask again on the next reading, which
        // excludes them.
        if (OtherSlotsPeople(slot).Contains(result.Person.Id))
        {
            _lastPersonSync.Remove(slot);
            return;
        }

        _personBySlot[slot] = result.Person;
        if (result.ReturningFromPreviousSession || result.Person.SessionsSeen > 1)
            _returningSlots.Add(slot);
        PushFaceLabels(_faces.InView);
        Notify();
    }
}
