using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;
using PoWatch.Domain.Models;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>One row per user (partition = user key, row = "profile").</summary>
public sealed class AzureProfileStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IProfileStore
{
    private const string Row = "profile";
    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.ProfilesTable);

    public async Task<UserProfile?> GetAsync(string userId, CancellationToken cancellationToken)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(StatsEntityMapper.UserKey(userId), Row, cancellationToken: cancellationToken);
        return response.HasValue ? ToProfile(response.Value!) : null;
    }

    public async Task UpsertAsync(UserProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var entity = new TableEntity(StatsEntityMapper.UserKey(profile.UserId), Row)
        {
            ["UserId"] = profile.UserId,
            ["TimeZoneId"] = profile.TimeZoneId,
            ["RetentionDays"] = profile.RetentionDays,
            ["PostcardEmail"] = profile.PostcardEmail,
            ["PostcardSentWeek"] = profile.PostcardSentWeek?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async IAsyncEnumerable<UserProfile> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.RowKey == Row, cancellationToken: cancellationToken))
            yield return ToProfile(entity);
    }

    private static UserProfile ToProfile(TableEntity e) => new()
    {
        UserId = e.GetString("UserId") ?? string.Empty,
        TimeZoneId = e.GetString("TimeZoneId"),
        RetentionDays = e.GetInt32("RetentionDays"),
        PostcardEmail = e.GetString("PostcardEmail"),
        PostcardSentWeek = DateOnly.TryParseExact(e.GetString("PostcardSentWeek"), "yyyy-MM-dd", out var week) ? week : null,
    };
}
