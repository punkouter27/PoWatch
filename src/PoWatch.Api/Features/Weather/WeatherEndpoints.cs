using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Weather;

/// <summary>Weather and daylight at a city the user names, beside what was observed on the same days.</summary>
internal static class WeatherEndpoints
{
    private const int LookBackDays = 60;

    internal static IEndpointRouteBuilder MapWeatherFeature(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/stats/weather", async (string? city, string? tz, UserId userId, IWeatherSource weather, IRollupStore rollups, TimeProvider time, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(city) || city.Length > 80) return Results.BadRequest(new { message = "city is required, at most 80 characters." });
                if (await weather.RecentAsync(city.Trim(), LookBackDays, ct) is not var (place, days))
                    return Results.Ok(new WeatherLinksDto(city.Trim(), 0, [], "That city was not found, or the weather service did not answer."));

                var zone = ApiParsing.Zone(tz);
                var today = LocalDay.Today(time, zone);
                var observed = (await rollups.GetRangeAsync(userId, RollupGrain.Day,
                        LocalDay.Window(today.AddDays(-LookBackDays), zone).StartUtc, LocalDay.Window(today, zone).StartUtc, ct))
                    .Where(r => r.Ticks > 0 && r.Seconds > 0)
                    .GroupBy(r => LocalDay.Of(r.BucketStartUtc, zone))
                    .ToDictionary(g => g.Key, g => Rollup.MergeAll(g));

                var samples = days.Where(d => observed.ContainsKey(d.Date)).Select(d =>
                {
                    var seen = observed[d.Date];
                    return new WeatherSample(d.RainMm, d.MaxTempC, d.DaylightHours, seen.OccupancyFraction, seen.Visits / (seen.Seconds / 3600));
                }).ToList();

                var findings = WeatherLinks.Find(samples);
                var message = samples.Count < WeatherLinks.MinDays * 2 ? $"{samples.Count} observed days so far; links show from {WeatherLinks.MinDays * 2}."
                    : findings.Count == 0 ? "No clear link between the weather and the room yet."
                    : null;
                return Results.Ok(new WeatherLinksDto(place, samples.Count, [.. findings], message));
            })
            .WithTags("Stats")
            .RequireAuthorization()
            .WithName("WeatherLinks")
            .WithSummary("How weather and daylight at a city went with occupancy and visits over the last 60 days.");

        return app;
    }
}
