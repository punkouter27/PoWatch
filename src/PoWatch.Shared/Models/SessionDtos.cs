namespace PoWatch.Shared.Models;

public sealed class StartSessionRequestDto
{
    /// <summary>Optional client-chosen id, so a retried start returns the same session.</summary>
    public Guid? SessionId { get; init; }

    /// <summary>The browser's IANA time zone; every tick in the session is bucketed into this zone's days.</summary>
    public string TimeZoneId { get; init; } = string.Empty;
}

public sealed class SessionDto
{
    /// <summary>The short session tag shown everywhere: "#AB12".</summary>
    public static string Tag(Guid id) => $"#{id.ToString("N")[..4].ToUpperInvariant()}";

    public Guid Id { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; init; }
    public string TimeZoneId { get; init; } = string.Empty;
    public bool IsRunning { get; init; }
    public double DurationSeconds { get; init; }

    /// <summary>Session-level aggregates captured on the device (faces, bodies, posture, energy) for Journal reports.</summary>
    public SessionSummaryDto? Summary { get; init; }
}

/// <summary>
/// Aggregate-only summary of on-device face, body and (when opted in) desk-habit readings saved with a
/// session so Journal reports can analyse everything captured alongside the session's snapshots.
/// Never holds embeddings, per-face rows or any forbidden face inferences (ADR 0004).
/// </summary>
public sealed class SessionSummaryDto
{
    public FaceSummaryDto? Faces { get; init; }
    public BodySummaryDto? Bodies { get; init; }
    public DeskSummaryDto? Desk { get; init; }
    public SceneSummaryDto? Scene { get; init; }
}

/// <summary>
/// Aggregate session summary of on-device scene understanding, audio prosody, speaker turns,
/// interactions, OCR text, lighting temperature, apparel colors, and 3D spatial relations.
/// </summary>
public sealed class SceneSummaryDto
{
    public List<string> VisibleTextOcr { get; init; } = [];
    public List<string> SceneRegions { get; init; } = [];
    public Dictionary<string, double> InteractionSeconds { get; init; } = [];
    public int ConversationTurns { get; init; }
    public int TurnSwitches { get; init; }
    public Dictionary<string, double> SpeakerWordShares { get; init; } = [];
    public double? MeanWordsPerMin { get; init; }
    public double? MeanPitchHz { get; init; }
    public List<string> ConcurrentSounds { get; init; } = [];
    public string? LightingTone { get; init; }
    public int? MeanColorTempKelvin { get; init; }
    public List<string> ApparelColors { get; init; } = [];
    public List<string> SpatialRelations { get; init; } = [];
}

/// <summary>
/// Opt-in session aggregates from <c>DeskHabits</c>: strictly mechanical focus, screen-distance, head-pitch
/// and talking durations — never medical or health-condition claims (ADR 0004).
/// </summary>
public sealed class DeskSummaryDto
{
    public double PresentSeconds { get; init; }
    public double FocusSeconds { get; init; }
    public double LongestFocusSeconds { get; init; }
    public double TooCloseSeconds { get; init; }
    public double HeadDownSeconds { get; init; }
    public double TalkingSeconds { get; init; }
    public double OthersTalkingSeconds { get; init; }
    public int Calls { get; init; }
    public double CallSeconds { get; init; }
    public List<double> FocusMinutes { get; init; } = [];
}

public sealed class FaceSummaryDto
{
    public double? MeanBeauty { get; init; }
    public double? BeautyLow { get; init; }
    public double? BeautyHigh { get; init; }
    public double? MeanAge { get; init; }
    public double? AgeLow { get; init; }
    public double? AgeHigh { get; init; }
    public int MaxFacesAtOnce { get; init; }
    public int FacesLabelled { get; init; }
    public double? MaleShare { get; init; }
    public double? FemaleShare { get; init; }
    public List<double> BeautyHistory { get; init; } = [];
    public List<double> AgeHistory { get; init; } = [];

    /// <summary>Mood from the emotion mix, 0–100 (50 neutral).</summary>
    public MetricSummaryDto? Mood { get; init; }

    /// <summary>Each emotion's share of the session's face-frames, 0–100, largest first.</summary>
    public Dictionary<string, double> EmotionShares { get; init; } = [];

    public MetricSummaryDto? Smile { get; init; }

    /// <summary>Left/right symmetry, 0–100.</summary>
    public MetricSummaryDto? Symmetry { get; init; }

    /// <summary>Mean of the φ, thirds and fifths proportion scores, 0–100.</summary>
    public MetricSummaryDto? Proportions { get; init; }

    /// <summary>Blinks per minute.</summary>
    public MetricSummaryDto? BlinkRate { get; init; }

    /// <summary>The face shape read most often, and its share of face-frames (0–100).</summary>
    public string? FaceShape { get; init; }
    public double? FaceShapeShare { get; init; }

    /// <summary>Face length over width, the measure behind the shape.</summary>
    public MetricSummaryDto? FaceRatio { get; init; }

    /// <summary>Experimental camera heart rate, beats per minute.</summary>
    public MetricSummaryDto? HeartRate { get; init; }

    /// <summary>Most frequent gaze target and per-target percentage shares (0–100).</summary>
    public string? DominantGazeTarget { get; init; }
    public Dictionary<string, double> GazeTargetShares { get; init; } = [];
    public double? LongestFocusStreakSec { get; init; }
    public int TotalGlancesAway { get; init; }
    public double? MutualGazeShare { get; init; }

    /// <summary>Most frequent observable FACS Action Units, transition count, and mean velocity.</summary>
    public List<string> TopActionUnits { get; init; } = [];
    public int ExpressionTransitions { get; init; }
    public double? MeanExpressionVelocity { get; init; }
}

/// <summary>One face metric over a session: its mean, lowest and highest 5-second stretch, and the stretches themselves.</summary>
public sealed class MetricSummaryDto
{
    public double Mean { get; init; }
    public double? Low { get; init; }
    public double? High { get; init; }
    public List<double> History { get; init; } = [];
}

public sealed class BodySummaryDto
{
    public double ObservedSeconds { get; init; }
    public double? PostureScore { get; init; }
    public double UprightSeconds { get; init; }
    public double SlumpedSeconds { get; init; }
    public double LongestSlumpSeconds { get; init; }
    public double? MeanEnergy { get; init; }
    public bool FullBodySeen { get; init; }
    public double? ArmBalance { get; init; }
    public double? LegBalance { get; init; }
    public double? ShoulderTilt { get; init; }
    public double OpenSeconds { get; init; }
    public Dictionary<string, double> ActivitySeconds { get; init; } = [];
    public Dictionary<string, double> CueSeconds { get; init; } = [];
    public List<double> EnergyHistory { get; init; } = [];

    /// <summary>Mechanical body kinematics over the session (never medical claims).</summary>
    public double? MeanNeckAngleDeg { get; init; }
    public double? MeanTrunkAngleDeg { get; init; }
    public double? MeanFidgetIndex { get; init; }
    public double LongestStillStreakSeconds { get; init; }
    public double? InterpersonalDistanceMeters { get; init; }
}

/// <summary>One ten-minute chapter of a session's story.</summary>
public sealed class StoryChapterDto
{
    public int Index { get; init; }
    public DateTimeOffset FromUtc { get; init; }
    public DateTimeOffset ToUtc { get; init; }
    public string Text { get; init; } = string.Empty;

    /// <summary>template, or the server model's provider name.</summary>
    public string Source { get; init; } = "template";
}

/// <summary>A session's chapters so far and, once it has ended, the one story they were joined into.</summary>
public sealed class SessionStoryDto
{
    public Guid SessionId { get; init; }
    public List<StoryChapterDto> Chapters { get; init; } = [];

    /// <summary>Null while the session is still running.</summary>
    public string? Story { get; init; }

    public string? Source { get; init; }
    public DateTimeOffset? WrittenUtc { get; init; }
}

/// <summary>One day's part of a week's or month's story.</summary>
public sealed class DayStoryDto
{
    public DateOnly Date { get; init; }
    public string Text { get; init; } = string.Empty;
}

/// <summary>The story of a whole week (Monday to Sunday) or calendar month, and the days it was told from, newest first.</summary>
public sealed class PeriodStoryDto
{
    /// <summary>week or month.</summary>
    public string Kind { get; init; } = "week";

    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public string Story { get; init; } = string.Empty;

    /// <summary>template, or the server model's provider name.</summary>
    public string Source { get; init; } = "template";

    public List<DayStoryDto> Days { get; init; } = [];
}

/// <summary>A line of a session's transcript: words the on-device speech model heard.</summary>
public sealed class HeardLineDto
{
    public DateTimeOffset AtUtc { get; init; }
    public string Text { get; init; } = string.Empty;

    /// <summary>The regular who said it, by label ("Person 3"), when their voice was known; null for "someone".</summary>
    public string? Speaker { get; init; }
}
