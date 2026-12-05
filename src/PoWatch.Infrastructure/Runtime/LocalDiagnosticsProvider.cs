using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PoWatch.Application.Options;
using PoWatch.Shared.Models;

namespace PoWatch.Infrastructure.Runtime;

public sealed class LocalDiagnosticsProvider(
    IOptions<AzureStorageOptions> storageOptions,
    ILogger<LocalDiagnosticsProvider> logger)
{
    private readonly Lock _cpuLock = new();
    private (TimeSpan CpuTime, DateTime WallTime) _lastCpuSample;

    public DiagnosticsSnapshotDto CaptureSnapshot()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var memoryMb = Math.Round(process.WorkingSet64 / 1024d / 1024d, 2);

            var nowUtc = DateTime.UtcNow;
            var currentCpuTime = process.TotalProcessorTime;
            double cpuEstimate;
            lock (_cpuLock)
            {
                if (_lastCpuSample.WallTime == default || (nowUtc - _lastCpuSample.WallTime).TotalSeconds < 0.5)
                {
                    cpuEstimate = 0;
                }
                else
                {
                    var wallElapsed = (nowUtc - _lastCpuSample.WallTime).TotalSeconds;
                    var cpuElapsed = (currentCpuTime - _lastCpuSample.CpuTime).TotalSeconds;
                    cpuEstimate = Math.Round(Math.Min(100, cpuElapsed / (Environment.ProcessorCount * wallElapsed) * 100), 1);
                }
                _lastCpuSample = (currentCpuTime, nowUtc);
            }

            var options = storageOptions.Value;
            var connectionString = options.ConnectionString ?? string.Empty;
            var serviceUri = options.ServiceUri ?? string.Empty;

            string status;
            string endpoint;
            string apiKey;

            if (options.UseInMemory)
            {
                status = "InMemory-Test";
                endpoint = "in-memory-test-storage";
                apiKey = "in-memory-test-key";
            }
            else
            {
                var configured = !string.IsNullOrWhiteSpace(serviceUri) || !string.IsNullOrWhiteSpace(connectionString);
                status = configured ? "Azure-Configured" : "Unconfigured";
                endpoint = !string.IsNullOrWhiteSpace(serviceUri)
                    ? serviceUri
                    : GetConnectionValue(connectionString, "BlobEndpoint")
                      ?? GetConnectionValue(connectionString, "TableEndpoint")
                      ?? "managed-identity-vault";
                apiKey = GetConnectionValue(connectionString, "AccountKey") ?? "managed-identity";
            }

            logger.LogDebug(
                "Diagnostics storage classification evaluated. StorageConnectionStatus={StorageConnectionStatus} EndpointHost={EndpointHost}",
                status,
                endpoint);

            var snapshot = new DiagnosticsSnapshotDto
            {
                CapturedAtUtc = DateTimeOffset.UtcNow,
                CpuLoadPercent = cpuEstimate,
                MemoryMb = memoryMb,
                StorageConnectionStatus = status,
                MaskedEndpoint = MaskingUtility.MaskMiddle(endpoint),
                MaskedApiKey = MaskingUtility.MaskMiddle(apiKey)
            };

            logger.LogDebug(
                "Diagnostics snapshot captured. StorageConnectionStatus={StorageConnectionStatus} CpuLoadPercent={CpuLoadPercent} MemoryMb={MemoryMb}",
                snapshot.StorageConnectionStatus,
                snapshot.CpuLoadPercent,
                snapshot.MemoryMb);

            return snapshot;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Diagnostics snapshot capture degraded; returning safe fallback values.");
            return new DiagnosticsSnapshotDto
            {
                CapturedAtUtc = DateTimeOffset.UtcNow,
                CpuLoadPercent = 0,
                MemoryMb = 0,
                StorageConnectionStatus = "Unavailable",
                MaskedEndpoint = "***",
                MaskedApiKey = "***"
            };
        }
    }

    private static string? GetConnectionValue(string connectionString, string key)
    {
        return connectionString
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .FirstOrDefault(parts => string.Equals(parts[0], key, StringComparison.OrdinalIgnoreCase))?[1];
    }
}
