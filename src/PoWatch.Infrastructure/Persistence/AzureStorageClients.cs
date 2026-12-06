using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;
using PoWatch.Application.Options;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>
/// Provides pre-configured Azure Storage service clients for table and blob operations.
/// Registered as a singleton; a single instance is shared for the process lifetime.
/// </summary>
public sealed class AzureStorageClients
{
    public TableServiceClient TableService { get; }
    public BlobServiceClient BlobService { get; }

    public AzureStorageClients(IOptions<AzureStorageOptions> options)
    {
        var connectionString = options.Value.ConnectionString;
        var serviceUri = options.Value.ServiceUri;
        AzureStorageOptions.EnsureNotEmulator(connectionString, serviceUri);

        // Prefer DefaultAzureCredential (Managed Identity in Azure, Azure CLI locally) when ServiceUri is set.
        if (!string.IsNullOrWhiteSpace(serviceUri) &&
            Uri.TryCreate(serviceUri, UriKind.Absolute, out var tableUri))
        {
            var credential = new DefaultAzureCredential();
            TableService = new TableServiceClient(tableUri, credential);
            // Blob endpoint is derived from the table URI host (same storage account).
            var blobUri = new Uri($"https://{tableUri.Host.Replace(".table.", ".blob.")}");
            BlobService = new BlobServiceClient(blobUri, credential);
        }
        else
        {
            TableService = new TableServiceClient(connectionString);
            BlobService = new BlobServiceClient(connectionString);
        }
    }
}
