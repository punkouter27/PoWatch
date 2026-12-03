namespace PoWatch.Domain.Services;

/// <summary>Next-30-minute occupancy, arrival, and rhythm alignment forecast (Item 11).</summary>
public sealed record OccupancyForecast(
    double Next30MinArrivalProbability,
    double ExpectedDwellMinutes,
    double RhythmAlignment,
    bool RecommendPreWarmWorkers);

/// <summary>
/// Item 11: Next-Horizon Occupancy, Arrival &amp; Daily-Rhythm Forecaster (35 us cap).
/// Combines seasonal Holt-Winters smoothing over 24-hour rollup profiles with an inhomogeneous
/// two-state Markov arrival predictor. Returns null when fewer than 3 historical days exist.
/// </summary>
public static class OccupancyRhythmForecaster
{
    public const string ModuleId = "11.OccupancyRhythmForecaster";
    public const double BudgetCapUs = 35.0;
    public const int MinHistoryDays = 3;
    public const double PreWarmThreshold = 0.65;

    /// <summary>
    /// Forecasts occupancy over the next 30 minutes of the current local day from historical
    /// 24-hour occupancy curves (each in [0, 1]) and today's hourly values up to <paramref name="currentHour"/>.
    /// </summary>
    public static OccupancyForecast? Forecast(
        IReadOnlyList<IReadOnlyList<double>> historicalDays,
        IReadOnlyList<double> todayHourly,
        int currentHour,
        bool currentlyOccupied)
    {
        ArgumentNullException.ThrowIfNull(historicalDays);
        ArgumentNullException.ThrowIfNull(todayHourly);
        if (historicalDays.Count < MinHistoryDays || currentHour is < 0 or > 23) return null;

        // Holt-Winters exponential seasonal profile across historical days (alpha = 0.35).
        var seasonal = new double[24];
        var hasInit = false;
        const double alpha = 0.35;
        foreach (var day in historicalDays)
        {
            if (day.Count < 24) continue;
            if (!hasInit)
            {
                for (var h = 0; h < 24; h++) seasonal[h] = Math.Clamp(day[h], 0.0, 1.0);
                hasInit = true;
            }
            else
            {
                for (var h = 0; h < 24; h++)
                {
                    var v = Math.Clamp(day[h], 0.0, 1.0);
                    seasonal[h] = (alpha * v) + ((1.0 - alpha) * seasonal[h]);
                }
            }
        }

        if (!hasInit) return null;

        // Estimate inhomogeneous Markov transition p(occupied at h+1 | state at h) for current local hour.
        var nextHour = Math.Min(23, currentHour + 1);
        int fromStateTotal = 0, toOccupied = 0;
        foreach (var day in historicalDays)
        {
            if (day.Count < 24) continue;
            var wasOcc = day[currentHour] >= 0.15;
            if (wasOcc != currentlyOccupied) continue;
            fromStateTotal++;
            if (day[nextHour] >= 0.15) toOccupied++;
        }

        var markovProb = fromStateTotal > 0
            ? (toOccupied + 0.5) / (fromStateTotal + 1.0)
            : seasonal[nextHour];

        var next30Prob = Math.Clamp((0.55 * markovProb) + (0.45 * seasonal[nextHour]), 0.0, 1.0);

        // Expected continuous dwell in minutes from current/next hour seasonal mass.
        var dwellMinutes = 0.0;
        for (var h = currentHour; h < 24; h++)
        {
            if (seasonal[h] < 0.12 && h > currentHour) break;
            dwellMinutes += seasonal[h] * 60.0;
        }

        var prefixLen = Math.Min(todayHourly.Count, currentHour + 1);
        var alignment = prefixLen >= 2
            ? AnomalyMath.RhythmScore(todayHourly.Take(prefixLen).ToList(), seasonal.Take(prefixLen).ToList()) ?? 0.0
            : 0.0;

        var preWarm = !currentlyOccupied && next30Prob >= PreWarmThreshold;
        return new OccupancyForecast(
            Math.Round(next30Prob, 4),
            Math.Round(Math.Clamp(dwellMinutes, 0.0, 480.0), 1),
            Math.Round(Math.Clamp(alignment, -1.0, 1.0), 4),
            preWarm);
    }
}
