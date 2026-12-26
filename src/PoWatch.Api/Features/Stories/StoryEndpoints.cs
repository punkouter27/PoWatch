using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Stories;

namespace PoWatch.Api.Features.Stories;

internal static class StoryEndpoints
{
    internal static IEndpointRouteBuilder MapStoriesFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/sessions/{id:guid}/story", async (Guid id, bool? retell, string? style, string? length, string? room, UserId userId, StoryService stories, CancellationToken ct) =>
            {
                var story = await stories.UpdateAsync(userId, id, ct, retell: retell == true, style: style ?? "story", length: length ?? "standard", roomLabel: room);
                return story is null ? Results.NotFound() : Results.Ok(story);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionStory")
            .WithSummary("Writes the session's ten-minute chapters that have closed and, once it has ended, the story they make; returns all of it. ?retell=true writes the story again with optional style, length, and room.");

        app.MapGet("/api/sessions/{id:guid}/briefing", async (Guid id, string? style, string? length, UserId userId, StoryService stories, ISpeechSynthesizer speech, CancellationToken ct) =>
            {
                var briefing = await stories.BriefingAsync(userId, id, style ?? "story", length ?? "standard", speech, ct);
                return briefing is null ? Results.NotFound() : Results.Ok(briefing);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionBriefing")
            .WithSummary("The session's story as a short spoken audio briefing; without an Azure voice the browser reads the text.");

        app.MapGet("/api/sessions/{id:guid}/transcript", async (Guid id, UserId userId, StoryService stories, CancellationToken ct) =>
            {
                var lines = await stories.TranscriptAsync(userId, id, ct);
                return lines is null ? Results.NotFound() : Results.Ok(lines);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionTranscript")
            .WithSummary("Every line the on-device speech model heard during the session, in order.");

        app.MapGet("/api/stories/{kind}", async (string kind, string? date, string? tz, UserId userId, PeriodStoryService periods, TimeProvider time, CancellationToken ct) =>
            {
                if (kind is not ("week" or "month")) return Results.BadRequest(new { message = "kind must be week or month." });
                if (!ApiParsing.TryResolveDay(date, tz, time, out var zone, out var day))
                    return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                return Results.Ok(await periods.TellAsync(userId, kind == "month", day, zone, ct));
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("PeriodStory")
            .WithSummary("The story of the Monday-to-Sunday week or the calendar month holding a day, told from its days.");

        app.MapGet("/api/stories/{kind}/briefing", async (string kind, string? date, string? tz, string? style, string? length, UserId userId, PeriodStoryService periods, ISpeechSynthesizer speech, IUserMediaStore media, TimeProvider time, CancellationToken ct) =>
            {
                if (kind is not ("week" or "month")) return Results.BadRequest(new { message = "kind must be week or month." });
                if (!ApiParsing.TryResolveDay(date, tz, time, out var zone, out var day))
                    return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                return Results.Ok(await periods.BriefingAsync(userId, kind == "month", day, zone, style ?? "story", length ?? "standard", speech, media, ct));
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("PeriodBriefing")
            .WithSummary("The week or month story as a spoken audio briefing; without an Azure voice the browser reads the text.");

        return app;
    }
}
