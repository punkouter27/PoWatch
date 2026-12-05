using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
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
public sealed class AzurePersonProfileStore(
    AzureStorageClients clients,
    IOptions<AzureStorageOptions> options,
    ILogger<AzurePersonProfileStore>? logger = null) : IPersonProfileStore
{
    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.RegularsTable);

    private static string Partition(string userId) => $"{StatsEntityMapper.UserKey(userId)}|face";

    public async Task<IReadOnlyList<PersonProfile>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var partition = Partition(userId);
        var list = new List<PersonProfile>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == partition, cancellationToken: cancellationToken))
            list.Add(ToProfile(entity, userId));
        return list;
    }

    public async Task<PersonProfile?> GetAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(Partition(userId), personId, cancellationToken: cancellationToken);
        return response.HasValue ? ToProfile(response.Value!, userId) : null;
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
            ["Confirmations"] = profile.Confirmations,
            ["SessionsSeen"] = profile.SessionsSeen,
            ["LastSessionId"] = profile.LastSessionId,
            ["FirstSeenUtc"] = profile.FirstSeenUtc,
            ["LastSeenUtc"] = profile.LastSeenUtc,
            ["StatsJson"] = StatsEntityMapper.ToJson(profile.Stats)
        };
        if (profile.Exemplars.Count > 0) entity["Exemplars"] = StatsEntityMapper.Pack([.. profile.Exemplars.SelectMany(e => e)]);
        if (profile.SeenWith.Count > 0) entity["SeenWith"] = string.Join(',', profile.SeenWith);
        if (!string.IsNullOrWhiteSpace(profile.CustomName)) entity["CustomName"] = profile.CustomName.Trim();
        if (!string.IsNullOrWhiteSpace(profile.ThumbnailDataUrl)) entity["ThumbnailDataUrl"] = profile.ThumbnailDataUrl;
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task DeleteAsync(string userId, string personId, CancellationToken cancellationToken) =>
        await _table.DeleteEntityAsync(Partition(userId), personId, cancellationToken: cancellationToken);

    public static PersonProfile FromEntity(TableEntity e, string fallbackUserId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        var descriptorBytes = SafeBinary(e, "Descriptor");
        var descriptor = StatsEntityMapper.Unpack(descriptorBytes);
        var exemplars = SplitExemplars(StatsEntityMapper.Unpack(SafeBinary(e, "Exemplars")), descriptor.Length);
        return new()
        {
            Id = e.RowKey,
            UserId = SafeString(e, "UserId") ?? fallbackUserId,
            Number = SafeInt(e, "Number", fallback: 1),
            CustomName = SafeString(e, "CustomName"),
            ThumbnailDataUrl = SafeString(e, "ThumbnailDataUrl"),
            Descriptor = descriptor,
            DescriptorCount = SafeInt(e, "DescriptorCount", fallback: 1),
            Exemplars = exemplars,
            Confirmations = SafeInt(e, "Confirmations", fallback: 0),
            SessionsSeen = SafeInt(e, "SessionsSeen", fallback: 1),
            LastSessionId = SafeGuid(e, "LastSessionId"),
            FirstSeenUtc = SafeDate(e, "FirstSeenUtc"),
            LastSeenUtc = SafeDate(e, "LastSeenUtc"),
            Stats = SafeStats(e, logger),
            SeenWith = SafeString(e, "SeenWith") is { Length: > 0 } seen ? seen.Split(',', StringSplitOptions.RemoveEmptyEntries) : []
        };
    }

    private PersonProfile ToProfile(TableEntity e, string fallbackUserId) => FromEntity(e, fallbackUserId, logger);

    private static PersonProfileStats SafeStats(TableEntity e, ILogger? logger)
    {
        try
        {
            return StatsEntityMapper.Json<PersonProfileStats>(e, "StatsJson") ?? new PersonProfileStats();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            logger?.LogWarning(ex, "Could not parse StatsJson for person profile {RowKey}; falling back to empty stats.", e.RowKey);
            return new PersonProfileStats();
        }
    }

    private static string? SafeString(TableEntity e, string key) =>
        e.TryGetValue(key, out var raw) ? raw as string : null;

    private static byte[]? SafeBinary(TableEntity e, string key) =>
        e.TryGetValue(key, out var raw) ? raw as byte[] : null;

    private static int SafeInt(TableEntity e, string key, int fallback) =>
        e.TryGetValue(key, out var raw) ? raw switch
        {
            int i => i,
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            double d when double.IsFinite(d) => (int)d,
            _ => fallback
        } : fallback;

    private static Guid SafeGuid(TableEntity e, string key) =>
        e.TryGetValue(key, out var raw) ? raw switch
        {
            Guid g => g,
            string s when Guid.TryParse(s, out var parsed) => parsed,
            _ => Guid.Empty
        } : Guid.Empty;

    private static DateTimeOffset SafeDate(TableEntity e, string key) =>
        e.TryGetValue(key, out var raw) ? raw switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            string s when DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) => parsed,
            _ => DateTimeOffset.UtcNow
        } : DateTimeOffset.UtcNow;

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
