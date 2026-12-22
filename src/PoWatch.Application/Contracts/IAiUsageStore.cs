namespace PoWatch.Application.Contracts;

/// <summary>
/// What one model was asked on one UTC day. <see cref="Requests"/> counts everything the app asked for;
/// <see cref="Calls"/> only what reached the model, so the difference was answered from the saved answers.
/// </summary>
public sealed record AiUsage(DateOnly Day, string Model, long Requests, long Calls, long InputTokens, long OutputTokens);

public interface IAiUsageStore
{
    /// <summary>Adds <paramref name="delta"/> onto the row for its day and model.</summary>
    Task AddAsync(AiUsage delta, CancellationToken cancellationToken);

    /// <summary>Every row on or after <paramref name="from"/>.</summary>
    Task<IReadOnlyList<AiUsage>> ListAsync(DateOnly from, CancellationToken cancellationToken);
}

/// <summary>Saved model answers, so the same facts are never paid for twice, even after a restart.</summary>
public static class AiAnswers
{
    /// <summary>The key the persistent <c>IDistributedCache</c> is registered under.</summary>
    public const string CacheKey = "ai-answers";

    /// <summary>Answers older than this are pruned.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);
}

/// <summary>Removes saved answers older than a cut-off.</summary>
public interface IAiAnswerPruner
{
    Task PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken);
}
