using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Recaps;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Integration;

/// <summary>Session stories, transcripts, posture presence stats, desk summary, and day replay against in-memory Test storage.</summary>
public sealed class FeatureEndpointTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static DateOnly TodayUtc => DateOnly.FromDateTime(DateTime.UtcNow);

    private HttpClient ClientFor(string user)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", user);
        return client;
    }

    private static async Task<SessionDto> ObserveAsync(HttpClient client)
    {
        var session = (await (await client.PostAsJsonAsync("/api/sessions", new StartSessionRequestDto { TimeZoneId = "UTC" }))
            .Content.ReadFromJsonAsync<SessionDto>())!;
        var start = session.StartedUtc;
        var grid = Enumerable.Range(0, SpatialGrid.Cells).Select(i => i == 40 ? 0.8f : 0.1f).ToList();
        var response = await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks =
            [
                new() { StartUtc = start, PixelSamples = 40, DetectorSamples = 10, MotionMean = 0.2, MotionMax = 0.5, LuminanceMean = 0.6,
                        MotionGrid = grid, Classes = new() { ["person"] = new() { Max = 1, Mean = 1 } } },
                new() { StartUtc = start.AddMilliseconds(10), PixelSamples = 40, MotionMean = 0.1, MotionMax = 0.2, LuminanceMean = 0.6, MotionGrid = grid },
            ],
            Events =
            [
                new() { AtUtc = start, Kind = "TrackEnter", TrackId = "T1", Class = "person", Edge = "Left" },
                new() { AtUtc = start.AddMilliseconds(4), Kind = "Caption", Text = "A person crosses the room." },
                new() { AtUtc = start.AddMilliseconds(6), Kind = "Notable", Text = "Someone new", Score = 0.9 },
            ]
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return session;
    }

    [Fact]
    public async Task A_stopped_session_gets_its_chapters_joined_into_one_story_written_once()
    {
        using var client = ClientFor($"storyteller-{Guid.NewGuid():N}");
        var session = await ObserveAsync(client);

        var running = (await (await client.PostAsync($"/api/sessions/{session.Id}/story", null, TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<SessionStoryDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Empty(running.Chapters);
        Assert.Null(running.Story);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/sessions/{session.Id}/stop", null, TestContext.Current.CancellationToken)).StatusCode);
        var told = (await (await client.PostAsync($"/api/sessions/{session.Id}/story", null, TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<SessionStoryDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        var chapter = Assert.Single(told.Chapters);
        Assert.NotEqual(TemplateRecap.NothingObserved, chapter.Text);
        Assert.Contains(chapter.Text, told.Story, StringComparison.Ordinal);

        // Stored, not rewritten on the next read.
        var again = (await (await client.PostAsync($"/api/sessions/{session.Id}/story", null, TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<SessionStoryDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(told.WrittenUtc, again.WrittenUtc);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/sessions/{Guid.NewGuid()}/story", null, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task What_the_microphone_heard_is_a_transcript_and_part_of_the_story()
    {
        using var client = ClientFor($"listener-{Guid.NewGuid():N}");
        var session = (await (await client.PostAsJsonAsync("/api/sessions", new StartSessionRequestDto { TimeZoneId = "UTC" }, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<SessionDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        var start = session.StartedUtc;
        var ingest = await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks = [new() { StartUtc = start, PixelSamples = 40, LuminanceMean = 0.6, SoundMean = 0.3, SoundMax = 0.7 }],
            Events =
            [
                new() { AtUtc = start.AddMilliseconds(1), Kind = "Speech", Text = "Has anyone seen my keys?" },
                new() { AtUtc = start.AddMilliseconds(3), Kind = "Sound", Text = "Bark", Score = 0.8 },
                new() { AtUtc = start.AddMilliseconds(4), Kind = "Speech", Text = "Found them." },
            ]
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        var heard = (await client.GetFromJsonAsync<List<HeardLineDto>>($"/api/sessions/{session.Id}/transcript", cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(["Has anyone seen my keys?", "Found them."], heard.Select(l => l.Text));

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/sessions/{session.Id}/stop", null, TestContext.Current.CancellationToken)).StatusCode);
        var story = (await (await client.PostAsync($"/api/sessions/{session.Id}/story", null, TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<SessionStoryDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Contains("someone said: “Has anyone seen my keys?”", story.Story, StringComparison.Ordinal);
        Assert.Contains("a dog barking", story.Story, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/sessions/{Guid.NewGuid()}/transcript", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Posture_read_in_the_browser_comes_back_as_person_time_in_the_presence_numbers()
    {
        using var client = ClientFor($"sitter-{Guid.NewGuid():N}");
        var session = (await (await client.PostAsJsonAsync("/api/sessions", new StartSessionRequestDto { TimeZoneId = "UTC" }, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<SessionDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        var start = session.StartedUtc.AddSeconds(2);
        var ingest = await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks =
            [
                new() { StartUtc = start, PixelSamples = 40, DetectorSamples = 10, SittingSeconds = 10, StandingSeconds = 0.5 },
                new() { StartUtc = start.AddSeconds(10), PixelSamples = 40, DetectorSamples = 10, SittingSeconds = 7.5, LyingSeconds = 2 },
            ]
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        var presence = (await client.GetFromJsonAsync<PresenceStatsDto>("/api/stats/presence?range=today&tz=UTC", cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(17.5, presence.SittingSeconds, 6);
        Assert.Equal(0.5, presence.StandingSeconds, 6);
        Assert.Equal(2, presence.LyingSeconds, 6);
        Assert.True(presence.LongestSittingSeconds > 0);

        var absurd = await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks = [new() { StartUtc = start.AddSeconds(20), SittingSeconds = 100_000 }]
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, absurd.StatusCode);
    }

    [Fact]
    public async Task The_replay_has_each_observed_minute_with_its_grid_and_the_days_events()
    {
        var user = $"replay-{Guid.NewGuid():N}";
        using var client = ClientFor(user);
        var session = await ObserveAsync(client);

        // T1 came in unrecognised and left as a named face profile: the replay labels the entrance too.
        await factory.Services.GetRequiredService<IPersonProfileStore>().UpsertAsync(
            new PersonProfile { Id = "sam", UserId = user, Number = 1, CustomName = "Sam", Descriptor = [0.1f, 0.2f] }, CancellationToken.None);
        var exit = await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Events = [new() { AtUtc = session.StartedUtc.AddSeconds(9), Kind = "TrackExit", TrackId = "T1", Class = "person", Edge = "Right", RegularId = "sam" }]
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, exit.StatusCode);

        var replay = await client.GetFromJsonAsync<ReplayDayDto>($"/api/stats/replay?date={TodayUtc:yyyy-MM-dd}&tz=UTC", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(replay);
        Assert.InRange(replay.Minutes.Count, 1, 2);
        var grids = Convert.FromBase64String(replay.Grids);
        Assert.Equal(replay.Minutes.Count * SpatialGrid.Cells, grids.Length);
        Assert.Equal(255, grids[40]);
        Assert.Contains(replay.Events, e => e is { Kind: "caption", Text: "A person crosses the room." });
        Assert.Contains(replay.Events, e => e is { Kind: "moment" });
        Assert.Contains(replay.Events, e => e is { Kind: "enter", Class: "person", Who: "Sam" });
        Assert.Contains(replay.Events, e => e is { Kind: "exit", Who: "Sam" });

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/stats/replay?date=yesterday", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Removed_routes_return_not_found()
    {
        using var client = ClientFor($"assist-{Guid.NewGuid():N}");
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/ask/rule", new { Text = "a dog at night" }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/ask", new { Question = "When is it busiest?" }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/profile", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/regulars", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/stories/week", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/alerts/parse", new { Text = "a cat" }, ct)).StatusCode);
    }

    [Fact]
    public async Task Opted_in_desk_summary_round_trips()
    {
        using var client = ClientFor($"desk-{Guid.NewGuid():N}");
        var session = await ObserveAsync(client);

        var summary = new SessionSummaryDto
        {
            Bodies = new BodySummaryDto { ObservedSeconds = 300, PostureScore = 84 },
            Desk = new DeskSummaryDto
            {
                PresentSeconds = 300,
                FocusSeconds = 240,
                LongestFocusSeconds = 180,
                TalkingSeconds = 30,
                Calls = 1,
                CallSeconds = 60,
                FocusMinutes = [0.8, 0.9]
            }
        };
        var saved = await client.PutAsJsonAsync($"/api/sessions/{session.Id}/summary", summary, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var fetched = await client.GetFromJsonAsync<SessionDto>($"/api/sessions/{session.Id}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(180, fetched!.Summary!.Desk!.LongestFocusSeconds);
        Assert.Equal(84, fetched.Summary.Bodies!.PostureScore);
    }
}
