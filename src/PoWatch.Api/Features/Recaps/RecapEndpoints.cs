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

        group.MapGet("/session/{id:guid}.pdf", async (Guid id, UserId userId, RecapService recaps, ISessionRepository sessions, ILogger<Program> logger, CancellationToken ct) =>
            {
                if (await sessions.GetAsync(userId, id, ct) is not { } session) return Results.NotFound();
                var recap = await recaps.ForSessionAsync(userId, id, ct);
                return recap is null ? Results.NotFound() : Pdf(recap, session.TimeZone, $"PoWatch-session-{SessionDto.Tag(id)[1..]}.pdf", logger);
            })
            .WithName("SessionRecapPdf")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/day/{date}", async (string date, string? tz, bool? ai, string? style, string? length, string? room, UserId userId, RecapService recaps, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(date, out var day)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                // ai=false answers straight from the template, so a page can paint before the model replies.
                var recap = await recaps.ForDayAsync(userId, day, tz, ct, useAi: ai ?? true, style: style ?? "story", length: length ?? "standard", roomLabel: room);
                return recap is null ? Results.NotFound() : Results.Ok(recap);
            })
            .WithName("DayRecap")
            .WithSummary("A readable recap of one local day; ai=false skips the model rewrite. style=story|coach|concise|nature|noir|sports. length=quick|standard|full.");

        group.MapGet("/day/{date}/briefing", async (string date, string? tz, string? style, string? length, string? room, UserId userId, RecapService recaps, ISpeechSynthesizer speech, IUserMediaStore media, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(date, out var day)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                var effectiveStyle = style ?? "story";
                var effectiveLength = length ?? "standard";
                if (await recaps.ForDayAsync(userId, day, tz, ct, style: effectiveStyle, length: effectiveLength, roomLabel: room) is not { } recap) return Results.NotFound();

                var text = TemplateRecap.SpokenBriefing(recap, length: effectiveLength);

                // The same words+voice+length are only ever paid for once. Audio is too big for the answer table, so it is a blob.
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{effectiveStyle}|{effectiveLength}|{text}")))[..16];
                var name = string.Create(CultureInfo.InvariantCulture, $"{day:yyyyMMdd}/briefing-{hash}.mp3");
                var audio = await media.GetAsync(userId, name, ct);
                if (audio is null && (audio = await speech.SpeakAsync(text, ct, effectiveStyle)) is not null)
                    await media.SaveAsync(userId, name, audio, ct);
                return Results.Ok(new BriefingDto(text, audio is null ? null : $"data:audio/mpeg;base64,{Convert.ToBase64String(audio)}"));
            })
            .WithName("DayBriefing")
            .WithSummary("The day's recap as a short spoken briefing; without an Azure voice the browser reads the text.");

        group.MapGet("/day/{date}.pdf", async (string date, string? tz, UserId userId, RecapService recaps, ILogger<Program> logger, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(date, out var day)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                var recap = await recaps.ForDayAsync(userId, day, tz, ct);
                return recap is null ? Results.NotFound() : Pdf(recap, ApiParsing.Zone(tz), $"PoWatch-{day:yyyy-MM-dd}.pdf", logger);
            })
            .WithName("DayRecapPdf")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static IResult Pdf(RecapDto recap, TimeZoneInfo zone, string fileName, ILogger logger)
    {
        try
        {
            return Results.File(RecapReportRenderer.Render(recap, zone), "application/pdf", fileName);
        }
        catch (RecapReportRenderer.RendererUnavailableException ex)
        {
            logger.LogError(ex, "Recap PDF renderer unavailable.");
            return Results.Problem(title: "The PDF could not be generated on this server.", detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
