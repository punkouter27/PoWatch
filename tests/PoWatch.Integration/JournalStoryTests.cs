using System.Net;
using System.Net.Http.Json;
using PoWatch.Application.Features.Recaps;
using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Integration;

/// <summary>
/// Coverage for journal storytelling: natural episodes, denoising, face-profile name resolution,
/// guided fact-repair, ear-first briefings, and recap/story endpoints.
/// </summary>
public sealed class JournalStoryTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Story_beats_segments_natural_episodes_deduplicates_near_identical_captions_and_resolves_person_names()
    {
        var profiles = new[]
        {
            new PersonProfile { Id = "p1", UserId = "u1", Number = 1, CustomName = "Alex", Descriptor = [0.1f, 0.2f] },
        };
        var names = StoryBeats.MergePersonNames(profiles);
        Assert.Equal("Alex", names["p1"]);

        var session = Guid.NewGuid();
        var events = new List<SceneEvent>
        {
            new() { SessionId = session, AtUtc = T0, Kind = SceneEventKind.TrackEnter, TrackId = "t1", Class = "person", Edge = FrameEdge.Left, RegularId = "p1" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(1), Kind = SceneEventKind.Caption, Text = "A person sitting in front of a computer monitor" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(2), Kind = SceneEventKind.Caption, Text = "Person sitting in front of computer monitor typing" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(2.5), Kind = SceneEventKind.Speech, Text = "Thank you for watching!" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(3), Kind = SceneEventKind.Speech, Text = "Let's wrap up this demo before lunch.", RegularId = "p1" },
            new() { SessionId = session, AtUtc = T0.AddMinutes(3.2), Kind = SceneEventKind.TrackEnter, TrackId = "obj-ghost", Class = "toothbrush", Score = 0.35 },
            // 10-minute quiet gap forces a new natural episode.
            new() { SessionId = session, AtUtc = T0.AddMinutes(14), Kind = SceneEventKind.TrackExit, TrackId = "t1", Class = "person", Edge = FrameEdge.Right, RegularId = "p1", DwellSeconds = 14 * 60 },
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
    public void Recap_prompt_supports_repair_prompt_and_ear_first_briefing()
    {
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
        var spoken = TemplateRecap.SpokenBriefing(recap);
        Assert.Contains("9:30 AM", spoken, StringComparison.Ordinal);
        Assert.Contains("2:05 PM", spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("3200K", spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("·", spoken, StringComparison.Ordinal);
        Assert.Contains("Remember to send the deck", spoken, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Day_recap_and_session_briefing_endpoints_answer_with_expected_contracts()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", "story-tester");

        var ct = TestContext.Current.CancellationToken;
        var recap = await client.GetFromJsonAsync<RecapDto>("/api/recaps/day/2026-01-05?tz=UTC&ai=false", ct);
        Assert.NotNull(recap);
        Assert.Equal("template", recap!.Source);

        var missingSessionBriefing = await client.GetAsync($"/api/sessions/{Guid.NewGuid()}/briefing", ct);
        Assert.Equal(HttpStatusCode.NotFound, missingSessionBriefing.StatusCode);

        var missingStory = await client.PostAsync($"/api/sessions/{Guid.NewGuid()}/story", content: null, ct);
        Assert.Equal(HttpStatusCode.NotFound, missingStory.StatusCode);
    }
}
