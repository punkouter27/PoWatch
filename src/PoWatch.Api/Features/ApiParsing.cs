using System.Globalization;
using PoWatch.Domain.Services;
using PoWatch.Shared.Validation;

namespace PoWatch.Api.Features;

/// <summary>How every endpoint reads a local day and a time zone from the query string.</summary>
internal static class ApiParsing
{
    public const string DayFormat = "yyyy-MM-dd";

    public static bool TryDay(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>The named zone, or UTC when it is missing or unknown.</summary>
    public static TimeZoneInfo Zone(string? id) => LocalDay.FindZone(id) ?? TimeZoneInfo.Utc;

    /// <summary>Resolves <paramref name="tz"/> and <paramref name="date"/> (defaulting to local today) into a zone and day.</summary>
    public static bool TryResolveDay(string? date, string? tz, TimeProvider time, out TimeZoneInfo zone, out DateOnly day)
    {
        zone = Zone(tz);
        if (date is null)
        {
            day = LocalDay.Today(time, zone);
            return true;
        }
        return TryDay(date, out day);
    }

    /// <summary>
    /// Null when <paramref name="value"/> passes the form's shared rules (PoWatch.Shared/Validation), else the
    /// 400 ValidationProblem listing each field's message, the same words the browser shows inline.
    /// </summary>
    public static IResult? Invalid<T>(IFormValidator<T> validator, T value)
    {
        var errors = validator.Validate(value);
        return errors.Count == 0
            ? null
            : Results.ValidationProblem(errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray()));
    }
}
