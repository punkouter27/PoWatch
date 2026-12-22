using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Services;
using PoWatch.Infrastructure.Persistence;
using PoWatch.Infrastructure.Runtime;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Integration;

/// <summary>Plain-English alerts, weather links, the briefing and postcard, and the AI answer cache and meter.</summary>
public sealed class NewFeatureTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private HttpClient ClientFor(string user)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", user);
        return client;
    }

    [Theory]
    [InlineData("Tell me when a dog shows up between 6 and 8 pm", "dog:18-20")]
    [InlineData("alert me if someone comes in after 10pm", "person:22-0")]
    [InlineData("someone after midnight", "person:0-6")]
    [InlineData("cat or dog at night", "cat:22-6,dog:22-6")]
    [InlineData("anything from 9 to 5", "*:9-17")]
    [InlineData("a teddy bear", "teddy bear:0-0")]
    [InlineData("a dog on weekends", null)]
    [InlineData("anyone except my cat", null)]
    [InlineData("when the delivery arrives", null)]
    public void Plain_sentences_become_rules_and_anything_unsure_is_left_to_the_model(string sentence, string? expected)
    {
        var rules = WatchRuleParser.Parse(sentence);
        Assert.Equal(expected, rules is null ? null : string.Join(',', rules.Select(r => $"{r.Class}:{r.FromHour}-{r.ToHour}").Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task The_alert_endpoint_reads_a_plain_sentence_without_a_model()
    {
        using var client = ClientFor("alerts");
        var response = await client.PostAsJsonAsync("/api/alerts/parse", new ParseAlertDto("a cat in the morning"), TestContext.Current.CancellationToken);
        var parsed = await response.Content.ReadFromJsonAsync<ParsedAlertDto>(TestContext.Current.CancellationToken);
        Assert.Equal(new WatchRule("cat", 5, 12), Assert.Single(parsed!.Rules));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/alerts/parse", new ParseAlertDto(new string('a', 201)), TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public void Weather_links_report_only_clear_differences_with_enough_days_on_both_sides()
    {
        WeatherSample Day(double rain, double occupancy) => new(rain, 20, 12, occupancy, 1);

        var findings = WeatherLinks.Find([Day(5, 0.6), Day(4, 0.6), Day(8, 0.6), Day(0, 0.3), Day(0, 0.3), Day(0, 0.3)]);
        Assert.Equal("Rainy days: the room was in use 100% more than on dry days.", Assert.Single(findings).Replace(" %", "%", StringComparison.Ordinal));
        Assert.Empty(WeatherLinks.Find([Day(5, 0.6), Day(4, 0.6), Day(0, 0.3), Day(0, 0.3), Day(0, 0.3), Day(0, 0.3)]));
    }

    private sealed class CountingVoice : ISpeechSynthesizer
    {
        public int Calls { get; private set; }

        // Bigger than a table property can hold, as real speech is.
        public Task<byte[]?> SpeakAsync(string text, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<byte[]?>(new byte[300_000]);
        }
    }

    [Fact]
    public async Task The_same_briefing_is_spoken_once_and_then_replayed()
    {
        var voice = new CountingVoice();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISpeechSynthesizer>(voice)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Fake-User", "listener");

        for (var i = 0; i < 2; i++)
            Assert.NotNull((await client.GetFromJsonAsync<BriefingDto>("/api/recaps/day/2026-01-05/briefing?tz=UTC", TestContext.Current.CancellationToken))!.AudioDataUrl);
        Assert.Equal(1, voice.Calls);
    }

    [Fact]
    public async Task An_observed_day_gives_a_briefing_and_a_postcard_and_paid_extras_stay_off()
    {
        var user = $"extras-{Guid.NewGuid():N}";
        using var client = ClientFor(user);
        var session = (await (await client.PostAsJsonAsync("/api/sessions", new StartSessionRequestDto { TimeZoneId = "UTC" }, TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<SessionDto>(TestContext.Current.CancellationToken))!;
        await client.PostAsJsonAsync($"/api/sessions/{session.Id}/batches", new IngestBatchDto
        {
            BatchKey = Guid.NewGuid(),
            Ticks = [new() { StartUtc = session.StartedUtc, PixelSamples = 40, DetectorSamples = 10, Classes = new() { ["cat"] = new() { Max = 1, Mean = 1 } } }],
        }, TestContext.Current.CancellationToken);
        var day = session.StartedUtc.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var briefing = await client.GetFromJsonAsync<BriefingDto>($"/api/recaps/day/{day}/briefing?tz=UTC", TestContext.Current.CancellationToken);
        Assert.StartsWith("Here is ", briefing!.Text, StringComparison.Ordinal);
        Assert.Null(briefing.AudioDataUrl);

        var card = await client.GetFromJsonAsync<PostcardDto>($"/api/postcard?date={day}&tz=UTC", TestContext.Current.CancellationToken);
        Assert.Contains(card!.Lines, line => line.Contains("cat", StringComparison.Ordinal));
        Assert.False(card.HasArt);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsync($"/api/postcard/art?date={day}&tz=UTC", null, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/postcard/art?date={day}&tz=UTC", TestContext.Current.CancellationToken)).StatusCode);
        // The test identity carries no email address, so weekly mail cannot be turned on for it.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/postcard/settings", new PostcardSettingsDto(true, "someone@else.test", false), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<AiUsageDto[]>("/api/diag/ai-usage", TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task A_repeated_question_is_answered_from_the_saved_answer_and_billed_once()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var model = new HttpListener();
        model.Prefixes.Add($"http://localhost:{port}/");
        model.Start();
        var served = 0;
        var serving = Task.Run(async () =>
        {
            while (model.IsListening)
            {
                HttpListenerContext context;
                try { context = await model.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                Interlocked.Increment(ref served);
                var body = Encoding.UTF8.GetBytes("""{"id":"1","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":3,"total_tokens":14}}""");
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        var usage = new InMemoryAiStore();
        services.AddSingleton<IAiUsageStore>(usage);
        services.AddPoWatchRecapAi(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAi:Endpoint"] = $"http://localhost:{port}/",
            ["AzureOpenAi:ApiKey"] = "not-a-real-key",
            ["AzureOpenAi:DeploymentName"] = "metered",
        }).Build());
        await using var provider = services.BuildServiceProvider();
        var chat = provider.GetRequiredService<IAiModelRegistry>().Chain("AzureOpenAi").First();

        for (var i = 0; i < 2; i++)
            Assert.Equal("hello", (await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken)).Text);
        model.Stop();
        await serving;

        Assert.Equal(1, served);
        var total = Assert.Single(await usage.ListAsync(DateOnly.MinValue, TestContext.Current.CancellationToken));
        Assert.Equal((2L, 1L, 11L, 3L), (total.Requests, total.Calls, total.InputTokens, total.OutputTokens));
    }
}
