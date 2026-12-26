using PoWatch.Application;
using PoWatch.Application.Features.Recaps;
using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Integration;

/// <summary>
/// Coverage for the on-device scene, audio, body kinematics, gaze, and FACS analytics upgrades.
/// Runs offline with zero external calls.
/// </summary>
public sealed class SceneUnderstandingTests
{
    private static double[] MakeFaceMesh(double centerX, double yawOffset = 0, double irisShiftX = 0, double noseShiftY = 0)
    {
        var mesh = new double[FaceReadings.MeshValues];
        void Set(int pt, double x, double y)
        {
            mesh[pt * 2] = x;
            mesh[(pt * 2) + 1] = y;
        }

        // Key landmarks used by FaceMetrics.Analyze (non-zero forehead + iris).
        Set(10, centerX, 0.20);                        // Forehead
        Set(152, centerX, 0.60);                       // Chin
        Set(1, centerX + yawOffset, 0.40 + noseShiftY);// Nose tip
        Set(234, centerX - 0.14, 0.40);                // Cheek left
        Set(454, centerX + 0.14, 0.40);                // Cheek right
        Set(54, centerX - 0.11, 0.26);                 // Forehead left
        Set(284, centerX + 0.11, 0.26);                // Forehead right
        Set(172, centerX - 0.10, 0.54);                // Jaw left
        Set(397, centerX + 0.10, 0.54);                // Jaw right

        Set(33, centerX - 0.08, 0.32);                 // Eye left outer
        Set(133, centerX - 0.02, 0.32);                // Eye left inner
        Set(159, centerX - 0.05, 0.305);               // Eye left top
        Set(145, centerX - 0.05, 0.335);               // Eye left bottom
        Set(468, centerX - 0.05 + irisShiftX, 0.32);   // Iris left

        Set(362, centerX + 0.02, 0.32);                // Eye right inner
        Set(263, centerX + 0.08, 0.32);                // Eye right outer
        Set(386, centerX + 0.05, 0.305);               // Eye right top
        Set(374, centerX + 0.05, 0.335);               // Eye right bottom
        Set(473, centerX + 0.05 + irisShiftX, 0.32);   // Iris right

        Set(61, centerX - 0.05, 0.49);                 // Mouth left
        Set(291, centerX + 0.05, 0.49);                // Mouth right
        Set(13, centerX, 0.485);                       // Lip top
        Set(14, centerX, 0.495);                       // Lip bottom
        Set(107, centerX - 0.03, 0.28);                // Brow left inner
        Set(336, centerX + 0.03, 0.28);                // Brow right inner
        return mesh;
    }

    [Fact]
    public void Face_gaze_and_extended_facs_blendshapes_compute_targets_action_units_and_mutual_gaze()
    {
        var metrics = FaceMetrics.Analyze(MakeFaceMesh(0.5), 0);
        Assert.NotNull(metrics);
        Assert.Equal("Camera", metrics!.Value.GazeTarget);

        var readings = new FaceReadings();
        var leftFace = MakeFaceMesh(0.30, yawOffset: 0.04);
        var rightFace = MakeFaceMesh(0.70, yawOffset: -0.04);
        readings.OnLandmarks([1, 2], [.. leftFace, .. rightFace]);

        // Backward-compatible stride-17 blendshape call works without throwing.
        var bs17 = new double[17];
        bs17[0] = 0.5;
        readings.OnBlendshapes([1], bs17);

        // Full stride-29 FACS blendshape frames populate action units, transitions and velocity.
        var bs29A = new double[29];
        bs29A[0] = 0.7;  // smile -> AU12 Smile
        bs29A[19] = 0.5; // noseSneer -> AU9 Nose wrinkle
        bs29A[21] = 0.6; // mouthPress -> AU24 Lip press
        readings.OnBlendshapes([1], bs29A);

        var bs29B = new double[29];
        bs29B[1] = 0.8;  // browDown -> AU4 Brow furrow
        readings.OnBlendshapes([1], bs29B);

        var f1 = readings.InView.Single(f => f.Slot == 1);
        Assert.NotNull(f1.GazeTarget);
        Assert.NotNull(f1.Expressions);
        Assert.Contains("AU4 Brow furrow", f1.Expressions!.ActiveActionUnits);
        Assert.True(f1.Expressions.ExpressionTransitions >= 1);
        Assert.True(f1.Expressions.MouthPressCount >= 1);
        Assert.True(f1.Expressions.NoseSneerCount >= 1);
        Assert.NotNull(f1.Expressions.ExpressionVelocity);
        Assert.NotNull(f1.Social);
        Assert.Equal("Facing each other", f1.Social!.FacingLabel);
        Assert.Equal(1.0, f1.Social.MutualGazeShare);
    }

    [Fact]
    public void Conversation_tracker_fuses_visual_lip_activity_and_tracks_speaker_turns()
    {
        var tracker = new ConversationTracker();
        var t0 = new DateTimeOffset(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);

        tracker.ObserveVisualSpeech(t0, 1, "Person 1", 0.02, false);
        tracker.ObserveVisualSpeech(t0, 2, "Person 2", 0.72, true);
        tracker.ObserveVisualSpeech(t0.AddSeconds(0.5), 2, "Person 2", 0.68, true);

        var (speaker, source) = tracker.AttributeSpeaker(t0, 2.0, null, null);
        Assert.Equal("Person 2", speaker);
        Assert.Equal("visual-lip", source);

        tracker.RecordTurn(t0, speaker, "hello world from here", 2.0, 120, 165, source);
        tracker.RecordTurn(t0.AddSeconds(4), "Person 1", "hi back", 1.0, 120, 130, "voice");

        var summary = tracker.Summary();
        Assert.Equal(2, summary.TotalTurns);
        Assert.Equal(1, summary.TurnSwitches);
        Assert.Equal("Person 1", summary.LastSpeaker);
        Assert.Equal(2, summary.Shares.Count);
        Assert.Equal("Person 2", summary.Shares[0].Speaker);
    }

    [Fact]
    public void Scene_interactions_and_3d_scene_graph_detect_object_use_depth_order_and_relations()
    {
        var t0 = new DateTimeOffset(2026, 12, 25, 19, 5, 0, TimeSpan.Zero);
        var person = new TrackState("p1", "person", new Detection("person", 0.95, 0.30, 0.20, 0.60, 0.90), t0, t0) { Posture = Posture.Sitting };
        var cup = new TrackState("c1", "cup", new Detection("cup", 0.88, 0.42, 0.30, 0.50, 0.42), t0, t0);
        var sofa = new TrackState("s1", "couch", new Detection("couch", 0.85, 0.20, 0.55, 0.80, 0.95), t0, t0);
        var frame = new TrackerFrame([person, cup, sofa], [], [], [], new Dictionary<string, int> { ["person"] = 1, ["cup"] = 1, ["couch"] = 1 });

        var interactions = new SceneInteractions();
        var events = interactions.Observe(t0, frame, [], [], id => id == "p1" ? "Alex" : null);
        Assert.Contains(interactions.Active, i => i.PersonLabel == "Alex" && i.Activity == "Drinking" && i.ObjectLabel == "cup");
        Assert.Contains(interactions.Active, i => i.PersonLabel == "Alex" && i.Activity == "Seated" && i.ObjectLabel == "couch");
        Assert.Contains(events, e => e.Contains("drinking", StringComparison.OrdinalIgnoreCase));

        var graph = new SceneGraph();
        var depths = new Dictionary<string, double> { ["p1"] = 0.25, ["c1"] = 0.20, ["s1"] = 0.80 };
        var apparel = new Dictionary<string, string> { ["p1"] = "Deep blue" };
        var snapshot = graph.Update(frame, depths, apparel, "Warm", 3200, id => id == "p1" ? "Alex" : null);

        Assert.Equal("Warm", snapshot.LightingTone);
        Assert.Equal(3200, snapshot.ColorTempKelvin);
        Assert.Equal("Foreground", snapshot.Nodes.Single(n => n.TrackId == "p1").DepthBand);
        Assert.Equal("Deep blue", snapshot.Nodes.Single(n => n.TrackId == "p1").ApparelColor);
        Assert.Equal("Background", snapshot.Nodes.Single(n => n.TrackId == "s1").DepthBand);
        Assert.Contains(snapshot.Relations, r => r.Predicate == "in front of");
    }

    [Fact]
    public void Body_kinematics_extracts_neck_trunk_torso_angles_fidget_and_interpersonal_distance()
    {
        static double[] MakeBody(double hipX, double shoulderLeanZ = -0.05)
        {
            var v = new double[BodyGeometry.ValuesPerBody];
            void Set(int pt, double x, double y, double wx, double wy, double wz)
            {
                var o = pt * BodyGeometry.ValuesPerPoint;
                v[o] = x;
                v[o + 1] = y;
                v[o + 2] = 0.95;
                v[o + 3] = wx;
                v[o + 4] = wy;
                v[o + 5] = wz;
            }

            Set(BodyGeometry.Nose, 0.5, 0.22, hipX, -0.62, shoulderLeanZ);
            Set(BodyGeometry.LeftEar, 0.54, 0.22, hipX + 0.08, -0.62, shoulderLeanZ);
            Set(BodyGeometry.RightEar, 0.46, 0.22, hipX - 0.08, -0.62, shoulderLeanZ);
            Set(BodyGeometry.LeftShoulder, 0.58, 0.34, hipX + 0.18, -0.45, shoulderLeanZ - 0.04);
            Set(BodyGeometry.RightShoulder, 0.42, 0.34, hipX - 0.18, -0.45, shoulderLeanZ + 0.04);
            Set(BodyGeometry.LeftHip, 0.55, 0.62, hipX + 0.12, 0.0, 0.0);
            Set(BodyGeometry.RightHip, 0.45, 0.62, hipX - 0.12, 0.0, 0.0);
            Set(BodyGeometry.LeftWrist, 0.62, 0.55, hipX + 0.25, -0.15, 0.0);
            Set(BodyGeometry.RightWrist, 0.38, 0.55, hipX - 0.25, -0.15, 0.0);
            return v;
        }

        var b1 = MakeBody(0.0, -0.05);
        var b2 = MakeBody(1.5, -0.02);
        var readings = new BodyReadings();
        readings.OnLandmarks([1, 2], [.. b1, .. b2], 1.0);
        readings.OnLandmarks([1, 2], [.. b1, .. b2], 1.5);

        Assert.NotNull(readings.MeanNeckAngleDeg);
        Assert.NotNull(readings.MeanTrunkAngleDeg);
        Assert.NotNull(readings.InterpersonalDistanceMeters);
        Assert.InRange(readings.InterpersonalDistanceMeters!.Value, 1.3, 1.7);
        var readout = readings.InView.Single(b => b.Slot == 1);
        Assert.NotNull(readout.TorsoYawDeg);
        Assert.NotNull(readout.FidgetIndex);
    }

    private static SessionSummaryDto BuildRichSummary() => new()
    {
        Faces = new FaceSummaryDto
        {
            MeanAge = 32,
            DominantGazeTarget = "Screen",
            GazeTargetShares = new Dictionary<string, double> { ["Screen"] = 78, ["Desk / down"] = 22 },
            LongestFocusStreakSec = 45,
            TotalGlancesAway = 3,
            MutualGazeShare = 0.4,
            TopActionUnits = ["AU12 Smile", "AU4 Brow furrow"],
            ExpressionTransitions = 6,
            MeanExpressionVelocity = 12.5,
        },
        Bodies = new BodySummaryDto
        {
            ObservedSeconds = 120,
            PostureScore = 82,
            MeanNeckAngleDeg = 18,
            MeanTrunkAngleDeg = 11,
            MeanFidgetIndex = 24,
            LongestStillStreakSeconds = 35,
            InterpersonalDistanceMeters = 1.4,
        },
        Scene = new SceneSummaryDto
        {
            VisibleTextOcr = ["EXIT", "Coffee Menu"],
            SceneRegions = ["wooden desk", "open notebook"],
            InteractionSeconds = new Dictionary<string, double> { ["Using laptop"] = 90, ["Drinking"] = 18 },
            ConversationTurns = 4,
            TurnSwitches = 2,
            SpeakerWordShares = new Dictionary<string, double> { ["Alex"] = 65, ["Sam"] = 35 },
            MeanWordsPerMin = 132,
            MeanPitchHz = 158,
            ConcurrentSounds = ["Music", "Typing"],
            LightingTone = "Warm",
            MeanColorTempKelvin = 3200,
            ApparelColors = ["Deep blue"],
            SpatialRelations = ["Alex in front of couch"],
        },
    };

    [Fact]
    public void Session_summary_round_trips_all_rich_signals_into_journal_recap_and_ai_prompt()
    {
        var raw = SessionSummaryJson.Serialize(BuildRichSummary());
        var parsed = SessionSummaryJson.Parse(raw);
        Assert.NotNull(parsed);
        Assert.Equal("Warm", parsed!.Scene!.LightingTone);
        Assert.Equal(3200, parsed.Scene.MeanColorTempKelvin);
        Assert.Equal("Screen", parsed.Faces!.DominantGazeTarget);
        Assert.Equal(18, parsed.Bodies!.MeanNeckAngleDeg);

        var t0 = new DateTimeOffset(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);
        var window = new StatsWindowDto { Range = "day", FromUtc = t0, ToUtc = t0.AddHours(1), Grain = "minute", TimeZoneId = "UTC" };
        var facts = new RecapFacts(
            "Friday 25 December 2026",
            "Daily recap · UTC",
            t0,
            t0.AddHours(1),
            TimeZoneInfo.Utc,
            new PresenceStatsDto { Window = window, SecondsObserved = 120, Occupancy = 0.8, Visits = 1 },
            new ObjectStatsDto { Window = window },
            new EnvironmentStatsDto { Window = window },
            null,
            [],
            DaySummary: parsed);

        var recap = TemplateRecap.Build(facts);
        var prompt = RecapPrompt.User(recap);

        Assert.Contains("EXIT", prompt);
        Assert.Contains("using laptop", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("132 wpm", prompt);
        Assert.Contains("158 Hz", prompt);
        Assert.Contains("3200K", prompt);
        Assert.Contains("Deep blue", prompt);
        Assert.Contains("AU12 Smile", prompt);
        Assert.Contains("18° neck bend", prompt);
        Assert.Contains("1.4 m", prompt);
    }

    [Fact]
    public void Story_beats_includes_rich_session_summary_notes_for_ai_story_translation()
    {
        var t0 = new DateTimeOffset(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            new SceneEvent { SessionId = Guid.NewGuid(), AtUtc = t0, Kind = SceneEventKind.TrackEnter, TrackId = "p1", Class = "person", Edge = FrameEdge.Left },
            new SceneEvent { SessionId = Guid.NewGuid(), AtUtc = t0.AddSeconds(30), Kind = SceneEventKind.Caption, Text = "A person at a desk." },
        };
        var plan = StoryBeats.Plan(events, [], TimeZoneInfo.Utc, new Dictionary<string, string>());
        var lines = StoryBeats.Lines(plan, BuildRichSummary());
        var prompt = RecapPrompt.StoryUser(lines);

        Assert.Contains("SCENE & BODY NOTES", prompt);
        Assert.Contains("Coffee Menu", prompt);
        Assert.Contains("Alex in front of couch", prompt);
        Assert.Contains("132 wpm", prompt);
        Assert.Contains("AU4 Brow furrow", prompt);
        Assert.Contains("neck 18°", prompt);
        Assert.True(RecapPrompt.KeepsToFacts("Under warm 3200K lighting, speech averaged 132 wpm with neck angle 18°.", prompt));
    }
}
