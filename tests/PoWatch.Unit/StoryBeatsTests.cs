using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Unit;

/// <summary>
/// The beats a session's story is told from: a timeline of short facts, the cast, and the room once.
/// These are what replaced chapters of finished sentences, where every ten minutes restated the light
/// and the loudest moment and a joined story read as a list.
/// </summary>
public sealed class StoryBeatsTests
{
    private static readonly Guid Session = new("11111111-2222-3333-4444-555555555555");
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 20, 20, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo UtcMinus5 =
        TimeZoneInfo.CreateCustomTimeZone("Test/UTC-5", TimeSpan.FromHours(-5), "UTC-5", "UTC-5");
    private static readonly Dictionary<string, string> Names = new() { ["r1"] = "Person 4" };

    [Fact]
    public Task A_session_reaches_the_model_as_a_timeline_cast_and_room_not_as_sentences()
    {
        var events = new List<SceneEvent>
        {
            Move(0, SceneEventKind.TrackEnter, "t1", "person", FrameEdge.Left),
            Caption(1, "a man stands next to a chair."),
            Said(2, "Oh, bye.", "r1"),
            // Recognition lands by the time a track leaves; the exit names the entrance it belonged to.
            Move(20, SceneEventKind.TrackExit, "t1", "person", FrameEdge.Right, dwell: 20 * 60) with { RegularId = "r1" },
        };

        var plan = StoryBeats.Plan(events, [Tick(0, luminance: 0.8)], UtcMinus5, Names);
        var lines = StoryBeats.Lines(plan);
        var prompt = RecapPrompt.StoryUser(lines);

        Assert.Equal("SESSION 15:20–15:40 · 20 minutes", lines[0]);
        Assert.Contains("15:20 in from the left: Person 4", plan.Timeline);
        Assert.Contains("15:21 saw: a man stands next to a chair.", plan.Timeline);
        Assert.Contains("15:22 said (Person 4): “Oh, bye.”", plan.Timeline);
        Assert.Contains("15:40 out to the right: Person 4", plan.Timeline);
        Assert.Contains("Person 4: arrived 15:20 from the left, left 15:40, 20 minutes in frame.", plan.Cast);
        // One section each, in order, fenced: the shape of the session survives into the prompt.
        Assert.StartsWith("<facts>\n", prompt, StringComparison.Ordinal);
        Assert.EndsWith("\n</facts>", prompt, StringComparison.Ordinal);
        Assert.Contains("\nCAST\n", prompt, StringComparison.Ordinal);
        Assert.Contains("\nTIMELINE\n", prompt, StringComparison.Ordinal);
        return Task.CompletedTask;
    }

    [Fact]
    public Task The_room_is_described_once_however_long_the_session_runs()
    {
        // Ninety minutes, a person arriving in every ten: the old input said "the room stayed bright
        // throughout" nine times, once per chapter, and a joined story had to weld them together.
        var events = new List<SceneEvent>();
        for (var block = 0; block < 9; block++)
            events.Add(Move(block * 10, SceneEventKind.TrackEnter, $"t{block}", "person", FrameEdge.Left));
        var ticks = Enumerable.Range(0, 9).Select(b => Tick(b * 10, luminance: 0.8)).ToList();

        var plan = StoryBeats.Plan(events, ticks, UtcMinus5, new Dictionary<string, string>());
        var prompt = RecapPrompt.StoryUser(StoryBeats.Lines(plan));

        Assert.Equal(1, StoryBeats.Lines(plan).Count(l => l.StartsWith("ROOM", StringComparison.Ordinal)));
        Assert.Equal(1, prompt.Split("The room").Length - 1);
        Assert.Equal(9, plan.Timeline.Count(l => l.Contains(" in from the left: ", StringComparison.Ordinal)));
        return Task.CompletedTask;
    }

    [Fact]
    public Task The_same_caption_or_sound_is_one_sighting_not_a_transcript()
    {
        var events = new List<SceneEvent>();
        for (var i = 0; i < 12; i++)
        {
            events.Add(Caption(i, "a man sitting in front of a computer monitor"));
            events.Add(Sound(i, "Music"));
        }

        var plan = StoryBeats.Plan(events, [], UtcMinus5, Names);

        Assert.Single(plan.Timeline, l => l.Contains("saw: ", StringComparison.Ordinal));
        Assert.Single(plan.Timeline, l => l.Contains("heard: music", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static SceneEvent Move(int minutes, SceneEventKind kind, string track, string @class, FrameEdge edge, double? dwell = null) => new()
    {
        SessionId = Session,
        AtUtc = T0.AddMinutes(minutes),
        Kind = kind,
        TrackId = track,
        Class = @class,
        Edge = edge,
        DwellSeconds = dwell
    };

    private static SceneEvent Caption(int minutes, string text) => new()
    {
        SessionId = Session,
        AtUtc = T0.AddMinutes(minutes),
        Kind = SceneEventKind.Caption,
        Text = text
    };

    private static SceneEvent Said(int minutes, string text, string regular) => new()
    {
        SessionId = Session,
        AtUtc = T0.AddMinutes(minutes),
        Kind = SceneEventKind.Speech,
        Text = text,
        RegularId = regular
    };

    private static SceneEvent Sound(int minutes, string label) => new()
    {
        SessionId = Session,
        AtUtc = T0.AddMinutes(minutes),
        Kind = SceneEventKind.Sound,
        Text = label
    };

    private static Tick Tick(int minutes, double luminance) => new()
    {
        SessionId = Session,
        StartUtc = T0.AddMinutes(minutes),
        LuminanceMean = luminance,
        MotionMean = 0.2,
        MotionMax = 0.2
    };
}
