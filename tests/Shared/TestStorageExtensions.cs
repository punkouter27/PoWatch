using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PoWatch.Api.Hosting;
using PoWatch.Application.Contracts;
using PoWatch.Infrastructure.Persistence;

namespace PoWatch.Tests.Shared;

/// <summary>
/// Test-only in-memory storage wiring for Integration, E2EAPI, and E2EUI hosts.
/// Replaces Azure Table/Blob stores, startup initializer, and storage health check so production
/// assemblies never ship in-memory persistence.
/// </summary>
internal static class TestStorageExtensions
{
    public static IServiceCollection AddPoWatchInMemoryTestStorage(this IServiceCollection services)
    {
        // Remove AzureStorageInitializer so tests never touch real Azure Storage.
        var azureInit = services.FirstOrDefault(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(AzureStorageInitializer));
        if (azureInit is not null) services.Remove(azureInit);

        services.RemoveAll<AzureStorageClients>();

        services.AddSingleton<InMemoryStorageState>();
        services.Replace(ServiceDescriptor.Singleton<ISessionRepository, InMemorySessionRepository>());
        services.Replace(ServiceDescriptor.Singleton<ISensingLog, InMemorySensingLog>());
        services.Replace(ServiceDescriptor.Singleton<IIngestLedger, InMemoryIngestLedger>());
        services.Replace(ServiceDescriptor.Singleton<IRollupStore, InMemoryRollupStore>());
        services.Replace(ServiceDescriptor.Singleton<ISnapshotStore, InMemorySnapshotStore>());
        services.Replace(ServiceDescriptor.Singleton<IRegularStore, InMemoryRegularStore>());
        services.Replace(ServiceDescriptor.Singleton<IPersonProfileStore, InMemoryPersonProfileStore>());
        services.Replace(ServiceDescriptor.Singleton<IPersonDayStore, InMemoryPersonDayStore>());
        services.Replace(ServiceDescriptor.Singleton<IUserDataStore, InMemoryUserDataStore>());
        services.Replace(ServiceDescriptor.Singleton<IProfileStore, InMemoryProfileStore>());
        services.Replace(ServiceDescriptor.Singleton<IStoryStore, InMemoryStoryStore>());
        services.Replace(ServiceDescriptor.Singleton<IUserMediaStore, InMemoryUserMediaStore>());
        services.AddSingleton<InMemoryAiStore>();
        services.Replace(ServiceDescriptor.Singleton<IAiUsageStore>(sp => sp.GetRequiredService<InMemoryAiStore>()));
        services.Replace(ServiceDescriptor.Singleton<IAiAnswerPruner>(sp => sp.GetRequiredService<InMemoryAiStore>()));
        services.RemoveAllKeyed<IDistributedCache>(AiAnswers.CacheKey);
        services.AddKeyedSingleton<IDistributedCache>(AiAnswers.CacheKey, (_, _) =>
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));

        services.AddSingleton<InMemoryBlobHost>();
        services.AddSingleton<IInMemoryBlobUriProvider>(sp => sp.GetRequiredService<InMemoryBlobHost>());
        services.AddHostedService(sp => sp.GetRequiredService<InMemoryBlobHost>());
        services.AddHostedService<InMemoryStorageInitializer>();

        services.Configure<HealthCheckServiceOptions>(opts =>
        {
            var existing = opts.Registrations.FirstOrDefault(r => r.Name == "azure-storage");
            if (existing is not null) opts.Registrations.Remove(existing);
            opts.Registrations.Add(new HealthCheckRegistration(
                "azure-storage",
                _ => new InMemoryStorageHealthCheck(),
                failureStatus: null,
                tags: null,
                timeout: TimeSpan.FromSeconds(5)));
        });

        return services;
    }

    private sealed class InMemoryStorageHealthCheck : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(HealthCheckResult.Healthy("In-memory test storage ready."));
    }
}
