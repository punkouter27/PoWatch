using PoWatch.Domain.Models;

namespace PoWatch.Application.Contracts;

/// <summary>One profile per user; background jobs walk them all.</summary>
public interface IProfileStore
{
    Task<UserProfile?> GetAsync(string userId, CancellationToken cancellationToken);

    Task UpsertAsync(UserProfile profile, CancellationToken cancellationToken);

    /// <summary>Every saved profile. Only users who changed a setting have one, so the set stays small.</summary>
    IAsyncEnumerable<UserProfile> ListAsync(CancellationToken cancellationToken);

    /// <summary>The user's Live panel arrangement; null until they change it.</summary>
    Task<LiveLayout?> GetLayoutAsync(string userId, CancellationToken cancellationToken);

    Task SaveLayoutAsync(string userId, LiveLayout layout, CancellationToken cancellationToken);
}
