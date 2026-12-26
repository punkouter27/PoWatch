namespace PoWatch.Application.Contracts;

/// <summary>An Azure voice reading a short text as MP3; null when this server has none or it did not answer.</summary>
public interface ISpeechSynthesizer
{
    Task<byte[]?> SpeakAsync(string text, CancellationToken cancellationToken, string? style = null);
}

/// <summary>
/// Files made for one user (spoken briefings), kept under their own snapshot folder so
/// deleting their data removes them. A name starting "yyyyMMdd/" also ages out with that day's snapshots.
/// </summary>
public interface IUserMediaStore
{
    Task<byte[]?> GetAsync(string userId, string name, CancellationToken cancellationToken);

    Task SaveAsync(string userId, string name, byte[] content, CancellationToken cancellationToken);
}
