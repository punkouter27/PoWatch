using System.Net;
using System.Net.Http.Json;
using PoWatch.Shared.Models;

namespace PoWatch.E2EAPI;

public sealed class RegularsE2ETests(ApiE2EFactory factory) : IClassFixture<ApiE2EFactory>
{
    private HttpClient ClientFor(string user)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", user);
        return client;
    }

    [Fact]
    public async Task Face_profiles_observe_rename_and_stay_isolated_per_user()
    {
        using var client = ClientFor($"people-{Guid.NewGuid():N}");
        using var stranger = ClientFor($"other-{Guid.NewGuid():N}");
        var ct = TestContext.Current.CancellationToken;

        var observed = await (await client.PostAsJsonAsync("/api/people/observe", new ObservePersonRequestDto
        {
            Descriptor = [0.2f, 0.4f, 0.6f, 0.8f],
            ThumbnailDataUrl = "data:image/jpeg;base64,/9j/4AAQ",
            Beauty = 75,
        }, ct)).Content.ReadFromJsonAsync<ObservePersonResultDto>(ct);
        Assert.NotNull(observed);

        var renamed = await (await client.PutAsJsonAsync($"/api/people/{Uri.EscapeDataString(observed!.Person.Id)}/name",
            new RenamePersonRequestDto { Name = "Alex" }, ct)).Content.ReadFromJsonAsync<PersonProfileDto>(ct);
        Assert.Equal("Alex", renamed!.DisplayName);

        Assert.Single((await client.GetFromJsonAsync<List<PersonProfileDto>>("/api/people", ct))!);
        Assert.Empty((await stranger.GetFromJsonAsync<List<PersonProfileDto>>("/api/people", ct))!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/regulars", ct)).StatusCode);
    }
}
