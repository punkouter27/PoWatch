using Azure;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;

namespace PoWatch.Infrastructure.Persistence;

/// <summary>Blobs at {user}/{name} in the snapshots container.</summary>
public sealed class AzureUserMediaStore(AzureStorageClients clients, IOptions<AzureStorageOptions> options) : IUserMediaStore
{
    private readonly BlobContainerClient _container = clients.BlobService.GetBlobContainerClient(options.Value.SnapshotsContainer);

    public async Task<byte[]?> GetAsync(string userId, string name, CancellationToken cancellationToken)
    {
        try
        {
            var content = await _container.GetBlobClient(Path(userId, name)).DownloadContentAsync(cancellationToken);
            return content.Value.Content.ToArray();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public Task SaveAsync(string userId, string name, byte[] content, CancellationToken cancellationToken) =>
        _container.GetBlobClient(Path(userId, name)).UploadAsync(BinaryData.FromBytes(content), overwrite: true, cancellationToken);

    private static string Path(string userId, string name) => AzureSnapshotStore.Prefix(userId) + name;
}
