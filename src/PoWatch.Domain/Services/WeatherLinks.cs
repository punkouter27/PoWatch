namespace PoWatch.Domain.Services;

/// <summary>One observed day beside its weather.</summary>
public sealed record WeatherSample(double RainMm, double MaxTempC, double DaylightHours, double Occupancy, double VisitsPerHour);

/// <summary>Which way the room went with the weather. Plain comparisons of two groups of days: a link, not a cause.</summary>
public static class WeatherLinks
{
    /// <summary>Each side of a comparison needs this many days.</summary>
    public const int MinDays = 3;

    /// <summary>A smaller relative difference than this is noise and is not reported.</summary>
    public const double MinDifference = 0.15;

    public static IReadOnlyList<string> Find(IReadOnlyList<WeatherSample> days)
    {
        ArgumentNullException.ThrowIfNull(days);
        if (days.Count < MinDays * 2) return [];

        var warm = Median(days.Select(d => d.MaxTempC));
        var light = Median(days.Select(d => d.DaylightHours));
        var splits = new (string Name, string Other, Func<WeatherSample, bool> Is)[]
        {
            ("Rainy days", "dry days", d => d.RainMm >= 1),
            ("Warmer days", "cooler days", d => d.MaxTempC > warm),
            ("Longer-daylight days", "shorter ones", d => d.DaylightHours > light),
        };

        var findings = new List<string>();
        foreach (var (name, other, isIn) in splits)
        {
            var inside = days.Where(isIn).ToList();
            var outside = days.Where(d => !isIn(d)).ToList();
            if (inside.Count < MinDays || outside.Count < MinDays) continue;
            Add(findings, name, other, "the room was in use", inside.Average(d => d.Occupancy), outside.Average(d => d.Occupancy));
            Add(findings, name, other, "there were visits", inside.Average(d => d.VisitsPerHour), outside.Average(d => d.VisitsPerHour));
        }
        return findings;
    }

    private static void Add(List<string> findings, string name, string other, string what, double inside, double outside)
    {
        if (outside <= 0) return;
        var difference = (inside - outside) / outside;
        if (Math.Abs(difference) < MinDifference) return;
        findings.Add($"{name}: {what} {Math.Abs(difference):P0} {(difference > 0 ? "more" : "less")} than on {other}.");
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
