using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PoWatch.Application.Features.Ingest;
using PoWatch.Application.Features.Recaps;
using PoWatch.Application.Features.Regulars;
using PoWatch.Application.Features.Sessions;
using PoWatch.Application.Features.Stats;
using PoWatch.Application.Features.Stories;

namespace PoWatch.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddPoWatchApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<SessionService>();
        services.AddScoped<IngestService>();
        services.AddScoped<StatsQueryService>();
        services.AddScoped<PersonProfileService>();
        services.AddScoped<PersonHistoryService>();
        services.AddScoped<RecapService>();
        services.AddScoped<StoryService>();

        return services;
    }
}
