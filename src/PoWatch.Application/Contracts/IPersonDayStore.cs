using PoWatch.Domain.Models;

namespace PoWatch.Application.Contracts;

/// <summary>Per-person daily history (presence, readings, activity, company) per user (Azure Table Storage).</summary>
public interface IPersonDayStore
{
    /// <summary>One person's days from <paramref name="from"/> on, oldest first.</summary>
    Task<IReadOnlyList<PersonDay>> ListAsync(string userId, string personId, DateOnly from, CancellationToken cancellationToken);

    Task<PersonDay?> GetAsync(string userId, string personId, DateOnly day, CancellationToken cancellationToken);
    Task UpsertAsync(PersonDay day, CancellationToken cancellationToken);

    /// <summary>Deletes every day kept for one person.</summary>
    Task DeletePersonAsync(string userId, string personId, CancellationToken cancellationToken);
}
