using PoWatch.Application.Contracts;

namespace PoWatch.Api.Hosting;

/// <summary>
/// A periodic background pass in a fresh scope. A failed pass is logged and the next one tries again.
/// </summary>
internal abstract class PeriodicJob(IServiceScopeFactory scopes, TimeProvider time, ILogger logger) : BackgroundService
{
    protected abstract TimeSpan FirstRunAfter { get; }

    protected abstract TimeSpan Every { get; }

    protected abstract Task RunAsync(IServiceProvider services, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Out of the way of startup: storage is still being created and the first requests are landing.
            await Task.Delay(FirstRunAfter, time, stoppingToken);
            using var timer = new PeriodicTimer(Every, time);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await RunAsync(scope.ServiceProvider, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "{Job} pass failed; the next one tries again.", GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}

/// <summary>Prunes expired cached AI answers every six hours.</summary>
internal sealed class AiAnswerPruneJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<AiAnswerPruneJob> logger) : PeriodicJob(scopes, time, logger)
{
    protected override TimeSpan FirstRunAfter => TimeSpan.FromMinutes(2);

    protected override TimeSpan Every => TimeSpan.FromHours(6);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var cutoff = services.GetRequiredService<TimeProvider>().GetUtcNow() - AiAnswers.KeepFor;
        await services.GetRequiredService<IAiAnswerPruner>().PruneAsync(cutoff, cancellationToken);
    }
}
