using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;

namespace PoWatch.Application.Features.Sessions;

/// <summary>Starts, stops and lists a user's observation sessions. Start and stop are both safe to retry.</summary>
public sealed class SessionService(ISessionRepository sessions, TimeProvider time)
{
    public const int MaxListed = 100;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <exception cref="ArgumentException">The time zone is not a known IANA or Windows zone.</exception>
    public async Task<Session> StartAsync(string userId, string timeZoneId, Guid? sessionId, CancellationToken cancellationToken)
    {
        await ExpireStaleAsync(userId, cancellationToken);
        if (sessionId is { } id && await sessions.GetAsync(userId, id, cancellationToken) is { } existing)
            return existing;

        var session = Session.Start(sessionId ?? Guid.NewGuid(), userId, time.GetUtcNow(), timeZoneId);
        await sessions.UpsertAsync(session, cancellationToken);
        return session;
    }

    /// <summary>Stops the session; a session that already stopped keeps its first end time. Null when not found.</summary>
    public async Task<Session?> StopAsync(string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(userId, sessionId, cancellationToken);
        if (session is null || !session.IsRunning)
            return session;

        var stopped = session.Stop(Max(time.GetUtcNow(), session.StartedUtc));
        await sessions.UpsertAsync(stopped, cancellationToken);
        return stopped;
    }

    /// <summary>Saves the session's captured aggregate summary JSON. Null when the session is not found.</summary>
    public async Task<Session?> SaveSummaryAsync(string userId, Guid sessionId, string summaryJson, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(userId, sessionId, cancellationToken);
        if (session is null) return null;
        var updated = session.WithSummary(summaryJson);
        await sessions.UpsertAsync(updated, cancellationToken);
        return updated;
    }

    public async Task<Session?> GetAsync(string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(userId, sessionId, cancellationToken);
        if (session is not { IsRunning: true }) return session;
        var cutoff = time.GetUtcNow() - StaleAfter;
        if (session.LastActivityUtc >= cutoff) return session;
        await sessions.StopIfStaleAsync(userId, sessionId, cutoff, cancellationToken);
        return await sessions.GetAsync(userId, sessionId, cancellationToken);
    }

    public async Task<IReadOnlyList<Session>> ListAsync(string userId, int take, CancellationToken cancellationToken)
    {
        var all = await ExpireStaleAsync(userId, cancellationToken);
        var limit = Math.Clamp(take, 1, MaxListed);
        return all.Count <= limit ? all : all.Take(limit).ToList();
    }

    /// <summary>Every session that overlaps [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), oldest first, however long ago.</summary>
    public async Task<IReadOnlyList<Session>> ListBetweenAsync(string userId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        var all = await ExpireStaleAsync(userId, cancellationToken);
        var now = time.GetUtcNow();
        return all
            .Where(s => s.StartedUtc < toUtc && (s.EndedUtc ?? now) >= fromUtc)
            .OrderBy(s => s.StartedUtc)
            .ToList();
    }

    public DateTimeOffset Now => time.GetUtcNow();

    private async Task<IReadOnlyList<Session>> ExpireStaleAsync(string userId, CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - StaleAfter;
        var sessionsForUser = await sessions.ListAsync(userId, int.MaxValue, cancellationToken);
        List<Session>? updated = null;
        for (var i = 0; i < sessionsForUser.Count; i++)
        {
            var session = sessionsForUser[i];
            if (!session.IsRunning || session.LastActivityUtc >= cutoff) continue;
            await sessions.StopIfStaleAsync(userId, session.Id, cutoff, cancellationToken);
            updated ??= [.. sessionsForUser];
            updated[i] = session.Stop(Max(session.LastActivityUtc, session.StartedUtc));
        }
        return updated ?? sessionsForUser;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
