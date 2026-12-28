using System.Net;
using System.Net.Http.Json;
using PoWatch.Shared.Models;

namespace PoWatch.E2EAPI;

public sealed class RecapE2ETests(ApiE2EFactory factory) : IClassFixture<ApiE2EFactory>
{
    [Fact]
    public async Task Days_get_a_readable_recap_without_any_ai_configured()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", $"recap-{Guid.NewGuid():N}");

        var session = (await (await client.PostAsJsonAsync("/api/sessions", new StartSessionRequestDto { TimeZoneId = "UTC" }, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<SessionDto>(cancellationToken: TestContext.Current.CancellationToken))!;
        var at = session.StartedUtc.AddSeconds(1);
        (await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks = [new() { StartUtc = at, PixelSamples = 40, MotionMean = 0.2, MotionMax = 0.4, LuminanceMean = 0.5,
                             Classes = new() { ["person"] = new() { Max = 1, Mean = 1 }, ["cat"] = new() { Max = 1, Mean = 1 } } }],
            Events =
            [
                new() { AtUtc = at, Kind = "TrackEnter", TrackId = "T1", Class = "person", Edge = "Left" },
                new() { AtUtc = at.AddSeconds(2), Kind = "Notable", Text = "First cat of the session", Score = 0.8 },
            ]
        }, cancellationToken: TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var day = DateOnly.FromDateTime(at.UtcDateTime);
        var daily = await client.GetFromJsonAsync<RecapDto>($"/api/recaps/day/{day:yyyy-MM-dd}?tz=UTC", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("template", daily!.Source);
        Assert.Contains(daily.Numbers, n => n is { Label: "Visits", Value: "1" });
        Assert.Contains(daily.Highlights, h => h.Contains("cat", StringComparison.Ordinal));
        Assert.Equal("First cat of the session", Assert.Single(daily.Moments).Text);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/recaps/day/yesterday", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/recaps/session/{session.Id}.pdf", TestContext.Current.CancellationToken)).StatusCode);
    }
}
