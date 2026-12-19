namespace PoWatch.Shared.Models;

/// <summary>A watch rule fired ("person seen at 23:14"), relayed over the stats hub to every open tab.</summary>
public sealed class AlertDto
{
    public const int MaxLength = 120;

    public DateTimeOffset AtUtc { get; init; }
    public string Text { get; init; } = string.Empty;
}
