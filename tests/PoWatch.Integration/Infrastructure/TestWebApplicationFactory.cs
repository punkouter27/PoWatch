using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PoWatch.Api.Features.Diagnostics;
using PoWatch.Tests.Shared;

namespace PoWatch.Integration;

/// <summary>
/// WebApplicationFactory that boots the API host in the <c>Test</c> environment with in-memory
/// storage and stubbed external probes, so integration tests run offline without Docker or cloud access.
/// </summary>
public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Integration suite is the Test environment: guest/dev bypass on, Key Vault off, in-memory storage.
        builder.UseEnvironment("Test");
        builder.UseStaticWebAssets();
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureStorage:UseInMemory"] = "true",
                ["AzureStorage:ConnectionString"] = "",
                ["AzureStorage:ServiceUri"] = "",
                ["FeatureFlags:DeveloperBypassAuth"] = "true",
                ["FeatureFlags:EnableKeyVault"] = "false",
                // /api/diag probes Azure OpenAI with a key here, never with the machine's Azure sign-in.
                ["AzureOpenAi:ApiKey"] = "integration-test-key",
                ["ApplicationInsights:ConnectionString"] = ""
            });
        });
        // /api/diag's live probes answer from a stub, so the suite never depends on the internet.
        builder.ConfigureTestServices(services =>
        {
            services.AddPoWatchInMemoryTestStorage();
            services.AddHttpClient(ServiceProbes.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ProbeStub(AzureOpenAiStatus));
        });
    }

    /// <summary>What the stubbed Azure OpenAI answers; a test sets 500 to see a service row degrade.</summary>
    public HttpStatusCode AzureOpenAiStatus { get; init; } = HttpStatusCode.OK;
}

internal sealed class ProbeStub(HttpStatusCode openAi) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.IsLoopback)
            throw new HttpRequestException("Connection refused (stub).");
        if (uri.AbsolutePath.EndsWith("/openai/deployments", StringComparison.Ordinal))
            return Task.FromResult(openAi == HttpStatusCode.OK ? Json("""{"data":[{"id":"gpt-5.4-nano"}]}""") : new HttpResponseMessage(openAi));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
