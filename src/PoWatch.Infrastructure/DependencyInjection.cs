using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoWatch.Application.Contracts;
using PoWatch.Infrastructure.Persistence;
using PoWatch.Infrastructure.Runtime;

namespace PoWatch.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPoWatchInfrastructure(this IServiceCollection services)
    {
        // Boot-time readiness snapshot: lets the app start and report unhealthy on a dependency failure
        // instead of aborting host construction with an opaque 500.30 (see AzureStorageInitializer).
        services.AddSingleton<StartupReadiness>();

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
        services.AddSingleton<IStoryStore, AzureStoryStore>();

        services.AddSingleton<AzureAiStore>();
        services.AddSingleton<IAiUsageStore>(sp => sp.GetRequiredService<AzureAiStore>());
        services.AddSingleton<IAiAnswerPruner>(sp => sp.GetRequiredService<AzureAiStore>());
        services.AddKeyedSingleton<IDistributedCache>(AiAnswers.CacheKey, (sp, _) => sp.GetRequiredService<AzureAiStore>());

        services.AddSingleton<IUserMediaStore, AzureUserMediaStore>();
        services.AddSingleton<ISpeechSynthesizer, AzureMedia>();

        // Runs once before the app accepts requests: creates the tables and containers.
        services.AddHostedService<AzureStorageInitializer>();

        services.AddSingleton<LocalDiagnosticsProvider>();

        return services;
    }
}
