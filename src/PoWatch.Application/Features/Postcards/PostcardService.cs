using System.Globalization;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Alerts;
using PoWatch.Application.Features.Recaps;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Application.Features.Postcards;

/// <summary>
/// The weekly postcard: a few lines from the week's rollups and, on request, art painted by an image model
/// from those numbers alone. No camera picture, name or caption ever goes into the art prompt.
/// </summary>
public sealed class PostcardService(
    IRollupStore rollups,
    IUserMediaStore media,
    IPostcardArtist artist,
    IEmailSender email,
    AssistService assist)
{
    private static readonly string[] Animals = ["cat", "dog", "bird"];

    /// <summary>The Monday of <paramref name="day"/>'s week.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>The week's postcard; null when nothing was observed in it.</summary>
    public async Task<PostcardDto?> BuildAsync(string userId, DateOnly week, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var days = await DaysAsync(userId, week, zone, cancellationToken);
        if (days.Count == 0) return null;

        var total = Rollup.MergeAll(days);
        var busiest = days.OrderByDescending(d => d.OccupancyFraction).ThenByDescending(d => d.Visits).First();
        var lines = new List<string>
        {
            $"Watched for {TemplateRecap.Duration(TimeSpan.FromSeconds(total.Seconds))} over {days.Count} {(days.Count == 1 ? "day" : "days")}.",
            string.Create(CultureInfo.InvariantCulture, $"Someone was there {total.OccupancyFraction:P0} of the time."),
            $"{total.Visits} {(total.Visits == 1 ? "visit" : "visits")}, at most {total.PeakConcurrency} at once.",
            $"Liveliest day: {TimeZoneInfo.ConvertTime(busiest.BucketStartUtc, zone).ToString("dddd", CultureInfo.InvariantCulture)}.",
        };
        var pets = Animals.Where(total.Classes.ContainsKey).ToList();
        if (pets.Count > 0) lines.Add($"Animals dropped by: {string.Join(", ", pets)}.");

        var headline = await assist.HeadlineAsync(string.Join(' ', lines), cancellationToken)
            ?? (total.OccupancyFraction >= 0.5 ? "A busy week at home" : total.Visits > 0 ? "A gentle week with visitors" : "A quiet week");
        var painted = await media.GetAsync(userId, ArtName(week), cancellationToken) is not null;
        return new PostcardDto(week, headline, lines, painted);
    }

    /// <summary>The week's art, painting it once if asked; null when there is nothing to paint or no image model.</summary>
    public async Task<byte[]?> ArtAsync(string userId, DateOnly week, TimeZoneInfo zone, bool paint, CancellationToken cancellationToken)
    {
        if (await media.GetAsync(userId, ArtName(week), cancellationToken) is { } saved) return saved;
        if (!paint || !artist.Available) return null;

        var days = await DaysAsync(userId, week, zone, cancellationToken);
        if (days.Count == 0) return null;
        if (await artist.PaintAsync(Prompt(Rollup.MergeAll(days), days.Count), cancellationToken) is not { } png) return null;
        await media.SaveAsync(userId, ArtName(week), png, cancellationToken);
        return png;
    }

    private static string ArtName(DateOnly week) => string.Create(CultureInfo.InvariantCulture, $"postcards/{week:yyyyMMdd}.png");

    /// <summary>Emails the week's postcard; false when there is nothing to send or email is not set up.</summary>
    public async Task<bool> SendAsync(string userId, string to, DateOnly week, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        if (!email.Available || await BuildAsync(userId, week, zone, cancellationToken) is not { } card) return false;
        var picture = await ArtAsync(userId, week, zone, paint: true, cancellationToken);
        var body = $"{card.Headline}\n\n{string.Join('\n', card.Lines)}\n\nWeek of {week.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}. Turn these off in PoWatch, Journal, Postcard.";
        await email.SendAsync(to, $"PoWatch postcard: {card.Headline}", body, picture, cancellationToken);
        return true;
    }

    private async Task<List<Rollup>> DaysAsync(string userId, DateOnly week, TimeZoneInfo zone, CancellationToken cancellationToken) =>
        [.. (await rollups.GetRangeAsync(userId, RollupGrain.Day, LocalDay.Window(week, zone).StartUtc, LocalDay.Window(week.AddDays(7), zone).StartUtc, cancellationToken))
            .Where(r => r.Ticks > 0)];

    private static string Prompt(Rollup week, int days)
    {
        var mood = week.OccupancyFraction >= 0.5 ? "lively and warm, lamps glowing" : week.OccupancyFraction >= 0.15 ? "calm, late afternoon light" : "very quiet, blue dusk";
        var guests = week.Classes.ContainsKey("cat") ? " A cat naps in a patch of light." : string.Empty;
        if (week.Classes.ContainsKey("dog")) guests += " A happy dog waits by the door.";
        var doors = Math.Clamp(week.Visits, 0, 12);
        return "Vintage travel postcard illustration of a cosy room, flat screen-print colours, no people, no faces, no lettering. " +
               $"Mood: {mood}. Exactly {days} small framed suns on the wall and {doors} pairs of slippers by the door.{guests}";
    }
}
