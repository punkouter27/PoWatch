using Microsoft.Extensions.DependencyInjection;
using PoWatch.Application.Contracts;
using PoWatch.Infrastructure.Persistence;
using PoWatch.Infrastructure.Runtime;

namespace PoWatch.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPoWatchInfrastructure(this IServiceCollection services, bool useInMemoryStorage = false)
    {
        // Boot-time readiness snapshot: lets the app start and report unhealthy on a dependency failure
        // instead of aborting host construction with an opaque 500.30 (see AzureStorageInitializer).
        services.AddSingleton<StartupReadiness>();

        if (useInMemoryStorage)
        {
            services.AddSingleton<InMemoryStorageState>();
            services.AddSingleton<ISessionRepository, InMemorySessionRepository>();
            services.AddSingleton<ISensingLog, InMemorySensingLog>();
            services.AddSingleton<IIngestLedger, InMemoryIngestLedger>();
            services.AddSingleton<IRollupStore, InMemoryRollupStore>();
            services.AddSingleton<ISnapshotStore, InMemorySnapshotStore>();
            services.AddSingleton<IRegularStore, InMemoryRegularStore>();
            services.AddSingleton<IPersonProfileStore, InMemoryPersonProfileStore>();
            services.AddSingleton<IPersonDayStore, InMemoryPersonDayStore>();
            services.AddSingleton<IUserDataStore, InMemoryUserDataStore>();
            services.AddSingleton<IProfileStore, InMemoryProfileStore>();
            services.AddSingleton<IShareStore, InMemoryShareStore>();
            services.AddSingleton<IStoryStore, InMemoryStoryStore>();
            services.AddHostedService<InMemoryStorageInitializer>();
        }
        else
        {
            services.AddSingleton<AzureStorageClients>();

            services.AddSingleton<ISessionRepository, AzureSessionRepository>();
            services.AddSingleton<ISensingLog, AzureSensingLog>();
            services.AddSingleton<IIngestLedger, AzureIngestLedger>();
            services.AddSingleton<IRollupStore, AzureRollupStore>();
            services.AddSingleton<ISnapshotStore, AzureSnapshotStore>();
            services.AddSingleton<IRegularStore, AzureRegularStore>();
            services.AddSingleton<IPersonProfileStore, AzurePersonProfileStore>();
            services.AddSingleton<IPersonDayStore, AzurePersonDayStore>();
            services.AddSingleton<IUserDataStore, AzureUserDataStore>();
            services.AddSingleton<IProfileStore, AzureProfileStore>();
            services.AddSingleton<IShareStore, AzureShareStore>();
            services.AddSingleton<IStoryStore, AzureStoryStore>();

            // Runs once before the app accepts requests: creates the tables and containers.
            services.AddHostedService<AzureStorageInitializer>();
        }

        // One long-lived client for Open-Meteo; a stalled TCP connect is retried (see RetryingConnectHandler).
        services.AddSingleton<IWeatherSource>(sp => new OpenMeteoWeatherSource(
            new HttpClient(RetryingConnectHandler.Create()) { Timeout = TimeSpan.FromSeconds(15) },
            sp.GetRequiredService<Microsoft.Extensions.Caching.Hybrid.HybridCache>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenMeteoWeatherSource>>()));

        services.AddSingleton<LocalDiagnosticsProvider>();

        return services;
    }
}
