namespace PoWatch.Domain.Models;

/// <summary>
/// Server-side account preferences (raw retention window and time zone).
/// </summary>
public sealed record UserProfile
{
    /// <summary>The only retention windows on offer, in days; none (null) keeps everything.</summary>
    public static readonly IReadOnlyList<int> RetentionChoices = [30, 90, 365];

    public required string UserId { get; init; }

    /// <summary>The zone the user last saved from: "older than N days" is counted in it.</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>Days of raw ticks, events and snapshots to keep; null keeps everything. Rollups are always kept.</summary>
    public int? RetentionDays { get; init; }

    /// <summary>Where the weekly postcard is emailed (the sign-in's own address); null when not asked for.</summary>
    public string? PostcardEmail { get; init; }

    /// <summary>The Monday of the last week a postcard was emailed for.</summary>
    public DateOnly? PostcardSentWeek { get; init; }
}
