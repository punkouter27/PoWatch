using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Unit;

public sealed class DeskHabitsTests
{
    private static readonly DeskFrame Focused = new(LookingAtScreen: true, TooClose: false, PitchDeg: 0, EyesClosed: false, MouthOpen: 0.01);
    private static readonly DeskFrame Away = Focused with { LookingAtScreen = false };

    /// <summary>Frames every half second from <paramref name="from"/> for <paramref name="seconds"/>, as the face overlay sends them.</summary>
    private static double Feed(DeskHabits desk, double from, double seconds, DeskFrame frame)
    {
        var at = from;
        for (; at < from + seconds; at += 0.5) desk.OnFace(at, frame);
        return at;
    }

    [Fact]
    public void A_session_adds_up_focus_distance_neck_tiredness_and_talking()
    {
        var desk = new DeskHabits();
        Assert.False(desk.HasFace);

        // Focus: a glance away shorter than the grace keeps the stretch; a long look away ends it.
        var t = Feed(desk, 0, 60, Focused);
        t = Feed(desk, t, 5, Away);
        t = Feed(desk, t, 60, Focused);
        Assert.InRange(desk.FocusSeconds, 118, 121);
        Assert.InRange(desk.LongestFocusSeconds, 124, 126);
        t = Feed(desk, t, 20, Away);
        Assert.Equal(0, desk.FocusNowSeconds);
        t = Feed(desk, t, 30, Focused);
        Assert.InRange(desk.LongestFocusSeconds, 124, 126);
        Assert.InRange(desk.FocusNowSeconds, 28, 30);

        // A gap (nobody in view, a hidden tab) is not counted, and ends the runs that need the person there.
        var present = desk.PresentSeconds;
        t = Feed(desk, t + 60, 1, Focused);
        Assert.InRange(desk.PresentSeconds - present, 0, 1);

        // Too close and head down: totals, and the run that raises the nudge resets the moment it stops.
        t = Feed(desk, t, 40, Focused with { TooClose = true });
        Assert.True(desk.TooCloseNowSeconds >= DeskHabits.TooCloseNudgeSeconds);
        t = Feed(desk, t, 1, Focused);
        Assert.Equal(0, desk.TooCloseNowSeconds);
        Assert.InRange(desk.TooCloseSeconds, 39, 41);
        t = Feed(desk, t, 130, Focused with { PitchDeg = DeskHabits.HeadDownDegrees + 5 });
        Assert.True(desk.HeadDownNowSeconds >= DeskHabits.HeadDownNudgeSeconds);
        Assert.InRange(desk.HeadDownSeconds, 129, 131);
        t = Feed(desk, t, 10, Focused with { PitchDeg = DeskHabits.HeadDownDegrees - 5 });
        Assert.Equal(0, desk.HeadDownNowSeconds);

        // Tiredness: a wide jaw held long enough is one yawn (not one per frame); two recent yawns are tired.
        Assert.False(desk.Tired);
        for (var y = 0; y < 2; y++)
        {
            desk.OnJaw(t, 0.8);
            desk.OnJaw(t + 1, 0.8);
            desk.OnJaw(t + 2, 0.8);
            desk.OnJaw(t + 3, 0.1);
            desk.OnJaw(t + 3.5, 0.6);
            t += 10;
        }
        Assert.Equal(2, desk.Yawns);
        Assert.True(desk.Tired);
        Assert.NotNull(desk.TiredSince);
        // Fifteen minutes on, those yawns are history; drooping eyelids (PERCLOS) say tired on their own.
        t = Feed(desk, t + 3, 900, Focused);
        desk.OnJaw(t, 0.1);
        Assert.False(desk.Tired);
        Assert.Null(desk.TiredSince);
        t = Feed(desk, t, 300, Focused with { EyesClosed = true, LookingAtScreen = false });
        Assert.True(desk.Tired);

        // Talking: speech while the mouth moves is you, otherwise others; both for a while is a call.
        var talking = new DeskHabits();
        var s = 0.0;
        for (var i = 0; i < 30; i++, s += 1)
        {
            talking.OnFace(s, Focused with { MouthOpen = i % 2 == 0 ? 0.03 : 0.08 });
            talking.OnFace(s + 0.5, Focused with { MouthOpen = i % 2 == 0 ? 0.08 : 0.03 });
            talking.OnSound(s + 0.5, 0.8);
        }
        Assert.InRange(talking.TalkingSeconds, 25, 30);
        Assert.False(talking.InCall);
        for (var i = 0; i < 30; i++, s += 1)
        {
            talking.OnFace(s, Focused);
            talking.OnSound(s, 0.8);
        }
        Assert.InRange(talking.OthersTalkingSeconds, 25, 30);
        Assert.True(talking.InCall);
        Assert.Equal(1, talking.Calls);
        // A quiet room for longer than the call window ends the call; it is counted once.
        for (var i = 0; i < 200; i++, s += 1) talking.OnSound(s, 0);
        Assert.False(talking.InCall);
        Assert.Equal(1, talking.Calls);
        Assert.True(talking.CallSeconds > 0);

        // Opt-in DeskSummaryDto snapshot & longitudinal DeskHistoryStats aggregation.
        Assert.Null(new DeskHabits().ToSummary());
        var deskSummary = desk.ToSummary();
        Assert.NotNull(deskSummary);
        Assert.True(deskSummary.FocusSeconds > 100);
        Assert.True(deskSummary.LongestFocusSeconds > 120);

        var day1 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        var history = DeskHistoryStats.Summarize(
        [
            new SessionDto
            {
                Id = Guid.NewGuid(),
                StartedUtc = day1,
                Summary = new SessionSummaryDto
                {
                    Desk = new DeskSummaryDto { PresentSeconds = 600, FocusSeconds = 480, LongestFocusSeconds = 300 },
                    Bodies = new BodySummaryDto { ObservedSeconds = 600, PostureScore = 82 }
                }
            },
            new SessionDto
            {
                Id = Guid.NewGuid(),
                StartedUtc = day1.AddDays(1),
                Summary = new SessionSummaryDto
                {
                    Desk = new DeskSummaryDto { PresentSeconds = 600, FocusSeconds = 360, LongestFocusSeconds = 240 },
                    Bodies = new BodySummaryDto { ObservedSeconds = 600, PostureScore = 76 }
                }
            }
        ]);
        Assert.Equal(2, history.Days.Count);
        Assert.Equal(2, history.PostureStreakDays);
        Assert.Equal(300, history.BestFocusStretchSeconds);
        Assert.Equal(0.7, history.MeanFocusShare!.Value, 3);
        Assert.Equal(79.0, history.MeanPostureScore!.Value, 1);

        // Observation presets match and resolve cleanly.
        Assert.Equal(ObservationPresets.DeskId, ObservationPresets.Match(false, true, true, true, 45));
        Assert.Equal(ObservationPresets.PetId, ObservationPresets.Match(true, true, false, false, 0));
        Assert.Equal(ObservationPresets.WindowId, ObservationPresets.Match(true, false, false, false, 0));
        Assert.Equal(ObservationPresets.FullId, ObservationPresets.Match(true, true, true, true, 45));
        Assert.Equal(ObservationPresets.CustomId, ObservationPresets.Match(false, false, true, false, 30));
        Assert.NotNull(ObservationPresets.Find("DESK"));
        Assert.Null(ObservationPresets.Find("unknown"));
    }
}
