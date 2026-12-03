namespace PoWatch.Shared.Models;

/// <summary>One vertical stripe in the Wrapped palette barcode: one observed day's dominant room colour.</summary>
public sealed class WrappedDayColorDto
{
    public DateOnly Date { get; init; }
    public int Rgb { get; init; }
    public string Hex { get; init; } = "#888888";
    public string ColorName { get; init; } = string.Empty;
    public double Occupancy { get; init; }
    public double SecondsObserved { get; init; }
}

/// <summary>One fun superlative card on the Monthly or Annual Wrapped postcard.</summary>
public sealed class WrappedSuperlativeDto
{
    public string Label { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// Monthly or Annual "PoWatch Wrapped" digest: headline totals, superlatives, dominant room colours,
/// a chronological per-day colour barcode, and (when opted in) best focus stretch &amp; upright posture.
/// </summary>
public sealed class WrappedDto
{
    /// <summary>month or year.</summary>
    public string Kind { get; init; } = "year";

    public string Title { get; init; } = string.Empty;
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }

    public int DaysObserved { get; init; }
    public int TotalDays { get; init; }
    public double TotalSecondsObserved { get; init; }
    public long TotalVisits { get; init; }
    public double MeanOccupancy { get; init; }
    public int PeakConcurrency { get; init; }
    public long TotalCaptions { get; init; }

    public DateOnly? BusiestDay { get; init; }
    public double BusiestDayOccupancy { get; init; }
    public DateOnly? QuietestDay { get; init; }
    public double QuietestDayOccupancy { get; init; }
    public int? BusiestHour { get; init; }

    public string? TopObject { get; init; }
    public string? RarestObject { get; init; }
    public string? TopRegular { get; init; }
    public long TopRegularVisits { get; init; }

    public double? LongestFocusSeconds { get; init; }
    public double? MeanPostureScore { get; init; }

    public List<WrappedSuperlativeDto> Superlatives { get; init; } = [];
    public List<WrappedDayColorDto> PaletteBarcode { get; init; } = [];
    public List<PaletteColorDto> TopColors { get; init; } = [];
}
