using PoWatch.Api.Security;
using PoWatch.Application.Features.Weather;

namespace PoWatch.Api.Features.Weather;

/// <summary>Weather context from Open-Meteo: place search, and a year of days at the caller's place.</summary>
internal static class WeatherEndpoints
{
    internal static IEndpointRouteBuilder MapWeatherFeature(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Weather").RequireAuthorization();

        group.MapGet("/places", async (string? q, WeatherService weather, CancellationToken ct) =>
            {
                var query = q is { Length: > 100 } ? q[..100] : (q ?? string.Empty);
                return Results.Ok(await weather.SearchAsync(query, ct));
            })
            .WithName("SearchPlaces")
            .WithSummary("Places matching a name, for picking where the weather comes from.");

        group.MapGet("/weather/year", async (string? tz, UserId userId, WeatherService weather, CancellationToken ct) =>
            {
                return Results.Ok(await weather.YearAsync(userId, tz, ct));
            })
            .WithName("WeatherYear")
            .WithSummary("Daily weather at the caller's place for the last year, and how wet days compare with dry ones.");

        return app;
    }
}
