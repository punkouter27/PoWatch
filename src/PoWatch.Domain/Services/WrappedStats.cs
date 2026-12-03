using PoWatch.Domain.Models;

namespace PoWatch.Domain.Services;

/// <summary>One observed day's dominant colour for the Wrapped barcode.</summary>
public sealed record WrappedDaySwatch(DateOnly Date, int Rgb, double Occupancy, double SecondsObserved);

/// <summary>Pure statistical summary of a month or year for PoWatch Wrapped.</summary>
public sealed record WrappedSummary(
    int DaysObserved,
    int TotalDays,
    double TotalSecondsObserved,
    long TotalVisits,
    double MeanOccupancy,
    int PeakConcurrency,
    long TotalCaptions,
    DateOnly? BusiestDay,
    double BusiestDayOccupancy,
    DateOnly? QuietestDay,
    double QuietestDayOccupancy,
    int? BusiestHour,
    string? TopObject,
    string? RarestObject,
    string? TopRegular,
    long TopRegularVisits,
    IReadOnlyList<WrappedDaySwatch> Barcode,
    IReadOnlyList<PaletteColor> TopColors);

/// <summary>
/// Pure domain calculations for Monthly and Annual "PoWatch Wrapped" digests: superlatives, peak hour,
/// top/rarest objects, top regular, and each observed day's dominant room colour for the palette barcode.
/// </summary>
public static class WrappedStats
{
    /// <summary>Neutral slate fallback when a day had ticks but no colour palette bins.</summary>
    public const int FallbackRgb = 0x64748B;

    public static WrappedSummary Summarize(
        IEnumerable<Rollup> dailyRollups,
        IEnumerable<Rollup> hourlyRollups,
        IReadOnlyDictionary<string, string> regularNames,
        TimeZoneInfo zone,
        DateOnly from,
        DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(dailyRollups);
        ArgumentNullException.ThrowIfNull(hourlyRollups);
        ArgumentNullException.ThrowIfNull(regularNames);
        ArgumentNullException.ThrowIfNull(zone);

        var totalDays = Math.Max(1, to.DayNumber - from.DayNumber + 1);

        // Merge rollups per local day in case multiple buckets map into one local calendar day.
        var byDay = new SortedDictionary<DateOnly, Rollup>();
        foreach (var r in dailyRollups)
        {
            if (r.Ticks <= 0) continue;
            var day = LocalDay.Of(r.BucketStartUtc, zone);
            if (day < from || day > to) continue;
            byDay[day] = byDay.TryGetValue(day, out var existing) ? Rollup.Merge(existing, r) : r;
        }

        if (byDay.Count == 0)
        {
            return new WrappedSummary(
                DaysObserved: 0,
                TotalDays: totalDays,
                TotalSecondsObserved: 0,
                TotalVisits: 0,
                MeanOccupancy: 0,
                PeakConcurrency: 0,
                TotalCaptions: 0,
                BusiestDay: null,
                BusiestDayOccupancy: 0,
                QuietestDay: null,
                QuietestDayOccupancy: 0,
                BusiestHour: null,
                TopObject: null,
                RarestObject: null,
                TopRegular: null,
                TopRegularVisits: 0,
                Barcode: [],
                TopColors: []);
        }

        var total = byDay.Values.Aggregate(Rollup.Empty, Rollup.Merge);

        var busiest = byDay.OrderByDescending(kv => kv.Value.OccupancyFraction)
            .ThenByDescending(kv => kv.Value.Visits)
            .ThenBy(kv => kv.Key)
            .First();

        var quietest = byDay.OrderBy(kv => kv.Value.OccupancyFraction)
            .ThenBy(kv => kv.Value.Visits)
            .ThenBy(kv => kv.Key)
            .First();

        var hourProfile = PatternStats.HourlyProfile(hourlyRollups, zone, r => r.OccupancyFraction);
        int? busiestHour = null;
        var bestHourScore = 0.0;
        for (var h = 0; h < hourProfile.Count; h++)
        {
            if (hourProfile[h] > bestHourScore)
            {
                bestHourScore = hourProfile[h];
                busiestHour = h;
            }
        }

        var classes = total.Classes
            .Where(kv => kv.Value.TicksPresent > 0)
            .OrderByDescending(kv => kv.Value.TicksPresent)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();
        var topObject = classes.Count > 0 ? classes[0].Key : null;
        var rarestObject = classes.Count > 1 ? classes[^1].Key : null;

        string? topRegular = null;
        var topRegularVisits = 0L;
        if (total.Regulars.Count > 0)
        {
            var topReg = total.Regulars
                .OrderByDescending(kv => kv.Value.Visits)
                .ThenByDescending(kv => kv.Value.DwellSeconds)
                .First();
            if (topReg.Value.Visits > 0)
            {
                topRegular = regularNames.TryGetValue(topReg.Key, out var name) ? name : topReg.Key;
                topRegularVisits = topReg.Value.Visits;
            }
        }

        var barcode = new List<WrappedDaySwatch>(byDay.Count);
        foreach (var (day, rollup) in byDay)
        {
            var dominant = EnvironmentStats.DominantColors(rollup, 1);
            var rgb = dominant.Count > 0 ? dominant[0].Rgb : FallbackRgb;
            barcode.Add(new WrappedDaySwatch(day, rgb, rollup.OccupancyFraction, rollup.Seconds));
        }

        var topColors = EnvironmentStats.DominantColors(total, 5);

        return new WrappedSummary(
            DaysObserved: byDay.Count,
            TotalDays: totalDays,
            TotalSecondsObserved: total.Seconds,
            TotalVisits: total.Visits,
            MeanOccupancy: total.OccupancyFraction,
            PeakConcurrency: total.PeakConcurrency,
            TotalCaptions: total.Captions,
            BusiestDay: busiest.Key,
            BusiestDayOccupancy: busiest.Value.OccupancyFraction,
            QuietestDay: quietest.Key,
            QuietestDayOccupancy: quietest.Value.OccupancyFraction,
            BusiestHour: busiestHour,
            TopObject: topObject,
            RarestObject: rarestObject,
            TopRegular: topRegular,
            TopRegularVisits: topRegularVisits,
            Barcode: barcode,
            TopColors: topColors);
    }
}
