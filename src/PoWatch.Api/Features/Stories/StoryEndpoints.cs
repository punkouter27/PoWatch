using PoWatch.Api.Security;
using PoWatch.Application.Features.Stories;

namespace PoWatch.Api.Features.Stories;

internal static class StoryEndpoints
{
    internal static IEndpointRouteBuilder MapStoriesFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/sessions/{id:guid}/story", async (Guid id, bool? retell, UserId userId, StoryService stories, CancellationToken ct) =>
            {
                var story = await stories.UpdateAsync(userId, id, ct, retell: retell == true);
                return story is null ? Results.NotFound() : Results.Ok(story);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionStory")
            .WithSummary("Writes the session's ten-minute chapters that have closed and, once it has ended, the story they make; returns all of it. ?retell=true writes the story again from the session's beats.");

        app.MapGet("/api/sessions/{id:guid}/transcript", async (Guid id, UserId userId, StoryService stories, CancellationToken ct) =>
            {
                var lines = await stories.TranscriptAsync(userId, id, ct);
                return lines is null ? Results.NotFound() : Results.Ok(lines);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionTranscript")
            .WithSummary("Every line the on-device speech model heard during the session, in order.");

        app.MapGet("/api/stories/wrapped", async (string? kind, string? date, string? tz, UserId userId, WrappedService wrapped, TimeProvider time, CancellationToken ct) =>
            {
                var resolved = string.IsNullOrWhiteSpace(kind) ? "year" : kind;
                if (resolved is not ("month" or "year")) return Results.BadRequest(new { message = "kind must be month or year." });
                if (!ApiParsing.TryResolveDay(date, tz, time, out var zone, out var day))
                    return Results.BadRequest(new { message = "date must be yyyy-MM-dd." });
                return Results.Ok(await wrapped.BuildAsync(userId, resolved == "year", day, zone, ct));
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("Wrapped")
            .WithSummary("Monthly or annual PoWatch Wrapped digest: superlatives, dominant room colours and per-day palette barcode.");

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

        return app;
    }
}
