using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Data;
using PoWatch.Application.Features.Postcards;
using PoWatch.Domain.Services;

namespace PoWatch.Api.Hosting;

/// <summary>
/// The server's chores, each a periodic pass over the saved profiles in a fresh scope:
/// retention every six hours, the weekly postcard every hour (it only mails what is due).
/// A failed pass is logged and the next one tries again.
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

/// <summary>Emails the weekly postcard to those who asked, on the Monday morning after each week, in their zone.</summary>
internal sealed class WeeklyPostcardJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<WeeklyPostcardJob> logger) : PeriodicJob(scopes, time, logger)
{
    private readonly TimeProvider _time = time;
    private readonly ILogger _logger = logger;

    protected override TimeSpan FirstRunAfter => TimeSpan.FromMinutes(5);

    protected override TimeSpan Every => TimeSpan.FromHours(1);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<IEmailSender>().Available) return;
        var profiles = services.GetRequiredService<IProfileStore>();
        var postcards = services.GetRequiredService<PostcardService>();

        await foreach (var profile in profiles.ListAsync(cancellationToken))
        {
            if (profile.PostcardEmail is not { } to) continue;
            var zone = LocalDay.FindZone(profile.TimeZoneId) ?? TimeZoneInfo.Utc;
            var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone);
            var lastWeek = PostcardService.WeekOf(DateOnly.FromDateTime(local.DateTime)).AddDays(-7);
            if ((local.DayOfWeek == DayOfWeek.Monday && local.Hour < 8) || profile.PostcardSentWeek >= lastWeek) continue;

            try
            {
                if (await postcards.SendAsync(profile.UserId, to, lastWeek, zone, cancellationToken))
                    await profiles.UpsertAsync(profile with { PostcardSentWeek = lastWeek }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One refused address must not hold back everyone listed after it.
                _logger.LogWarning(ex, "The weekly postcard failed for one user; the next pass tries again.");
            }
        }
    }
}

/// <summary>Deletes raw detail older than each user's retention window (Settings → Kept on the server).</summary>
internal sealed class RetentionJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<RetentionJob> logger) : PeriodicJob(scopes, time, logger)
{
    protected override TimeSpan FirstRunAfter => TimeSpan.FromMinutes(2);

    protected override TimeSpan Every => TimeSpan.FromHours(6);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<RetentionService>().PruneAllAsync(cancellationToken);
        var cutoff = services.GetRequiredService<TimeProvider>().GetUtcNow() - AiAnswers.KeepFor;
        await services.GetRequiredService<IAiAnswerPruner>().PruneAsync(cutoff, cancellationToken);
    }
}
