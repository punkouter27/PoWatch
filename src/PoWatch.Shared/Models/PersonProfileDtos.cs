namespace PoWatch.Shared.Models;

/// <summary>
/// Carried-over appearance statistics for one anonymous face-matched person across sessions
/// (stored in Azure Table Storage; never named).
/// </summary>
public sealed class PersonAppearanceStatsDto
{
    public double? BeautyMean { get; init; }
    public double? BeautyLow { get; init; }
    public double? BeautyHigh { get; init; }
    public double? SymmetryMean { get; init; }
    public double? GoldenMean { get; init; }
    public double? ThirdsMean { get; init; }
    public double? FifthsMean { get; init; }
    public double? AgeMean { get; init; }
    public string? AgeBand { get; init; }
    public string? Presentation { get; init; }
    public string? FaceShape { get; init; }
    public double? AttentionShare { get; init; }
    public double? SmileMean { get; init; }
    public double? ConcentrationMean { get; init; }
    public double? BlinkRateMean { get; init; }
    public double? FatigueShare { get; init; }
    public double? TalkingShare { get; init; }
    public string? DistanceBand { get; init; }
    public double? MoodMean { get; init; }
    public string? Emotion { get; init; }
    public double? HeartRateMean { get; init; }

    /// <summary>Mean of the φ, thirds and fifths means, 0–1.</summary>
    public double? ProportionsMean { get; init; }
    public int FaceSamples { get; init; }

    public double? UprightScore { get; init; }
    public double? MeanEnergy { get; init; }
    public double? OpenPostureShare { get; init; }
    public double? ArmBalance { get; init; }
    public double? LegBalance { get; init; }
    public double? ShoulderTilt { get; init; }
    public int BodySamples { get; init; }

    // Persisted stable facial geometry, colour/style, and expression traits (items #1–#18).
    public double? CanthalTiltMean { get; init; }
    public string? CanthalTiltLabel { get; init; }
    public string? EyeSpacing { get; init; }
    public string? EyeShape { get; init; }
    public string? BrowArch { get; init; }
    public double? LipRatioMean { get; init; }
    public string? LipFullness { get; init; }
    public string? CupidsBow { get; init; }
    public double? NasalIndexMean { get; init; }
    public string? NoseWidth { get; init; }
    public string? NoseBridge { get; init; }
    public double? JawTaperMean { get; init; }
    public double? JawAngleMean { get; init; }
    public string? JawLabel { get; init; }
    public string? ChinShape { get; init; }
    public double? FwhrMean { get; init; }
    public string? CheekboneHeight { get; init; }
    public double? FacialDepthMean { get; init; }
    public double? EyeSymmetryMean { get; init; }
    public double? BrowSymmetryMean { get; init; }
    public double? MouthSymmetryMean { get; init; }
    public double? JawSymmetryMean { get; init; }
    public string? EyeColor { get; init; }
    public string? EyeColorHex { get; init; }
    public string? HairColor { get; init; }
    public string? HairColorHex { get; init; }
    public string? HairLength { get; init; }
    public string? Fringe { get; init; }
    public string? FacialHair { get; init; }
    public string? Eyewear { get; init; }
    public double? EyewearShare { get; init; }
    public string? Headwear { get; init; }
    public string? Undertone { get; init; }
    public string? SkinHex { get; init; }
    public double? DuchenneSmileShare { get; init; }
    public double? ExpressivenessMean { get; init; }
    public string? PreferredSide { get; init; }
    public double? PallettMean { get; init; }
    public double? PortraitPoseMean { get; init; }
    public double? FramingMean { get; init; }
}

public sealed class PersonProfileDto
{
    public string Id { get; init; } = string.Empty;
    public int Number { get; init; }
    public string? CustomName { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string? ThumbnailDataUrl { get; init; }
    public int SessionsSeen { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public PersonAppearanceStatsDto Stats { get; init; } = new();
}

public sealed class RenamePersonRequestDto
{
    public string? Name { get; init; }
}

/// <summary>Face descriptor + current face/body appearance metrics sent to match or update a returning person.</summary>
public sealed class ObservePersonRequestDto
{
    public Guid SessionId { get; init; }

    /// <summary>The session's IANA/Windows time zone, so the reading lands on the user's local day and hour.</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>What the person's body is doing now (a <c>BodyActivity</c> name), when theirs is the only body in view.</summary>
    public string? Activity { get; init; }

    /// <summary>Whether the face is talking right now.</summary>
    public bool? IsTalking { get; init; }

    /// <summary>The person this face slot already matched this session, kept while the face stays close.</summary>
    public string? PersonId { get; init; }

    /// <summary>People the other faces in view already matched: one person can't be two faces at once, so these are never this face's match.</summary>
    public List<string> ExcludePersonIds { get; init; } = [];
    public List<float> Descriptor { get; init; } = [];
    public string? ThumbnailDataUrl { get; init; }

    public double? Beauty { get; init; }
    public double? Symmetry { get; init; }
    public double? Golden { get; init; }
    public double? Thirds { get; init; }
    public double? Fifths { get; init; }
    public double? AgeYears { get; init; }
    public string? AgeBand { get; init; }
    public string? Presentation { get; init; }
    public string? FaceShape { get; init; }
    public double? AttentionShare { get; init; }
    public double? SmileScore { get; init; }
    public double? ConcentrationScore { get; init; }
    public double? BlinkRatePerMin { get; init; }
    public double? FatigueShare { get; init; }
    public double? TalkingShare { get; init; }
    public string? DistanceBand { get; init; }
    public double? Mood { get; init; }
    public string? Emotion { get; init; }
    public double? HeartRateBpm { get; init; }

    public double? UprightScore { get; init; }
    public double? MeanEnergy { get; init; }
    public double? OpenPostureShare { get; init; }
    public double? ArmBalance { get; init; }
    public double? LegBalance { get; init; }
    public double? ShoulderTilt { get; init; }

    public double? CanthalTiltDeg { get; init; }
    public string? CanthalTiltLabel { get; init; }
    public string? EyeSpacing { get; init; }
    public string? EyeShape { get; init; }
    public string? BrowArch { get; init; }
    public double? LipRatio { get; init; }
    public string? LipFullness { get; init; }
    public string? CupidsBow { get; init; }
    public double? NasalIndex { get; init; }
    public string? NoseWidth { get; init; }
    public string? NoseBridge { get; init; }
    public double? JawTaper { get; init; }
    public double? JawAngleDeg { get; init; }
    public string? JawLabel { get; init; }
    public string? ChinShape { get; init; }
    public double? Fwhr { get; init; }
    public string? CheekboneHeight { get; init; }
    public double? FacialDepthScore { get; init; }
    public double? EyeSymmetry { get; init; }
    public double? BrowSymmetry { get; init; }
    public double? MouthSymmetry { get; init; }
    public double? JawSymmetry { get; init; }
    public string? EyeColor { get; init; }
    public string? EyeColorHex { get; init; }
    public string? HairColor { get; init; }
    public string? HairColorHex { get; init; }
    public string? HairLength { get; init; }
    public string? Fringe { get; init; }
    public string? FacialHair { get; init; }
    public string? Eyewear { get; init; }
    public double? EyewearShare { get; init; }
    public string? Headwear { get; init; }
    public string? Undertone { get; init; }
    public string? SkinHex { get; init; }
    public double? DuchenneSmileShare { get; init; }
    public double? ExpressivenessScore { get; init; }
    public string? PreferredSide { get; init; }
    public double? PallettScore { get; init; }
    public double? PortraitPoseScore { get; init; }
    public double? FramingScore { get; init; }
}

public sealed class ObservePersonResultDto
{
    public PersonProfileDto Person { get; init; } = new();
    public bool IsNew { get; init; }
    public bool ReturningFromPreviousSession { get; init; }
}

/// <summary>One day of a person's history: time in view and the day's mean readings.</summary>
public sealed class PersonDayPointDto
{
    public DateOnly Day { get; init; }
    public double PresentMinutes { get; init; }
    public int Sessions { get; init; }
    public double? Smile { get; init; }
    public double? Mood { get; init; }
    public double? Attention { get; init; }
    public double? Talking { get; init; }
    public double? Energy { get; init; }
}

/// <summary>A day's reading that is well off this person's own usual, e.g. "Smiling more than usual".</summary>
public sealed class PersonInsightDto
{
    /// <summary>smile, mood, attention, talking, energy or presence.</summary>
    public string Metric { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public DateOnly Day { get; init; }
    public double Value { get; init; }
    public double Usual { get; init; }

    /// <summary>+1 above usual, -1 below.</summary>
    public int Direction { get; init; }
}

/// <summary>When a person is around: weekday-by-hour minutes, streaks and gaps.</summary>
public sealed class PersonPresenceDto
{
    public int DaysSeen { get; init; }
    public double TotalMinutes { get; init; }
    public double? MinutesPerDaySeen { get; init; }

    /// <summary>Minutes in view per [weekday (Sunday = 0)][local hour].</summary>
    public List<List<double>> HourByWeekday { get; init; } = [];
    public int? BusiestHour { get; init; }
    public DayOfWeek? BusiestWeekday { get; init; }

    /// <summary>Consecutive days seen up to today or yesterday; 0 when the run has ended.</summary>
    public int CurrentStreakDays { get; init; }
    public int LongestStreakDays { get; init; }

    /// <summary>Median days between days seen; null with fewer than three days seen.</summary>
    public double? UsualGapDays { get; init; }
    public int? DaysSinceLastSeen { get; init; }

    /// <summary>Not seen for well over their usual gap.</summary>
    public bool Overdue { get; init; }
}

/// <summary>Time spent on one activity (Still, Gesturing, Walking, Talking, …).</summary>
public sealed class PersonActivityDto
{
    public string Label { get; init; } = string.Empty;
    public double Minutes { get; init; }

    /// <summary>Share of the time in view; activities can overlap (talking while still).</summary>
    public double Share { get; init; }
}

/// <summary>Someone this person was in view with, and how they smiled together.</summary>
public sealed class PersonCompanionDto
{
    public string PersonId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? ThumbnailDataUrl { get; init; }
    public double Minutes { get; init; }
    public int DaysTogether { get; init; }
    public double? SmileTogether { get; init; }
}

/// <summary>Everything kept about one person over a window of days.</summary>
public sealed class PersonHistoryDto
{
    public PersonProfileDto Person { get; init; } = new();
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public List<PersonDayPointDto> Days { get; init; } = [];
    public List<PersonInsightDto> Insights { get; init; } = [];
    public PersonPresenceDto Presence { get; init; } = new();
    public List<PersonActivityDto> Activities { get; init; } = [];
    public List<PersonCompanionDto> Companions { get; init; } = [];

    /// <summary>This person's mean smile over the window, to compare with <see cref="PersonCompanionDto.SmileTogether"/>.</summary>
    public double? SmileOverall { get; init; }
}

/// <summary>Two cards that look like the same person and were never seen together.</summary>
public sealed class PersonMergeSuggestionDto
{
    /// <summary>The card to fold away (unnamed, or the less-seen one).</summary>
    public PersonProfileDto Source { get; init; } = new();
    public PersonProfileDto Target { get; init; } = new();

    /// <summary>1 − the nearest cosine distance between their looks.</summary>
    public double Similarity { get; init; }
}
