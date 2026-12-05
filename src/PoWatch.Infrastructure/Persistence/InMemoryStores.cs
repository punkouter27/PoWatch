using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Infrastructure.Runtime;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>Supplies the local loopback base URI for test-only in-memory blob uploads/reads.</summary>
public interface IInMemoryBlobUriProvider
{
    Uri BaseUri { get; }
}

/// <summary>
/// Shared in-memory backing store used exclusively in the <c>Test</c> environment so automated
/// Integration and E2E suites run deterministically without Docker or external storage.
/// </summary>
public sealed class InMemoryStorageState
{
    public ConcurrentDictionary<(string UserId, Guid SessionId), Session> Sessions { get; } = new();
    public ConcurrentDictionary<(string UserId, DateOnly Day, string RowKey), Tick> Ticks { get; } = new();
    public ConcurrentDictionary<(string UserId, DateOnly Day, string RowKey), SceneEvent> Events { get; } = new();
    public ConcurrentDictionary<(string UserId, Guid BatchKey), DateTimeOffset> Ledger { get; } = new();
    public ConcurrentDictionary<(string UserId, RollupGrain Grain, DateTimeOffset BucketStartUtc), Rollup> Rollups { get; } = new();
    public ConcurrentDictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<(string UserId, string RegularId), Regular> Regulars { get; } = new();
    public ConcurrentDictionary<(string UserId, string PersonId), PersonProfile> PersonProfiles { get; } = new();
    public ConcurrentDictionary<(string UserId, string PersonId, DateOnly Day), PersonDay> PersonDays { get; } = new();
    public ConcurrentDictionary<string, UserProfile> Profiles { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, LiveLayout> Layouts { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, RecapShare> Shares { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<(string UserId, Guid SessionId, int Index), StoryChapter> Chapters { get; } = new();
    public ConcurrentDictionary<(string UserId, Guid SessionId), SessionStory> Stories { get; } = new();
    public Lock RollupLock { get; } = new();
    public Lock SessionLock { get; } = new();
}

/// <summary>Marks storage ready immediately when the Test host uses in-memory stores.</summary>
public sealed class InMemoryStorageInitializer(StartupReadiness readiness) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        readiness.MarkStorageReady("In-memory test storage ready.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class InMemorySessionRepository(InMemoryStorageState state) : ISessionRepository
{
    public Task UpsertAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        state.Sessions[(session.UserId, session.Id)] = session;
        return Task.CompletedTask;
    }

    public Task<Session?> GetAsync(string userId, Guid sessionId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Sessions.TryGetValue((userId, sessionId), out var session) ? session : null);

    public Task<IReadOnlyList<Session>> ListAsync(string userId, int take, CancellationToken cancellationToken)
    {
        IReadOnlyList<Session> list = [.. state.Sessions
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal))
            .Select(kv => kv.Value)
            .OrderByDescending(s => s.StartedUtc)
            .Take(take)];
        return Task.FromResult(list);
    }

    public Task TouchAsync(string userId, Guid sessionId, DateTimeOffset atUtc, CancellationToken cancellationToken)
    {
        lock (state.SessionLock)
        {
            if (!state.Sessions.TryGetValue((userId, sessionId), out var session) || session.EndedUtc is not null)
                return Task.CompletedTask;
            if (atUtc > session.LastActivityUtc)
                state.Sessions[(userId, sessionId)] = session with { LastActivityUtc = atUtc };
        }
        return Task.CompletedTask;
    }

    public Task<bool> StopIfStaleAsync(string userId, Guid sessionId, DateTimeOffset cutoffUtc, CancellationToken cancellationToken)
    {
        lock (state.SessionLock)
        {
            if (!state.Sessions.TryGetValue((userId, sessionId), out var session) || session.EndedUtc is not null)
                return Task.FromResult(false);
            var lastActivity = session.LastActivityUtc;
            if (lastActivity >= cutoffUtc)
                return Task.FromResult(false);
            var endedAt = lastActivity < session.StartedUtc ? session.StartedUtc : lastActivity;
            state.Sessions[(userId, sessionId)] = session with { EndedUtc = endedAt };
            return Task.FromResult(true);
        }
    }
}

public sealed class InMemorySensingLog(InMemoryStorageState state) : ISensingLog
{
    public Task AppendAsync(string userId, DateOnly localDay, IReadOnlyList<Tick> ticks, IReadOnlyList<SceneEvent> events, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticks);
        ArgumentNullException.ThrowIfNull(events);
        foreach (var tick in ticks)
            state.Ticks[(userId, localDay, SensingKeys.TickRowKey(tick))] = tick;
        foreach (var sceneEvent in events)
        {
            var rowKey = $"{StatsEntityMapper.Ticks(sceneEvent.AtUtc)}-{sceneEvent.StableId():N}";
            state.Events[(userId, localDay, rowKey)] = sceneEvent;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Tick>> GetTicksAsync(string userId, DateOnly localDay, CancellationToken cancellationToken)
    {
        IReadOnlyList<Tick> list = [.. state.Ticks
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal) && kv.Key.Day == localDay)
            .Select(kv => kv.Value)
            .OrderBy(t => t.StartUtc)];
        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<SceneEvent>> GetEventsAsync(string userId, DateOnly localDay, CancellationToken cancellationToken)
    {
        IReadOnlyList<SceneEvent> list = [.. state.Events
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal) && kv.Key.Day == localDay)
            .Select(kv => kv.Value)
            .OrderBy(e => e.AtUtc)];
        return Task.FromResult(list);
    }

    public Task<int> PruneBeforeAsync(string userId, DateOnly firstKeptDay, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var key in state.Ticks.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal) && k.Day < firstKeptDay).ToList())
        {
            if (state.Ticks.TryRemove(key, out _)) removed++;
        }
        foreach (var key in state.Events.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal) && k.Day < firstKeptDay).ToList())
        {
            if (state.Events.TryRemove(key, out _)) removed++;
        }
        return Task.FromResult(removed);
    }
}

public sealed class InMemoryIngestLedger(InMemoryStorageState state) : IIngestLedger
{
    public Task<bool> TryClaimAsync(string userId, Guid batchKey, CancellationToken cancellationToken) =>
        Task.FromResult(state.Ledger.TryAdd((userId, batchKey), DateTimeOffset.UtcNow));

    public Task<int> PruneBeforeAsync(string userId, DateTimeOffset beforeUtc, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var kv in state.Ledger.Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal) && kv.Value < beforeUtc).ToList())
        {
            if (state.Ledger.TryRemove(kv.Key, out _)) removed++;
        }
        return Task.FromResult(removed);
    }
}

public sealed class InMemoryRollupStore(InMemoryStorageState state) : IRollupStore
{
    public Task MergeAsync(string userId, RollupGrain grain, DateTimeOffset bucketStartUtc, Rollup delta, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delta);
        var key = (userId, grain, bucketStartUtc);
        lock (state.RollupLock)
        {
            var current = state.Rollups.TryGetValue(key, out var existing) ? existing : Rollup.Empty;
            state.Rollups[key] = Rollup.Merge(current, delta) with { BucketStartUtc = bucketStartUtc };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Rollup>> GetRangeAsync(string userId, RollupGrain grain, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        IReadOnlyList<Rollup> list = [.. state.Rollups
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal)
                && kv.Key.Grain == grain
                && kv.Key.BucketStartUtc >= fromUtc
                && kv.Key.BucketStartUtc < toUtc)
            .OrderBy(kv => kv.Key.BucketStartUtc)
            .Select(kv => kv.Value)];
        return Task.FromResult(list);
    }

    public Task<Rollup> GetAllTimeAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Rollups.TryGetValue((userId, RollupGrain.AllTime, DateTimeOffset.UnixEpoch), out var existing) ? existing : Rollup.Empty);
}

public sealed class InMemorySnapshotStore(InMemoryStorageState state, IInMemoryBlobUriProvider? uriProvider = null) : ISnapshotStore
{
    private Uri BaseUri => uriProvider?.BaseUri ?? new Uri("http://127.0.0.1/");

    public Task<SnapshotUpload?> CreateUploadAsync(string userId, DateOnly localDay, CancellationToken cancellationToken)
    {
        var prefix = $"{AzureSnapshotStore.Prefix(userId)}{localDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}/";
        var count = state.Blobs.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
        if (count >= ISnapshotStore.DailyCap)
            return Task.FromResult<SnapshotUpload?>(null);

        var path = $"{prefix}{Guid.NewGuid():N}.jpg";
        var url = new Uri(BaseUri, path);
        return Task.FromResult<SnapshotUpload?>(new SnapshotUpload(path, url));
    }

    public Task<Uri?> CreateReadUrlAsync(string userId, string path, CancellationToken cancellationToken) =>
        Task.FromResult(AzureSnapshotStore.IsOwnedBy(userId, path) ? new Uri(BaseUri, path) : null);

    public Task<int> PruneBeforeAsync(string userId, DateOnly firstKeptDay, CancellationToken cancellationToken)
    {
        var prefix = AzureSnapshotStore.Prefix(userId);
        var bound = firstKeptDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var removed = 0;
        foreach (var key in state.Blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            var day = key.AsSpan(prefix.Length);
            if (day.Length < 8 || day[..8].CompareTo(bound, StringComparison.Ordinal) >= 0) continue;
            if (state.Blobs.TryRemove(key, out _)) removed++;
        }
        return Task.FromResult(removed);
    }
}

public sealed class InMemoryRegularStore(InMemoryStorageState state) : IRegularStore
{
    public Task<IReadOnlyList<Regular>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<Regular> list = [.. state.Regulars
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal))
            .Select(kv => kv.Value)];
        return Task.FromResult(list);
    }

    public Task<Regular?> GetAsync(string userId, string regularId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Regulars.TryGetValue((userId, regularId), out var regular) ? regular : null);

    public Task UpsertAsync(Regular regular, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(regular);
        state.Regulars[(regular.UserId, regular.Id)] = regular;
        return Task.CompletedTask;
    }
}

public sealed class InMemoryPersonProfileStore(InMemoryStorageState state) : IPersonProfileStore
{
    public Task<IReadOnlyList<PersonProfile>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<PersonProfile> list = [.. state.PersonProfiles
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal))
            .Select(kv => kv.Value)];
        return Task.FromResult(list);
    }

    public Task<PersonProfile?> GetAsync(string userId, string personId, CancellationToken cancellationToken) =>
        Task.FromResult(state.PersonProfiles.TryGetValue((userId, personId), out var profile) ? profile : null);

    public Task UpsertAsync(PersonProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        state.PersonProfiles[(profile.UserId, profile.Id)] = profile;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        state.PersonProfiles.TryRemove((userId, personId), out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryPersonDayStore(InMemoryStorageState state) : IPersonDayStore
{
    public Task<IReadOnlyList<PersonDay>> ListAsync(string userId, string personId, DateOnly from, CancellationToken cancellationToken)
    {
        IReadOnlyList<PersonDay> list = [.. state.PersonDays
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal)
                && string.Equals(kv.Key.PersonId, personId, StringComparison.Ordinal)
                && kv.Key.Day >= from)
            .OrderBy(kv => kv.Key.Day)
            .Select(kv => kv.Value)];
        return Task.FromResult(list);
    }

    public Task<PersonDay?> GetAsync(string userId, string personId, DateOnly day, CancellationToken cancellationToken) =>
        Task.FromResult(state.PersonDays.TryGetValue((userId, personId, day), out var value) ? value : null);

    public Task UpsertAsync(PersonDay day, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(day);
        state.PersonDays[(day.UserId, day.PersonId, day.Day)] = day;
        return Task.CompletedTask;
    }

    public Task DeletePersonAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        foreach (var key in state.PersonDays.Keys
            .Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)
                && string.Equals(k.PersonId, personId, StringComparison.Ordinal))
            .ToList())
        {
            state.PersonDays.TryRemove(key, out _);
        }
        return Task.CompletedTask;
    }
}

public sealed class InMemoryProfileStore(InMemoryStorageState state) : IProfileStore
{
    public Task<UserProfile?> GetAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Profiles.TryGetValue(userId, out var profile) ? profile : null);

    public Task UpsertAsync(UserProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        state.Profiles[profile.UserId] = profile;
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<UserProfile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var profile in state.Profiles.Values.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return profile;
        }
        await Task.CompletedTask;
    }

    public Task<LiveLayout?> GetLayoutAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Layouts.TryGetValue(userId, out var layout) ? layout : null);

    public Task SaveLayoutAsync(string userId, LiveLayout layout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layout);
        state.Layouts[userId] = layout;
        return Task.CompletedTask;
    }
}

public sealed class InMemoryShareStore(InMemoryStorageState state) : IShareStore
{
    public Task AddAsync(RecapShare share, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(share);
        state.Shares[share.Token] = share;
        return Task.CompletedTask;
    }

    public Task<RecapShare?> GetAsync(string token, CancellationToken cancellationToken) =>
        Task.FromResult(state.Shares.TryGetValue(token, out var share) ? share : null);

    public Task<IReadOnlyList<RecapShare>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<RecapShare> list = [.. state.Shares.Values.Where(s => string.Equals(s.UserId, userId, StringComparison.Ordinal))];
        return Task.FromResult(list);
    }

    public Task<bool> DeleteAsync(string userId, string token, CancellationToken cancellationToken)
    {
        if (!state.Shares.TryGetValue(token, out var share) || !string.Equals(share.UserId, userId, StringComparison.Ordinal))
            return Task.FromResult(false);
        return Task.FromResult(state.Shares.TryRemove(token, out _));
    }
}

public sealed class InMemoryStoryStore(InMemoryStorageState state) : IStoryStore
{
    public Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        IReadOnlyList<StoryChapter> list = [.. state.Chapters
            .Where(kv => string.Equals(kv.Key.UserId, userId, StringComparison.Ordinal) && kv.Key.SessionId == sessionId)
            .OrderBy(kv => kv.Key.Index)
            .Select(kv => kv.Value)];
        return Task.FromResult(list);
    }

    public Task UpsertChapterAsync(string userId, StoryChapter chapter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        state.Chapters[(userId, chapter.SessionId, chapter.Index)] = chapter;
        return Task.CompletedTask;
    }

    public Task<SessionStory?> GetStoryAsync(string userId, Guid sessionId, CancellationToken cancellationToken) =>
        Task.FromResult(state.Stories.TryGetValue((userId, sessionId), out var story) ? story : null);

    public Task UpsertStoryAsync(string userId, SessionStory story, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(story);
        state.Stories[(userId, story.SessionId)] = story;
        return Task.CompletedTask;
    }
}

public sealed class InMemoryUserDataStore(InMemoryStorageState state) : IUserDataStore
{
    public Task PurgeAsync(string userId, CancellationToken cancellationToken)
    {
        foreach (var key in state.Sessions.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Sessions.TryRemove(key, out _);
        foreach (var key in state.Ticks.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Ticks.TryRemove(key, out _);
        foreach (var key in state.Events.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Events.TryRemove(key, out _);
        foreach (var key in state.Ledger.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Ledger.TryRemove(key, out _);
        foreach (var key in state.Rollups.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Rollups.TryRemove(key, out _);
        foreach (var key in state.Regulars.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Regulars.TryRemove(key, out _);
        foreach (var key in state.PersonProfiles.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.PersonProfiles.TryRemove(key, out _);
        foreach (var key in state.PersonDays.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.PersonDays.TryRemove(key, out _);
        state.Profiles.TryRemove(userId, out _);
        state.Layouts.TryRemove(userId, out _);
        foreach (var kv in state.Shares.Where(kv => string.Equals(kv.Value.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Shares.TryRemove(kv.Key, out _);
        foreach (var key in state.Chapters.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Chapters.TryRemove(key, out _);
        foreach (var key in state.Stories.Keys.Where(k => string.Equals(k.UserId, userId, StringComparison.Ordinal)).ToList())
            state.Stories.TryRemove(key, out _);

        var prefix = AzureSnapshotStore.Prefix(userId);
        foreach (var key in state.Blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            state.Blobs.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
