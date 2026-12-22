using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PoWatch.Application.Contracts;

namespace PoWatch.Infrastructure.Runtime;

/// <summary>Open-Meteo (free, no key): a city name to coordinates, then daily weather. Only the city leaves the server.</summary>
public sealed class OpenMeteoWeather(HttpClient http, ILogger<OpenMeteoWeather> logger) : IWeatherSource
{
    public async Task<(string Place, IReadOnlyList<WeatherDay> Days)?> RecentAsync(string city, int days, CancellationToken cancellationToken)
    {
        try
        {
            using var places = JsonDocument.Parse(await http.GetStringAsync(
                $"https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&name={Uri.EscapeDataString(city)}", cancellationToken));
            if (!places.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return null;
            var place = results[0];
            var latitude = place.GetProperty("latitude").GetDouble();
            var longitude = place.GetProperty("longitude").GetDouble();
            var name = place.GetProperty("name").GetString() ?? city;
            if (place.TryGetProperty("country_code", out var country)) name = $"{name}, {country.GetString()}";

            var url = string.Create(CultureInfo.InvariantCulture,
                $"https://api.open-meteo.com/v1/forecast?latitude={latitude:0.00}&longitude={longitude:0.00}&daily=precipitation_sum,temperature_2m_max,daylight_duration&past_days={Math.Clamp(days, 1, 92)}&forecast_days=1&timezone=auto");
            using var weather = JsonDocument.Parse(await http.GetStringAsync(url, cancellationToken));
            var daily = weather.RootElement.GetProperty("daily");
            var time = daily.GetProperty("time");
            var list = new List<WeatherDay>(time.GetArrayLength());
            for (var i = 0; i < time.GetArrayLength(); i++)
            {
                if (Value(daily, "precipitation_sum", i) is not { } rain || Value(daily, "temperature_2m_max", i) is not { } warm
                    || Value(daily, "daylight_duration", i) is not { } light) continue;
                list.Add(new WeatherDay(DateOnly.ParseExact(time[i].GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), rain, warm, light / 3600));
            }
            return (name, list);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            logger.LogWarning(ex, "Open-Meteo did not answer.");
            return null;
        }
    }

    private static double? Value(JsonElement daily, string name, int index) =>
        daily.GetProperty(name)[index] is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;
}
