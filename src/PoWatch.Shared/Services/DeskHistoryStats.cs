using PoWatch.Shared.Models;

namespace PoWatch.Shared.Services;

/// <summary>One day's combined opted-in desk-habit and posture aggregates for Journal trends.</summary>
public sealed record DeskHistoryDay(
    DateOnly Date,
    int Sessions,
    double PresentSeconds,
    double FocusSeconds,
    double LongestFocusSeconds,
    double TalkingSeconds,
    int Calls,
    double? FocusShare,
    double? PostureScore);

/// <summary>Longitudinal summary built from sessions that saved desk-habit or posture aggregates.</summary>
public sealed record DeskHistorySummary(
    IReadOnlyList<DeskHistoryDay> Days,
    int SessionsWithDesk,
    int SessionsWithPosture,
    double TotalFocusSeconds,
    double BestFocusStretchSeconds,
    double? MeanFocusShare,
    double? MeanPostureScore,
    int PostureStreakDays);

/// <summary>
/// Folds opted-in <see cref="SessionSummaryDto"/> desk and body aggregates into per-day Journal history.
/// Pure and browser-safe so both Blazor components and unit tests use the exact same math.
/// </summary>
public static class DeskHistoryStats
{
    /// <summary>Minimum upright posture score (%) that keeps an ergonomic posture streak going.</summary>
    public const double GoodPostureThreshold = 70;

    public static DeskHistorySummary Summarize(IEnumerable<SessionDto> sessions)
    {
        var byDay = new SortedDictionary<DateOnly, List<SessionDto>>();
        var deskSessions = 0;
        var postureSessions = 0;

        foreach (var session in sessions)
        {
            var hasDesk = session.Summary?.Desk is { PresentSeconds: >= 1 };
            var hasPosture = session.Summary?.Bodies?.PostureScore is not null;
            if (!hasDesk && !hasPosture) continue;

            if (hasDesk) deskSessions++;
            if (hasPosture) postureSessions++;

            var day = DateOnly.FromDateTime(session.StartedUtc.ToLocalTime().DateTime);
            if (!byDay.TryGetValue(day, out var list)) byDay[day] = list = [];
            list.Add(session);
        }

        var days = new List<DeskHistoryDay>(byDay.Count);
        foreach (var (date, list) in byDay)
        {
            var present = 0.0;
            var focus = 0.0;
            var longest = 0.0;
            var talking = 0.0;
            var calls = 0;
            var postureWeighted = 0.0;
            var postureWeight = 0.0;

            foreach (var session in list)
            {
                if (session.Summary?.Desk is { PresentSeconds: >= 1 } d)
                {
                    present += d.PresentSeconds;
                    focus += d.FocusSeconds;
                    longest = Math.Max(longest, d.LongestFocusSeconds);
                    talking += d.TalkingSeconds;
                    calls += d.Calls;
                }

                if (session.Summary?.Bodies is { PostureScore: { } score } b)
                {
                    var weight = Math.Max(1.0, b.ObservedSeconds);
                    postureWeighted += score * weight;
                    postureWeight += weight;
                }
            }

            double? focusShare = present >= 1 ? Math.Clamp(focus / present, 0, 1) : null;
            double? postureScore = postureWeight > 0 ? Math.Round(postureWeighted / postureWeight, 1) : null;
            days.Add(new DeskHistoryDay(date, list.Count, present, focus, longest, talking, calls, focusShare, postureScore));
        }

        var totalPresent = days.Sum(d => d.PresentSeconds);
        var totalFocus = days.Sum(d => d.FocusSeconds);
        var bestStretch = days.Count > 0 ? days.Max(d => d.LongestFocusSeconds) : 0;
        double? meanFocus = totalPresent >= 1 ? Math.Clamp(totalFocus / totalPresent, 0, 1) : null;

        var postureDays = days.Where(d => d.PostureScore is not null).ToList();
        double? meanPosture = postureDays.Count > 0 ? Math.Round(postureDays.Average(d => d.PostureScore!.Value), 1) : null;

        // Current consecutive streak (counting back from the latest posture day) meeting GoodPostureThreshold.
        var streak = 0;
        DateOnly? previousDay = null;
        for (var i = postureDays.Count - 1; i >= 0; i--)
        {
            var day = postureDays[i];
            if (day.PostureScore < GoodPostureThreshold) break;
            if (previousDay is { } prev && prev.DayNumber - day.Date.DayNumber > 1) break;
            streak++;
            previousDay = day.Date;
        }

        return new DeskHistorySummary(days, deskSessions, postureSessions, totalFocus, bestStretch, meanFocus, meanPosture, streak);
    }
}
