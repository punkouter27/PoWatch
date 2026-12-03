using System.Globalization;
using System.Text.Json;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Sessions;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Application.Features.Stories;

/// <summary>
/// Builds a Monthly or Annual "PoWatch Wrapped" digest from day/hour rollups, regulars and
/// opted-in session desk/posture summaries. Purely computed on read; nothing extra is persisted.
/// </summary>
public sealed class WrappedService(
    IRollupStore rollups,
    IRegularStore regulars,
    SessionService sessions)
{
    public async Task<WrappedDto> BuildAsync(string userId, bool year, DateOnly anyDay, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(zone);

        var from = year ? new DateOnly(anyDay.Year, 1, 1) : new DateOnly(anyDay.Year, anyDay.Month, 1);
        var to = year ? new DateOnly(anyDay.Year, 12, 31) : from.AddMonths(1).AddDays(-1);

        var fromUtc = LocalDay.Window(from, zone).StartUtc;
        var toUtc = LocalDay.Window(to, zone).EndUtc;

        var daysTask = rollups.GetRangeAsync(userId, RollupGrain.Day, fromUtc, toUtc, cancellationToken);
        var hoursTask = rollups.GetRangeAsync(userId, RollupGrain.Hour, fromUtc, toUtc, cancellationToken);
        var regularsTask = regulars.ListAsync(userId, cancellationToken);
        var sessionsTask = sessions.ListBetweenAsync(userId, fromUtc, toUtc, cancellationToken);
        await Task.WhenAll(daysTask, hoursTask, regularsTask, sessionsTask);

        var regularNames = regularsTask.Result.ToDictionary(r => r.Id, r => r.DisplayName, StringComparer.Ordinal);
        var stats = WrappedStats.Summarize(daysTask.Result, hoursTask.Result, regularNames, zone, from, to);

        // Pull opted-in desk focus stretch and upright posture scores from the period's sessions.
        double? longestFocus = null;
        var postureWeighted = 0.0;
        var postureWeight = 0.0;

        foreach (var session in sessionsTask.Result)
        {
            if (ParseSummary(session.SummaryJson) is not { } summary) continue;
            if (summary.Desk is { LongestFocusSeconds: >= 1 } desk)
                longestFocus = Math.Max(longestFocus ?? 0, desk.LongestFocusSeconds);
            if (summary.Bodies is { PostureScore: { } score } bodies)
            {
                var weight = Math.Max(1.0, bodies.ObservedSeconds);
                postureWeighted += score * weight;
                postureWeight += weight;
            }
        }

        double? meanPosture = postureWeight > 0 ? Math.Round(postureWeighted / postureWeight, 1) : null;

        var title = year
            ? $"{from.Year} Wrapped"
            : $"{from.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} Wrapped";

        var superlatives = BuildSuperlatives(stats, longestFocus, meanPosture);

        return new WrappedDto
        {
            Kind = year ? "year" : "month",
            Title = title,
            From = from,
            To = to,
            DaysObserved = stats.DaysObserved,
            TotalDays = stats.TotalDays,
            TotalSecondsObserved = stats.TotalSecondsObserved,
            TotalVisits = stats.TotalVisits,
            MeanOccupancy = stats.MeanOccupancy,
            PeakConcurrency = stats.PeakConcurrency,
            TotalCaptions = stats.TotalCaptions,
            BusiestDay = stats.BusiestDay,
            BusiestDayOccupancy = stats.BusiestDayOccupancy,
            QuietestDay = stats.QuietestDay,
            QuietestDayOccupancy = stats.QuietestDayOccupancy,
            BusiestHour = stats.BusiestHour,
            TopObject = stats.TopObject,
            RarestObject = stats.RarestObject,
            TopRegular = stats.TopRegular,
            TopRegularVisits = stats.TopRegularVisits,
            LongestFocusSeconds = longestFocus,
            MeanPostureScore = meanPosture,
            Superlatives = superlatives,
            PaletteBarcode = stats.Barcode.Select(b => new WrappedDayColorDto
            {
                Date = b.Date,
                Rgb = b.Rgb,
                Hex = $"#{b.Rgb:x6}",
                ColorName = ColorNamer.Describe(b.Rgb),
                Occupancy = b.Occupancy,
                SecondsObserved = b.SecondsObserved
            }).ToList(),
            TopColors = stats.TopColors.Select(c => new PaletteColorDto
            {
                Rgb = c.Rgb,
                Share = c.Share
            }).ToList()
        };
    }

    private static List<WrappedSuperlativeDto> BuildSuperlatives(WrappedSummary stats, double? longestFocus, double? meanPosture)
    {
        var list = new List<WrappedSuperlativeDto>();
        if (stats.BusiestDay is { } busiest)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Busiest day",
                Value = busiest.ToString("ddd d MMM", CultureInfo.InvariantCulture),
                Detail = $"{stats.BusiestDayOccupancy:P0} occupied"
            });
        }

        if (stats.QuietestDay is { } quietest && stats.DaysObserved > 1)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Quietest day",
                Value = quietest.ToString("ddd d MMM", CultureInfo.InvariantCulture),
                Detail = $"{stats.QuietestDayOccupancy:P0} occupied"
            });
        }

        if (stats.BusiestHour is { } hour)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Peak hour",
                Value = $"{hour:00}:00–{(hour + 1) % 24:00}:00",
                Detail = "Most active time of day"
            });
        }

        if (stats.TopRegular is { } regular)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Top regular",
                Value = regular,
                Detail = $"{stats.TopRegularVisits} visit{(stats.TopRegularVisits == 1 ? null : "s")}"
            });
        }

        if (stats.TopObject is { } topObj)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Most spotted",
                Value = topObj,
                Detail = stats.RarestObject is { } rare ? $"Rarest: {rare}" : "Most frequent object"
            });
        }

        if (longestFocus is { } focus)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Longest focus",
                Value = FormatDuration(focus),
                Detail = meanPosture is { } p ? $"Avg {p:0}% upright posture" : "Opted-in desk history"
            });
        }
        else if (meanPosture is { } posture)
        {
            list.Add(new WrappedSuperlativeDto
            {
                Label = "Avg upright",
                Value = $"{posture:0}%",
                Detail = "Across sessions with posture on"
            });
        }

        return list;
    }

    private static string FormatDuration(double seconds)
    {
        var total = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (total.TotalHours >= 1) return $"{(int)total.TotalHours}h {total.Minutes}m";
        if (total.TotalMinutes >= 1) return $"{total.Minutes}m {total.Seconds}s";
        return $"{(int)Math.Round(seconds)}s";
    }

    private static SessionSummaryDto? ParseSummary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, AiReplyJson.Default.SessionSummaryDto);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
