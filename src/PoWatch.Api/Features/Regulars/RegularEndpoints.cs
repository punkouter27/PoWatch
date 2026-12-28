using PoWatch.Api.Security;
using PoWatch.Application.Features.Regulars;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Regulars;

internal static class RegularEndpoints
{
    internal static IEndpointRouteBuilder MapRegularsFeature(this IEndpointRouteBuilder app)
    {
        var people = app.MapGroup("/api/people").WithTags("People").RequireAuthorization();

        people.MapGet("/", async (UserId userId, PersonProfileService service, CancellationToken ct) =>
                Results.Ok(await service.ListAsync(userId, ct)))
            .WithName("ListPeople")
            .WithSummary("Anonymous face-matched person profiles and their carried-over face & body appearance stats.");

        people.MapPost("/observe", async (ObservePersonRequestDto request, UserId userId, PersonProfileService service, CancellationToken ct) =>
            {
                if (request.Descriptor.Count is < 2 or > 1024 || request.Descriptor.Any(v => !float.IsFinite(v)))
                    return Results.BadRequest(new { message = "A finite face descriptor (2–1024 floats) is required." });

                return Results.Ok(await service.ObserveAsync(userId, request, ct));
            })
            .WithName("ObservePerson")
            .WithSummary("Match a face descriptor across sessions in Azure Table Storage and fold in face/body appearance stats.");

        people.MapGet("/suggestions", async (UserId userId, PersonHistoryService service, CancellationToken ct) =>
                Results.Ok(await service.SuggestionsAsync(userId, ct)))
            .WithName("SuggestPersonMerges")
            .WithSummary("Pairs of people who look alike and were never in view together: possible duplicates to merge.");

        people.MapGet("/{id}/history", async (string id, int? days, string? tz, UserId userId, PersonHistoryService service, CancellationToken ct) =>
            {
                var history = await service.HistoryAsync(userId, id, days ?? PersonHistoryService.DefaultDays, ApiParsing.Zone(tz), ct);
                return history is null ? Results.NotFound() : Results.Ok(history);
            })
            .WithName("GetPersonHistory")
            .WithSummary("One person's daily trends, days off their usual, presence pattern, activities and company.");

        people.MapPut("/{id}/name", async (string id, RenamePersonRequestDto request, UserId userId, PersonProfileService service, CancellationToken ct) =>
            {
                var updated = await service.RenameAsync(userId, id, request.Name, ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            })
            .WithName("RenamePerson")
            .WithSummary("Assign a real name (or clear back to Person #N) for an identified person.");

        people.MapPost("/{sourceId}/merge/{targetId}", async (string sourceId, string targetId, UserId userId, PersonProfileService service, CancellationToken ct) =>
            {
                var merged = await service.MergeAsync(userId, sourceId, targetId, ct);
                return merged is null ? Results.BadRequest(new { message = "Two distinct existing people are required to merge." }) : Results.Ok(merged);
            })
            .WithName("MergePeople")
            .WithSummary("Merge two duplicate person entries into one.");

        people.MapDelete("/{id}", async (string id, UserId userId, PersonProfileService service, CancellationToken ct) =>
            await service.DeleteAsync(userId, id, ct) ? Results.NoContent() : Results.NotFound())
            .WithName("DeletePerson")
            .WithSummary("Delete an identified person profile.");

        return app;
    }
}
