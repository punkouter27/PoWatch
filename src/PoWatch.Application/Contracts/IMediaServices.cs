namespace PoWatch.Application.Contracts;

/// <summary>An Azure voice reading a short text as MP3; null when this server has none or it did not answer.</summary>
public interface ISpeechSynthesizer
{
    Task<byte[]?> SpeakAsync(string text, CancellationToken cancellationToken);
}

/// <summary>An image model painting a prompt as PNG; null when this server has none or it did not answer.</summary>
public interface IPostcardArtist
{
    bool Available { get; }

    Task<byte[]?> PaintAsync(string prompt, CancellationToken cancellationToken);
}

/// <summary>
/// Files made for one user (postcard art, spoken briefings), kept under their own snapshot folder so
/// deleting their data removes them. A name starting "yyyyMMdd/" also ages out with that day's snapshots.
/// </summary>
public interface IUserMediaStore
{
    Task<byte[]?> GetAsync(string userId, string name, CancellationToken cancellationToken);

    Task SaveAsync(string userId, string name, byte[] content, CancellationToken cancellationToken);
}

/// <summary>Sends one email; <see cref="Available"/> is false until a sender is configured.</summary>
public interface IEmailSender
{
    bool Available { get; }

    Task SendAsync(string to, string subject, string plainText, byte[]? pngAttachment, CancellationToken cancellationToken);
}

/// <summary>One day's weather at a place.</summary>
public sealed record WeatherDay(DateOnly Date, double RainMm, double MaxTempC, double DaylightHours);

public interface IWeatherSource
{
    /// <summary>The last <paramref name="days"/> days at <paramref name="city"/>; null when the place is unknown or the service did not answer.</summary>
    Task<(string Place, IReadOnlyList<WeatherDay> Days)?> RecentAsync(string city, int days, CancellationToken cancellationToken);
}
