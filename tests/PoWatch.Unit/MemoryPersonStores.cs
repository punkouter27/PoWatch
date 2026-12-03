using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;

namespace PoWatch.Unit;

/// <summary>In-memory person profiles for service tests.</summary>
internal sealed class MemoryPersonStore : IPersonProfileStore
{
    private readonly Dictionary<string, PersonProfile> _rows = [];

    public Task<IReadOnlyList<PersonProfile>> ListAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PersonProfile>>([.. _rows.Values.Where(p => p.UserId == userId)]);

    public Task<PersonProfile?> GetAsync(string userId, string personId, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.TryGetValue(personId, out var p) && p.UserId == userId ? p : null);

    public Task UpsertAsync(PersonProfile profile, CancellationToken cancellationToken)
    {
        _rows[profile.Id] = profile;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        _rows.Remove(personId);
        return Task.CompletedTask;
    }
}

/// <summary>In-memory person days for service tests.</summary>
internal sealed class MemoryPersonDayStore : IPersonDayStore
{
    private readonly Dictionary<(string User, string Person, DateOnly Day), PersonDay> _rows = [];

    public IReadOnlyCollection<PersonDay> All => _rows.Values;

    public Task<IReadOnlyList<PersonDay>> ListAsync(string userId, string personId, DateOnly from, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PersonDay>>([.. _rows.Values.Where(d => d.UserId == userId && d.PersonId == personId && d.Day >= from).OrderBy(d => d.Day)]);

    public Task<PersonDay?> GetAsync(string userId, string personId, DateOnly day, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.GetValueOrDefault((userId, personId, day)));

    public Task UpsertAsync(PersonDay day, CancellationToken cancellationToken)
    {
        _rows[(day.UserId, day.PersonId, day.Day)] = day;
        return Task.CompletedTask;
    }

    public Task DeletePersonAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        foreach (var key in _rows.Keys.Where(k => k.User == userId && k.Person == personId).ToList()) _rows.Remove(key);
        return Task.CompletedTask;
    }
}
