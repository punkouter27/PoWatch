using System.Net;
using System.Net.Http.Json;
using PoWatch.Application.Features.Recaps;
using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Integration;

/// <summary>
/// Coverage for the journal storytelling upgrades: natural episodes, denoising, person-name merging,
/// six narrative lenses, length budgets, guided fact-repair, ear-first briefings, and new endpoints.
/// </summary>
public sealed class JournalStoryTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Story_beats_segments_natural_episodes_deduplicates_near_identical_captions_and_resolves_person_names()
    {
        var regulars = new[]
        {
            new Regular { Id = "r1", UserId = "u1", Class = "person", Number = 4, FirstSeenUtc = T0, LastSeenUtc = T0 },
        };
        var profiles = new[]
        {
            new PersonProfile { Id = "p1", UserId = "u1", Number = 1, CustomName = "Alex", Descriptor = [0.1f, 0.2f] },
        };
        var names = StoryBeats.MergePersonNames(regulars, profiles);
        Assert.Equal("Alex", names["r1"]);
        Assert.Equal("Alex", names["p1"]);

        var session = Guid.NewGuid();
        var events = new List<SceneEvent>
        {
            new() { SessionId = session, AtUtc = T0, Kind = SceneEventKind.TrackEnter, TrackId = "t1", Class = "person", Edge = FrameEdge.Left, RegularId = "r1" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(1), Kind = SceneEventKind.Caption, Text = "A person sitting in front of a computer monitor" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(2), Kind = SceneEventKind.Caption, Text = "Person sitting in front of computer monitor typing" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(2.5), Kind = SceneEventKind.Speech, Text = "Thank you for watching!" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(3), Kind = SceneEventKind.Speech, Text = "Let's wrap up this demo before lunch.", RegularId = "r1" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(3.2), Kind = SceneEventKind.TrackEnter, TrackId = "obj-ghost", Class = "toothbrush", Score = 0.35 },
            // 10-minute quiet gap forces a new natural episode.
            new() { SessionId = session, AtUtc = T0.AddMinutes(14), Kind = SceneEventKind.TrackExit, TrackId = "t1", Class = "person", Edge = FrameEdge.Right, RegularId = "r1", DwellSeconds = 14 * 60 },
        };

        var plan = StoryBeats.Plan(events, [], TimeZoneInfo.Utc, names);
        Assert.NotNull(plan.Episodes);
        Assert.Equal(2, plan.Episodes!.Count);
        Assert.Equal("Opening", plan.Episodes[0].ArcLabel);
        Assert.Equal("Closing", plan.Episodes[1].ArcLabel);

        var lines = StoryBeats.Lines(plan);
        Assert.Contains(lines, l => l.StartsWith("EPISODE 1 ·", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("EPISODE 2 ·", StringComparison.Ordinal));
        Assert.Single(plan.Timeline, l => l.Contains("saw:", StringComparison.Ordinal));
        Assert.Single(plan.Timeline, l => l.Contains("said (Alex):", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Timeline, l => l.Contains("toothbrush", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Timeline, l => l.Contains("Thank you for watching", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Recap_prompt_supports_all_six_lenses_lengths_room_label_repair_prompt_and_ear_first_briefing()
    {
        Assert.Equal(6, RecapStyles.All.Count);
        Assert.Equal(RecapStyles.Noir, RecapStyles.Normalize("noir"));
        Assert.Equal(RecapStyles.Sports, RecapStyles.Normalize("SPORTS"));
        Assert.Equal(3, RecapLengths.All.Count);
        Assert.True(RecapLengths.MaxTokens(RecapLengths.Full) > RecapLengths.MaxTokens(RecapLengths.Standard));
        Assert.True(RecapLengths.MaxTokens(RecapLengths.Standard) > RecapLengths.MaxTokens(RecapLengths.Quick));

        var sys = RecapPrompt.SystemFor(RecapStyles.Noir, RecapLengths.Full, "Home Office");
        Assert.Contains("classic-noir", sys, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Home Office", sys, StringComparison.Ordinal);

        var storySys = RecapPrompt.StorySystemFor(RecapStyles.Sports, RecapLengths.Quick, "Studio");
        Assert.Contains("play-by-play", storySys, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Studio", storySys, StringComparison.Ordinal);

        const string facts = "<facts>\nMonday: 2 visits at 09:00.\n</facts>";
        var unexpected = RecapPrompt.UnexpectedNumbers("There were 7 visits and 2 arrivals.", facts);
        Assert.Equal([7d], unexpected);
        var repair = RecapPrompt.RepairPrompt("There were 7 visits.", unexpected, facts);
        Assert.Contains("7", repair, StringComparison.Ordinal);
        Assert.Contains("<draft>", repair, StringComparison.Ordinal);

        var recap = new RecapDto
        {
            Title = "Monday",
            Headline = "Quiet morning · peaked at 09:30",
            Summary = "At 14:05 someone worked under warm light (3200K).",
            PullQuotes = ["Remember to send the deck after lunch."],
        };
        var spoken = TemplateRecap.SpokenBriefing(recap, length: RecapLengths.Standard);
        Assert.Contains("9:30 AM", spoken, StringComparison.Ordinal);
        Assert.Contains("2:05 PM", spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("3200K", spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("·", spoken, StringComparison.Ordinal);
        Assert.Contains("Remember to send the deck", spoken, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_and_period_story_briefing_and_retell_endpoints_answer_with_expected_contracts()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", "story-tester");

        var ct = TestContext.Current.CancellationToken;
        var recap = await client.GetFromJsonAsync<RecapDto>("/api/recaps/day/2026-01-05?tz=UTC&ai=false&style=noir&length=quick&room=Office", ct);
        Assert.NotNull(recap);
        Assert.Equal("noir", recap!.Style);
        Assert.Equal("quick", recap.Length);

        var periodBriefing = await client.GetFromJsonAsync<BriefingDto>("/api/stories/week/briefing?date=2026-01-05&tz=UTC&style=sports&length=quick", ct);
        Assert.NotNull(periodBriefing);
        Assert.False(string.IsNullOrWhiteSpace(periodBriefing!.Text));

        var missingSessionBriefing = await client.GetAsync($"/api/sessions/{Guid.NewGuid()}/briefing?style=story&length=standard", ct);
        Assert.Equal(HttpStatusCode.NotFound, missingSessionBriefing.StatusCode);

        var missingRetell = await client.PostAsync($"/api/sessions/{Guid.NewGuid()}/story?retell=true&style=noir&length=full&room=Office", content: null, ct);
        Assert.Equal(HttpStatusCode.NotFound, missingRetell.StatusCode);
    }
}
