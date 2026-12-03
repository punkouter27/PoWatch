namespace PoWatch.Domain.Models;

/// <summary>Time spent in view together with one other person on a day, and how much this person smiled meanwhile.</summary>
public sealed record CompanyTally
{
    public double Seconds { get; init; }
    public double SmileSum { get; init; }
    public int SmileCount { get; init; }
}

/// <summary>
/// One person's day (in the user's local time zone): how long they were in view and when, what their face and
/// body readings averaged, what they were doing, and who they were with. The profile's
/// <see cref="PersonProfile.Stats"/> are lifetime totals; these rows are what trends, baselines and presence
/// patterns are drawn from (docs/adr/0005-person-history.md).
/// </summary>
public sealed record PersonDay
{
    /// <summary>Presence credited for one reading when there is no earlier reading this session to measure from (the client syncs a face every 15 s).</summary>
    public const double ReadingSeconds = 15;

    /// <summary>A gap longer than this between two readings in the same session is not counted as presence.</summary>
    public const double MaxGapSeconds = 60;

    /// <summary>Distinct sessions kept per day (enough to count them; more is not useful).</summary>
    public const int MaxSessionIds = 24;

    public required string UserId { get; init; }
    public required string PersonId { get; init; }
    public required DateOnly Day { get; init; }

    public double PresentSeconds { get; init; }

    /// <summary>Seconds in view per local hour, 24 entries.</summary>
    public double[] HourSeconds { get; init; } = new double[24];

    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public Guid LastSessionId { get; init; }
    public IReadOnlyList<Guid> SessionIds { get; init; } = [];

    /// <summary>That day's face and body readings, folded the same way as the profile's lifetime totals.</summary>
    public PersonProfileStats Stats { get; init; } = new();

    /// <summary>Seconds per activity label (Still, Gesturing, Walking, Talking, …).</summary>
    public Dictionary<string, double> ActivitySeconds { get; init; } = [];

    /// <summary>Per other person id: time in view together and this person's smile meanwhile.</summary>
    public Dictionary<string, CompanyTally> Company { get; init; } = [];

    /// <summary>Adds seconds to a label.</summary>
    public static Dictionary<string, double> AddSeconds(Dictionary<string, double> tally, string? label, double seconds)
    {
        if (string.IsNullOrWhiteSpace(label) || seconds <= 0) return tally;
        var next = new Dictionary<string, double>(tally, StringComparer.Ordinal);
        next[label] = next.GetValueOrDefault(label) + seconds;
        return next;
    }

    /// <summary>Sums two activity tallies.</summary>
    public static Dictionary<string, double> SumSeconds(Dictionary<string, double> a, Dictionary<string, double> b)
    {
        var next = new Dictionary<string, double>(a, StringComparer.Ordinal);
        foreach (var (k, v) in b) next[k] = next.GetValueOrDefault(k) + v;
        return next;
    }

    /// <summary>Sums two company tallies.</summary>
    public static Dictionary<string, CompanyTally> SumCompany(Dictionary<string, CompanyTally> a, Dictionary<string, CompanyTally> b)
    {
        var next = new Dictionary<string, CompanyTally>(a, StringComparer.Ordinal);
        foreach (var (k, v) in b)
        {
            next[k] = next.TryGetValue(k, out var cur)
                ? new CompanyTally { Seconds = cur.Seconds + v.Seconds, SmileSum = cur.SmileSum + v.SmileSum, SmileCount = cur.SmileCount + v.SmileCount }
                : v;
        }
        return next;
    }
}
