namespace PoWatch.Application.Contracts;

public sealed record SnapshotUpload(string Path, Uri UploadUrl);

/// <summary>
/// Highlight snapshots: the only images that ever leave the browser. Paths are always under the
/// caller's own prefix, and each user may keep at most <see cref="DailyCap"/> per local day.
/// </summary>
public interface ISnapshotStore
{
    public const int DailyCap = 200;

    /// <summary>A write-only link for one new snapshot, or null when today's cap is reached.</summary>
    Task<SnapshotUpload?> CreateUploadAsync(string userId, DateOnly localDay, CancellationToken cancellationToken);

    /// <summary>A short-lived read link, or null when the path is not one of the caller's snapshots.</summary>
    Task<Uri?> CreateReadUrlAsync(string userId, string path, CancellationToken cancellationToken);

    /// <summary>Reads the snapshot bytes for the owning caller, or null when missing or not owned.</summary>
    Task<byte[]?> ReadAsync(string userId, string path, CancellationToken cancellationToken);

    /// <summary>Deletes the snapshots of the local days before <paramref name="firstKeptDay"/>; returns how many.</summary>
    Task<int> PruneBeforeAsync(string userId, DateOnly firstKeptDay, CancellationToken cancellationToken);
}

/// <summary>Everything stored for one user, as a whole.</summary>
public interface IUserDataStore
{
    /// <summary>Deletes every session, tick, event, rollup, regular and snapshot of the user. Cannot be undone.</summary>
    Task PurgeAsync(string userId, CancellationToken cancellationToken);
}
