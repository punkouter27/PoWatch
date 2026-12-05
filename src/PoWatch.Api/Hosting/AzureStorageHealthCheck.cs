using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using PoWatch.Application.Options;
using PoWatch.Infrastructure.Persistence;

namespace PoWatch.Api.Hosting;

// Probes both Azure Table Storage and Azure Blob Storage through the app's own storage client, so
// /health and /api/diag verify the same endpoint and credential every store uses.
public sealed class AzureStorageHealthCheck(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // QueryAsync (list tables) and container ExistsAsync are data-plane operations supported by
            // Storage Table Data Contributor and Storage Blob Data Contributor (no account key needed).
            await foreach (var _ in clients.TableService.QueryAsync(maxPerPage: 1, cancellationToken: cancellationToken))
            {
                break; // Only need to confirm the call succeeds; no tables is fine.
            }

            await clients.BlobService
                .GetBlobContainerClient(options.Value.SnapshotsContainer)
                .ExistsAsync(cancellationToken);

            return HealthCheckResult.Healthy("Azure Table and Blob Storage are reachable.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"Azure Storage is unreachable ({ex.GetType().Name}).", ex);
        }
    }
}

/// <summary>Health check used exclusively in the Test environment when in-memory storage is active.</summary>
public sealed class InMemoryStorageHealthCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Healthy("In-memory test storage is ready."));
}
