using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Postcards;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Postcards;

/// <summary>The weekly postcard: read it, paint it, email it to yourself, or ask for one every Monday.</summary>
internal static class PostcardEndpoints
{
    internal static IEndpointRouteBuilder MapPostcardsFeature(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/postcard").WithTags("Postcard").RequireAuthorization();

        group.MapGet("/", async (string? date, string? tz, UserId userId, PostcardService postcards, TimeProvider time, CancellationToken ct) =>
            {
                if (!Week(date, tz, time, out var week, out var zone)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                // An empty week is an ordinary answer, not a missing page the browser would log as an error.
                return await postcards.BuildAsync(userId, week, zone, ct) is { } card ? Results.Ok(card) : Results.NoContent();
            })
            .WithName("Postcard")
            .WithSummary("The week's postcard holding a date (default: today).");

        group.MapGet("/art", async (string? date, string? tz, UserId userId, PostcardService postcards, TimeProvider time, CancellationToken ct) =>
            {
                if (!Week(date, tz, time, out var week, out var zone)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                return await postcards.ArtAsync(userId, week, zone, paint: false, ct) is { } png ? Results.File(png, "image/png") : Results.NotFound();
            })
            .WithName("PostcardArt");

        group.MapPost("/art", async (string? date, string? tz, UserId userId, PostcardService postcards, TimeProvider time, CancellationToken ct) =>
            {
                if (!Week(date, tz, time, out var week, out var zone)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                return await postcards.ArtAsync(userId, week, zone, paint: true, ct) is null
                    ? Results.Problem(title: "The art could not be painted on this server.", statusCode: StatusCodes.Status503ServiceUnavailable)
                    : Results.NoContent();
            })
            .WithName("PaintPostcard")
            .WithSummary("Paint the week's art once, from its numbers only.");

        group.MapPost("/send", async (string? date, string? tz, HttpContext http, UserId userId, PostcardService postcards, TimeProvider time, CancellationToken ct) =>
            {
                if (!Week(date, tz, time, out var week, out var zone)) return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                if (CurrentUser.Email(http.User) is not { } to) return Results.BadRequest(new { message = "Your sign-in has no email address." });
                return await postcards.SendAsync(userId, to, week, zone, ct)
                    ? Results.Accepted()
                    : Results.Problem(title: "Email is not set up on this server, or there is nothing to send.", statusCode: StatusCodes.Status503ServiceUnavailable);
            })
            .WithName("SendPostcard");

        group.MapGet("/settings", async (HttpContext http, UserId userId, IProfileStore profiles, IEmailSender email, CancellationToken ct) =>
            {
                var saved = (await profiles.GetAsync(userId, ct))?.PostcardEmail;
                return Results.Ok(new PostcardSettingsDto(saved is not null, saved ?? CurrentUser.Email(http.User), email.Available));
            })
            .WithName("PostcardSettings");

        group.MapPut("/settings", async (PostcardSettingsDto request, string? tz, HttpContext http, UserId userId, IProfileStore profiles, IEmailSender email, CancellationToken ct) =>
            {
                // Only ever the address the sign-in carried: the app cannot be used to mail anyone else.
                var own = CurrentUser.Email(http.User);
                if (request.Weekly && own is null) return Results.BadRequest(new { message = "Your sign-in has no email address." });
                var existing = await profiles.GetAsync(userId, ct) ?? new UserProfile { UserId = userId };
                await profiles.UpsertAsync(existing with
                {
                    PostcardEmail = request.Weekly ? own : null,
                    TimeZoneId = LocalDay.FindZone(tz) is not null ? tz : existing.TimeZoneId,
                }, ct);
                return Results.Ok(new PostcardSettingsDto(request.Weekly, own, email.Available));
            })
            .WithName("UpdatePostcardSettings");

        return app;
    }

    private static bool Week(string? date, string? tz, TimeProvider time, out DateOnly week, out TimeZoneInfo zone)
    {
        zone = ApiParsing.Zone(tz);
        var day = LocalDay.Today(time, zone);
        week = default;
        if (date is not null && !ApiParsing.TryDay(date, out day)) return false;
        week = PostcardService.WeekOf(day);
        return true;
    }
}
