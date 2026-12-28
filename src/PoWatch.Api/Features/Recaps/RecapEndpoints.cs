using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Recaps;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Recaps;

internal static class RecapEndpoints
{
    internal static IEndpointRouteBuilder MapRecapsFeature(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/recaps").WithTags("Recaps").RequireAuthorization();

        group.MapGet("/day/{date}", async (string date, string? tz, bool? ai, UserId userId, RecapService recaps, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(date, out var day)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                // ai=false answers straight from the template, so a page can paint before the model replies.
                var recap = await recaps.ForDayAsync(userId, day, tz, ct, useAi: ai ?? true);
                return recap is null ? Results.NotFound() : Results.Ok(recap);
            })
            .WithName("DayRecap")
            .WithSummary("A readable recap of one local day; ai=false skips the model rewrite.");

        group.MapGet("/day/{date}/briefing", async (string date, string? tz, UserId userId, RecapService recaps, ISpeechSynthesizer speech, IUserMediaStore media, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(date, out var day)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                if (await recaps.ForDayAsync(userId, day, tz, ct) is not { } recap) return Results.NotFound();

                var text = TemplateRecap.SpokenBriefing(recap);

                // The same words are only ever paid for once. Audio is too big for the answer table, so it is a blob.
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
                var name = string.Create(CultureInfo.InvariantCulture, $"{day:yyyyMMdd}/briefing-{hash}.mp3");
                var audio = await media.GetAsync(userId, name, ct);
                if (audio is null && (audio = await speech.SpeakAsync(text, ct)) is not null)
                    await media.SaveAsync(userId, name, audio, ct);
                return Results.Ok(new BriefingDto(text, audio is null ? null : $"data:audio/mpeg;base64,{Convert.ToBase64String(audio)}"));
            })
            .WithName("DayBriefing")
            .WithSummary("The day's recap as a short spoken briefing; without an Azure voice the browser reads the text.");

        return app;
    }
}
