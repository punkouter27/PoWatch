using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;
using PoWatch.Domain.Models;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>Regulars partitioned by user, one row per regular; the signature is packed as float bytes.</summary>
public sealed class AzureRegularStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IRegularStore
{
    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.RegularsTable);

    public async Task<IReadOnlyList<Regular>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var partition = StatsEntityMapper.UserKey(userId);
        var regulars = new List<Regular>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == partition, cancellationToken: cancellationToken))
            regulars.Add(ToRegular(entity));
        return regulars;
    }

    public async Task<Regular?> GetAsync(string userId, string regularId, CancellationToken cancellationToken)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(StatsEntityMapper.UserKey(userId), regularId, cancellationToken: cancellationToken);
        return response.HasValue ? ToRegular(response.Value!) : null;
    }

    public async Task UpsertAsync(Regular regular, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(regular);
        var entity = new TableEntity(StatsEntityMapper.UserKey(regular.UserId), regular.Id)
        {
            ["UserId"] = regular.UserId,
            ["Class"] = regular.Class,
            ["Number"] = regular.Number,
            ["Signature"] = StatsEntityMapper.Pack(regular.Signature.ToArray()),
            ["Sightings"] = regular.Sightings,
            ["FirstSeenUtc"] = regular.FirstSeenUtc,
            ["LastSeenUtc"] = regular.LastSeenUtc,
            ["Visits"] = regular.Visits,
            ["DwellSeconds"] = regular.DwellSeconds
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    private static Regular ToRegular(TableEntity e) => new()
    {
        Id = e.RowKey,
        UserId = e.GetString("UserId"),
        Class = e.GetString("Class"),
        Number = e.GetInt32("Number") ?? 0,
        Signature = StatsEntityMapper.Unpack(e.GetBinary("Signature")),
        Sightings = e.GetInt32("Sightings") ?? 0,
        FirstSeenUtc = e.GetDateTimeOffset("FirstSeenUtc")!.Value,
        LastSeenUtc = e.GetDateTimeOffset("LastSeenUtc")!.Value,
        Visits = e.GetInt64("Visits") ?? 0,
        DwellSeconds = e.GetDouble("DwellSeconds") ?? 0
    };
}

/// <summary>
/// Face-matched anonymous person profiles stored in RegularsTable under partition "{UserKey}|face"
/// so Delete My Data automatically purges them with zero extra Azure tables.
/// </summary>
public sealed class AzurePersonProfileStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IPersonProfileStore
{
    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.RegularsTable);

    private static string Partition(string userId) => $"{StatsEntityMapper.UserKey(userId)}|face";

    public async Task<IReadOnlyList<PersonProfile>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var partition = Partition(userId);
        var list = new List<PersonProfile>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == partition, cancellationToken: cancellationToken))
            list.Add(ToProfile(entity));
        return list;
    }

    public async Task<PersonProfile?> GetAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(Partition(userId), personId, cancellationToken: cancellationToken);
        return response.HasValue ? ToProfile(response.Value!) : null;
    }

    public async Task UpsertAsync(PersonProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var entity = new TableEntity(Partition(profile.UserId), profile.Id)
        {
            ["UserId"] = profile.UserId,
            ["Number"] = profile.Number,
            ["Descriptor"] = StatsEntityMapper.Pack(profile.Descriptor),
            ["DescriptorCount"] = profile.DescriptorCount,
            ["Exemplars"] = StatsEntityMapper.Pack([.. profile.Exemplars.SelectMany(e => e)]),
            ["Confirmations"] = profile.Confirmations,
            ["SessionsSeen"] = profile.SessionsSeen,
            ["LastSessionId"] = profile.LastSessionId,
            ["FirstSeenUtc"] = profile.FirstSeenUtc,
            ["LastSeenUtc"] = profile.LastSeenUtc,
            ["StatsJson"] = StatsEntityMapper.ToJson(profile.Stats),
            ["SeenWith"] = string.Join(',', profile.SeenWith)
        };
        if (!string.IsNullOrWhiteSpace(profile.CustomName)) entity["CustomName"] = profile.CustomName.Trim();
        if (!string.IsNullOrWhiteSpace(profile.ThumbnailDataUrl)) entity["ThumbnailDataUrl"] = profile.ThumbnailDataUrl;
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task DeleteAsync(string userId, string personId, CancellationToken cancellationToken) =>
        await _table.DeleteEntityAsync(Partition(userId), personId, cancellationToken: cancellationToken);

    private static PersonProfile ToProfile(TableEntity e) => new()
    {
        Id = e.RowKey,
        UserId = e.GetString("UserId"),
        Number = e.GetInt32("Number") ?? 1,
        CustomName = e.GetString("CustomName"),
        ThumbnailDataUrl = e.GetString("ThumbnailDataUrl"),
        Descriptor = StatsEntityMapper.Unpack(e.GetBinary("Descriptor")),
        DescriptorCount = e.GetInt32("DescriptorCount") ?? 1,
        Exemplars = SplitExemplars(StatsEntityMapper.Unpack(e.GetBinary("Exemplars")), e.GetBinary("Descriptor")?.Length / sizeof(float) ?? 0),
        Confirmations = e.GetInt32("Confirmations") ?? 0,
        SessionsSeen = e.GetInt32("SessionsSeen") ?? 1,
        LastSessionId = e.GetGuid("LastSessionId") ?? Guid.Empty,
        FirstSeenUtc = e.GetDateTimeOffset("FirstSeenUtc") ?? DateTimeOffset.UtcNow,
        LastSeenUtc = e.GetDateTimeOffset("LastSeenUtc") ?? DateTimeOffset.UtcNow,
        Stats = StatsEntityMapper.Json<PersonProfileStats>(e, "StatsJson") ?? new PersonProfileStats(),
        SeenWith = e.GetString("SeenWith") is { Length: > 0 } seen ? seen.Split(',', StringSplitOptions.RemoveEmptyEntries) : []
    };

    /// <summary>Cuts the packed looks back into descriptors of the profile's own length.</summary>
    private static List<float[]> SplitExemplars(float[] packed, int length) =>
        length <= 0 || packed.Length % length != 0 ? [] : [.. packed.Chunk(length)];
}

/// <summary>
/// Per-person days stored in RegularsTable under partition "{UserKey}|pday", row "{personId}|yyyyMMdd", so one
/// person's days are a row-key range and Delete My Data purges them with the rest of the user's partitions.
/// </summary>
public sealed class AzurePersonDayStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IPersonDayStore
{
    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.RegularsTable);

    private static string Partition(string userId) => $"{StatsEntityMapper.UserKey(userId)}|pday";

    private static string Row(string personId, DateOnly day) =>
        $"{personId}|{day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}";

    public async Task<IReadOnlyList<PersonDay>> ListAsync(string userId, string personId, DateOnly from, CancellationToken cancellationToken)
    {
        // '}' sorts after '|', so "{personId}}" bounds every row of this person and no other.
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {Partition(userId)} and RowKey ge {Row(personId, from)} and RowKey lt {personId + "}"}");
        var list = new List<PersonDay>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: cancellationToken))
            list.Add(ToDay(entity));
        return [.. list.OrderBy(d => d.Day)];
    }

    public async Task<PersonDay?> GetAsync(string userId, string personId, DateOnly day, CancellationToken cancellationToken)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(Partition(userId), Row(personId, day), cancellationToken: cancellationToken);
        return response.HasValue ? ToDay(response.Value!) : null;
    }

    public async Task UpsertAsync(PersonDay day, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(day);
        var entity = new TableEntity(Partition(day.UserId), Row(day.PersonId, day.Day))
        {
            ["UserId"] = day.UserId,
            ["PersonId"] = day.PersonId,
            ["Day"] = day.Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["PresentSeconds"] = day.PresentSeconds,
            ["HourSeconds"] = StatsEntityMapper.Pack([.. day.HourSeconds.Select(v => (float)v)]),
            ["FirstSeenUtc"] = day.FirstSeenUtc,
            ["LastSeenUtc"] = day.LastSeenUtc,
            ["LastSessionId"] = day.LastSessionId,
            ["SessionIds"] = string.Join(',', day.SessionIds),
            ["StatsJson"] = StatsEntityMapper.ToJson(day.Stats),
            ["ActivityJson"] = StatsEntityMapper.ToJson(day.ActivitySeconds),
            ["CompanyJson"] = StatsEntityMapper.ToJson(day.Company)
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task DeletePersonAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {Partition(userId)} and RowKey ge {personId + "|"} and RowKey lt {personId + "}"}");
        await TableDeletes.DeleteWhereAsync(_table, filter, cancellationToken);
    }

    private static PersonDay ToDay(TableEntity e)
    {
        var hours = StatsEntityMapper.Unpack(e.GetBinary("HourSeconds"));
        return new PersonDay
        {
            UserId = e.GetString("UserId"),
            PersonId = e.GetString("PersonId"),
            Day = DateOnly.ParseExact(e.GetString("Day"), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            PresentSeconds = e.GetDouble("PresentSeconds") ?? 0,
            HourSeconds = hours.Length == 24 ? [.. hours.Select(v => (double)v)] : new double[24],
            FirstSeenUtc = e.GetDateTimeOffset("FirstSeenUtc") ?? DateTimeOffset.MinValue,
            LastSeenUtc = e.GetDateTimeOffset("LastSeenUtc") ?? DateTimeOffset.MinValue,
            LastSessionId = e.GetGuid("LastSessionId") ?? Guid.Empty,
            SessionIds = e.GetString("SessionIds") is { Length: > 0 } ids
                ? [.. ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)]
                : [],
            Stats = StatsEntityMapper.Json<PersonProfileStats>(e, "StatsJson") ?? new PersonProfileStats(),
            ActivitySeconds = StatsEntityMapper.Json<Dictionary<string, double>>(e, "ActivityJson") ?? [],
            Company = StatsEntityMapper.Json<Dictionary<string, CompanyTally>>(e, "CompanyJson") ?? []
        };
    }
}
