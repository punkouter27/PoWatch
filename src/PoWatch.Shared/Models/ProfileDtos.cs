namespace PoWatch.Shared.Models;

/// <summary>Server-side account choices (retention window).</summary>
public sealed class ProfileDto
{
    /// <summary>Days of raw detail kept; null keeps everything.</summary>
    public int? RetentionDays { get; init; }
    public List<int> RetentionChoices { get; init; } = [];
}

/// <summary>The whole set of choices, replaced at once.</summary>
public sealed class UpdateProfileDto
{
    public int? RetentionDays { get; init; }
    public string? TimeZoneId { get; init; }
}
