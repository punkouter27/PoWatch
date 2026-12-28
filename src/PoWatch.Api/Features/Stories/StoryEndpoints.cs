using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Stories;

namespace PoWatch.Api.Features.Stories;

internal static class StoryEndpoints
{
    internal static IEndpointRouteBuilder MapStoriesFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/sessions/{id:guid}/story", async (Guid id, UserId userId, StoryService stories, CancellationToken ct) =>
            {
                var story = await stories.UpdateAsync(userId, id, ct);
                return story is null ? Results.NotFound() : Results.Ok(story);
            })
            .RequireAuthorization()
            .WithTags("Stories")
            .WithName("SessionStory")
            .WithSummary("Writes the session's ten-minute chapters that have closed and, once it has ended, the story they make; returns all of it.");

        app.MapGet("/api/sessions/{id:guid}/briefing", async (Guid id, UserId userId, StoryService stories, ISpeechSynthesizer speech, CancellationToken ct) =>
            {
                var briefing = await stories.BriefingAsync(userId, id, speech, ct);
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

        return app;
    }
}
