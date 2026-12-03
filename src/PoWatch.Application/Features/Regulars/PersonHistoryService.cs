using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Application.Features.Regulars;

/// <summary>
/// The larger picture of one person, drawn from their <see cref="PersonDay"/> rows: daily trends, days that
/// were off their own usual, when they tend to be around, what they do, and who they are with. Also finds
/// cards that look like the same person so they can be merged.
/// </summary>
public sealed class PersonHistoryService(IPersonProfileStore people, IPersonDayStore days, TimeProvider time)
{
    public const int DefaultDays = 90;
    public const int MaxDays = 366;

    /// <summary>Earlier days needed before a day is compared with the person's usual.</summary>
    internal const int BaselineMinDays = 3;

    /// <summary>Earlier days a baseline is taken over.</summary>
    internal const int BaselineDays = 30;

    private const int MaxSuggestions = 12;
    private const int MaxCompanions = 12;

    /// <summary>One metric a day can be compared on, and how far off counts.</summary>
    private sealed record Metric(string Key, Func<PersonDayPointDto, double?> Read, double MinDelta, string Higher, string Lower, Func<double, string> Format);

    private static readonly Metric[] Metrics =
    [
        new("smile", d => d.Smile, 5, "Smiling more than usual", "Smiling less than usual", v => $"{v:0}"),
        new("mood", d => d.Mood, 5, "Brighter mood than usual", "Lower mood than usual", v => $"{v:0}"),
        new("attention", d => d.Attention, 0.05, "More focused than usual", "Less focused than usual", v => $"{v:P0}"),
        new("talking", d => d.Talking, 0.05, "Talking more than usual", "Quieter than usual", v => $"{v:P0}"),
        new("energy", d => d.Energy, 0.05, "More active than usual", "Stiller than usual", v => $"{v:0.00}"),
        new("presence", d => d.PresentMinutes, 5, "Around longer than usual", "Around less than usual", v => $"{v:0} min"),
    ];

    public async Task<PersonHistoryDto?> HistoryAsync(string userId, string personId, int windowDays, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(personId) || personId.Length > 64) return null;
        var all = await people.ListAsync(userId, cancellationToken);
        if (all.FirstOrDefault(p => p.Id == personId) is not { } person) return null;

        var today = LocalDay.Today(time, zone);
        var from = today.AddDays(1 - Math.Clamp(windowDays, 1, MaxDays));
        var rows = await days.ListAsync(userId, personId, from, cancellationToken);
        var points = rows.Select(Point).ToList();

        var smileSum = rows.Sum(d => d.Stats.SmileSum);
        var smileCount = rows.Sum(d => d.Stats.SmileCount);

        return new PersonHistoryDto
        {
            Person = PersonProfileService.ToDto(person),
            From = from,
            To = today,
            Days = points,
            Insights = Insights(points),
            Presence = Presence(rows, today, LocalDay.Of(person.LastSeenUtc, zone)),
            Activities = Activities(rows),
            Companions = Companions(rows, all),
            SmileOverall = smileCount > 0 ? Math.Round(smileSum / smileCount, 0) : null
        };
    }

    /// <summary>
    /// Pairs of cards that look alike (within <see cref="PersonProfile.SuggestMergeDistance"/>), were never in
    /// view together, and are not named as two different people: closest first.
    /// </summary>
    public async Task<IReadOnlyList<PersonMergeSuggestionDto>> SuggestionsAsync(string userId, CancellationToken cancellationToken)
    {
        var all = (await people.ListAsync(userId, cancellationToken))
            .Where(p => !string.IsNullOrWhiteSpace(p.CustomName) || !string.IsNullOrEmpty(p.ThumbnailDataUrl))
            .ToList();
        return Suggest(all);
    }

    internal static List<PersonMergeSuggestionDto> Suggest(IReadOnlyList<PersonProfile> all)
    {
        var found = new List<(PersonProfile Source, PersonProfile Target, double Distance)>();
        for (var i = 0; i < all.Count; i++)
        {
            for (var j = i + 1; j < all.Count; j++)
            {
                var a = all[i];
                var b = all[j];
                if (a.SeenWith.Contains(b.Id) || b.SeenWith.Contains(a.Id)) continue;
                var aNamed = !string.IsNullOrWhiteSpace(a.CustomName);
                var bNamed = !string.IsNullOrWhiteSpace(b.CustomName);
                if (aNamed && bNamed && !string.Equals(a.CustomName!.Trim(), b.CustomName!.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                // The mean looks first: far apart there, the kept looks will not be close enough either.
                if (PersonProfile.CosineDistance(a.Descriptor, b.Descriptor) > PersonProfile.SuggestMergeDistance * 2) continue;
                var d = a.DistanceTo(b);
                if (d > PersonProfile.SuggestMergeDistance) continue;
                // The named, or else the more-seen, card is the one kept.
                var keepA = aNamed != bNamed ? aNamed : a.DescriptorCount >= b.DescriptorCount;
                found.Add(keepA ? (b, a, d) : (a, b, d));
            }
        }
        return [.. found.OrderBy(f => f.Distance).Take(MaxSuggestions).Select(f => new PersonMergeSuggestionDto
        {
            Source = PersonProfileService.ToDto(f.Source),
            Target = PersonProfileService.ToDto(f.Target),
            Similarity = Math.Round(1 - f.Distance, 2)
        })];
    }

    internal static PersonDayPointDto Point(PersonDay d)
    {
        var s = d.Stats;
        return new PersonDayPointDto
        {
            Day = d.Day,
            PresentMinutes = Math.Round(d.PresentSeconds / 60, 1),
            Sessions = d.SessionIds.Count,
            Smile = s.SmileCount > 0 ? Math.Round(s.SmileSum / s.SmileCount, 1) : null,
            Mood = s.MoodCount > 0 ? Math.Round(s.MoodSum / s.MoodCount, 1) : null,
            Attention = s.AttentionCount > 0 ? Math.Round(s.AttentionSum / s.AttentionCount, 3) : null,
            Talking = s.TalkingCount > 0 ? Math.Round(s.TalkingSum / s.TalkingCount, 3) : null,
            Energy = s.EnergyCount > 0 ? Math.Round(s.EnergySum / s.EnergyCount, 3) : null
        };
    }

    /// <summary>
    /// The latest day compared with this person's own earlier days: a metric is flagged when it is further from
    /// their mean than 1.5 standard deviations, 15% of the mean and the metric's own minimum step.
    /// </summary>
    internal static List<PersonInsightDto> Insights(IReadOnlyList<PersonDayPointDto> points)
    {
        if (points.Count <= BaselineMinDays) return [];
        var latest = points[^1];
        var earlier = points.Take(points.Count - 1).TakeLast(BaselineDays).ToList();
        var insights = new List<PersonInsightDto>();
        foreach (var m in Metrics)
        {
            if (m.Read(latest) is not { } value) continue;
            var prior = earlier.Select(m.Read).OfType<double>().ToList();
            if (prior.Count < BaselineMinDays) continue;
            var mean = prior.Average();
            var sd = Math.Sqrt(prior.Sum(v => (v - mean) * (v - mean)) / prior.Count);
            var delta = value - mean;
            if (Math.Abs(delta) < Math.Max(Math.Max(1.5 * sd, 0.15 * Math.Abs(mean)), m.MinDelta)) continue;
            var up = delta > 0;
            insights.Add(new PersonInsightDto
            {
                Metric = m.Key,
                Day = latest.Day,
                Value = value,
                Usual = Math.Round(mean, 3),
                Direction = up ? 1 : -1,
                Text = $"{(up ? m.Higher : m.Lower)}: {m.Format(value)} vs usual {m.Format(mean)}"
            });
        }
        return insights;
    }

    internal static PersonPresenceDto Presence(IReadOnlyList<PersonDay> rows, DateOnly today, DateOnly lastSeen)
    {
        var grid = Enumerable.Range(0, 7).Select(_ => new double[24]).ToArray();
        foreach (var d in rows)
        {
            var w = (int)d.Day.DayOfWeek;
            for (var h = 0; h < 24 && h < d.HourSeconds.Length; h++) grid[w][h] += d.HourSeconds[h] / 60;
        }

        var seen = rows.Where(d => d.PresentSeconds > 0).Select(d => d.Day).Distinct().Order().ToList();
        var totalMinutes = rows.Sum(d => d.PresentSeconds) / 60;

        // Runs of consecutive days.
        int longest = 0, run = 0;
        for (var i = 0; i < seen.Count; i++)
        {
            run = i > 0 && seen[i].DayNumber - seen[i - 1].DayNumber == 1 ? run + 1 : 1;
            longest = Math.Max(longest, run);
        }
        var current = seen.Count > 0 && today.DayNumber - seen[^1].DayNumber <= 1 ? run : 0;

        var gaps = seen.Zip(seen.Skip(1), (a, b) => (double)(b.DayNumber - a.DayNumber)).Order().ToList();
        double? usualGap = gaps.Count >= 2
            ? (gaps.Count % 2 == 1 ? gaps[gaps.Count / 2] : (gaps[(gaps.Count / 2) - 1] + gaps[gaps.Count / 2]) / 2)
            : null;
        var since = Math.Max(0, today.DayNumber - lastSeen.DayNumber);

        var hourTotals = Enumerable.Range(0, 24).Select(h => grid.Sum(w => w[h])).ToList();
        var dayTotals = grid.Select(w => w.Sum()).ToList();

        return new PersonPresenceDto
        {
            DaysSeen = seen.Count,
            TotalMinutes = Math.Round(totalMinutes, 1),
            MinutesPerDaySeen = seen.Count > 0 ? Math.Round(totalMinutes / seen.Count, 1) : null,
            HourByWeekday = [.. grid.Select(w => w.Select(v => Math.Round(v, 2)).ToList())],
            BusiestHour = hourTotals.Max() > 0 ? hourTotals.IndexOf(hourTotals.Max()) : null,
            BusiestWeekday = dayTotals.Max() > 0 ? (DayOfWeek)dayTotals.IndexOf(dayTotals.Max()) : null,
            CurrentStreakDays = current,
            LongestStreakDays = longest,
            UsualGapDays = usualGap,
            DaysSinceLastSeen = since,
            Overdue = usualGap is { } g && since >= Math.Max(3, 2 * g)
        };
    }

    internal static List<PersonActivityDto> Activities(IReadOnlyList<PersonDay> rows)
    {
        var present = rows.Sum(d => d.PresentSeconds);
        var totals = rows.Aggregate(new Dictionary<string, double>(StringComparer.Ordinal), (acc, d) => PersonDay.SumSeconds(acc, d.ActivitySeconds));
        return [.. totals.OrderByDescending(kv => kv.Value).Select(kv => new PersonActivityDto
        {
            Label = kv.Key,
            Minutes = Math.Round(kv.Value / 60, 1),
            Share = present > 0 ? Math.Round(Math.Min(1, kv.Value / present), 3) : 0
        })];
    }

    internal static List<PersonCompanionDto> Companions(IReadOnlyList<PersonDay> rows, IReadOnlyList<PersonProfile> all)
    {
        var byId = all.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var totals = rows.Aggregate(new Dictionary<string, CompanyTally>(StringComparer.Ordinal), (acc, d) => PersonDay.SumCompany(acc, d.Company));
        return [.. totals
            .Where(kv => byId.ContainsKey(kv.Key) && kv.Value.Seconds > 0)
            .OrderByDescending(kv => kv.Value.Seconds)
            .Take(MaxCompanions)
            .Select(kv => new PersonCompanionDto
            {
                PersonId = kv.Key,
                DisplayName = byId[kv.Key].DisplayName,
                ThumbnailDataUrl = byId[kv.Key].ThumbnailDataUrl,
                Minutes = Math.Round(kv.Value.Seconds / 60, 1),
                DaysTogether = rows.Count(d => d.Company.ContainsKey(kv.Key)),
                SmileTogether = kv.Value.SmileCount > 0 ? Math.Round(kv.Value.SmileSum / kv.Value.SmileCount, 0) : null
            })];
    }
}
