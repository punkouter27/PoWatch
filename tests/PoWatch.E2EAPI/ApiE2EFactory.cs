using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PoWatch.Infrastructure.Persistence;
using PoWatch.Tests.Shared;

namespace PoWatch.E2EAPI;

/// <summary>
/// Boots the full API host in the Test environment with in-memory storage (including a loopback HTTP
/// blob host for snapshot PUT/GET) so E2E API scenarios exercise real client-server behaviour offline.
/// </summary>
public sealed class ApiE2EFactory : WebApplicationFactory<Program>
{
    /// <summary>The host's environment; a test that checks Production behaviour builds its own factory with "Production".</summary>
    public string EnvironmentName { get; init; } = "Test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var isProduction = string.Equals(EnvironmentName, "Production", StringComparison.OrdinalIgnoreCase);
        builder.UseEnvironment(EnvironmentName);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureStorage:UseInMemory"] = isProduction ? "false" : "true",
                ["AzureStorage:ConnectionString"] = "",
                ["AzureStorage:ServiceUri"] = isProduction ? "https://prod-check.table.core.windows.net/" : "",
                ["FeatureFlags:EnableKeyVault"] = "false"
            }));

        if (isProduction)
        {
            // Production auth-guard tests never touch storage; skip the startup network probe.
            builder.ConfigureTestServices(services =>
            {
                var init = services.FirstOrDefault(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(AzureStorageInitializer));
                if (init is not null) services.Remove(init);
            });
        }
        else
        {
            builder.ConfigureTestServices(services => services.AddPoWatchInMemoryTestStorage());
        }
    }
}
