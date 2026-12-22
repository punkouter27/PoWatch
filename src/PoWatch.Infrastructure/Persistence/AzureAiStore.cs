using System.Security.Cryptography;
using System.Text;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>
/// The AI table: saved model answers (partition "answers", row = SHA-256 of the cache key) and daily usage
/// per model (partition "usage", row "yyyyMMdd_model").
/// </summary>
public sealed class AzureAiStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options, TimeProvider time)
    : IDistributedCache, IAiUsageStore, IAiAnswerPruner, IDisposable
{
    public const string AnswersPartition = "answers";
    private const string UsagePartition = "usage";
    // A table property holds at most 64 KB; a larger answer is simply not saved.
    private const int MaxValueBytes = 64 * 1024;

    private readonly TableClient _table = clients.TableService.GetTableClient(options.Value.AiTable);
    private readonly SemaphoreSlim _usageLock = new(1, 1);

    public byte[]? Get(string key) => GetAsync(key).GetAwaiter().GetResult();

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(AnswersPartition, Hash(key), cancellationToken: token);
        if (!response.HasValue) return null;
        var row = response.Value!;
        return row.GetDateTimeOffset("SavedUtc") is { } saved && time.GetUtcNow() - saved < AiAnswers.KeepFor ? row.GetBinary("Value") : null;
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => SetAsync(key, value, options).GetAwaiter().GetResult();

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > MaxValueBytes) return;
        await _table.UpsertEntityAsync(new TableEntity(AnswersPartition, Hash(key)) { ["Value"] = value, ["SavedUtc"] = time.GetUtcNow() }, TableUpdateMode.Replace, token);
    }

    public void Refresh(string key) { }

    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

    public void Remove(string key) => _table.DeleteEntity(AnswersPartition, Hash(key));

    public Task RemoveAsync(string key, CancellationToken token = default) => _table.DeleteEntityAsync(AnswersPartition, Hash(key), cancellationToken: token);

    public Task PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken) =>
        TableDeletes.DeleteWhereAsync(_table, TableClient.CreateQueryFilter($"PartitionKey eq {AnswersPartition} and SavedUtc lt {olderThan}"), cancellationToken);

    public async Task AddAsync(AiUsage delta, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delta);
        var rowKey = $"{delta.Day:yyyyMMdd}_{Uri.EscapeDataString(delta.Model)}";
        // One app instance writes this table, so a process lock is enough for the read-then-write.
        await _usageLock.WaitAsync(cancellationToken);
        try
        {
            var response = await _table.GetEntityIfExistsAsync<TableEntity>(UsagePartition, rowKey, cancellationToken: cancellationToken);
            var row = response.HasValue ? response.Value! : new TableEntity(UsagePartition, rowKey) { ["Model"] = delta.Model };
            row["Requests"] = (row.GetInt64("Requests") ?? 0) + delta.Requests;
            row["Calls"] = (row.GetInt64("Calls") ?? 0) + delta.Calls;
            row["InputTokens"] = (row.GetInt64("InputTokens") ?? 0) + delta.InputTokens;
            row["OutputTokens"] = (row.GetInt64("OutputTokens") ?? 0) + delta.OutputTokens;
            await _table.UpsertEntityAsync(row, TableUpdateMode.Replace, cancellationToken);
        }
        finally
        {
            _usageLock.Release();
        }
    }

    public async Task<IReadOnlyList<AiUsage>> ListAsync(DateOnly from, CancellationToken cancellationToken)
    {
        var first = from.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {UsagePartition} and RowKey ge {first}");
        var rows = new List<AiUsage>();
        await foreach (var row in _table.QueryAsync<TableEntity>(filter, cancellationToken: cancellationToken))
        {
            rows.Add(new AiUsage(DateOnly.ParseExact(row.RowKey.AsSpan(0, 8), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), row.GetString("Model") ?? string.Empty,
                row.GetInt64("Requests") ?? 0, row.GetInt64("Calls") ?? 0, row.GetInt64("InputTokens") ?? 0, row.GetInt64("OutputTokens") ?? 0));
        }
        return rows;
    }

    public void Dispose() => _usageLock.Dispose();

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
