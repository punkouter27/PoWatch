using PoWatch.Api.Security;
using PoWatch.Application.Features.Regulars;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Regulars;

internal static class RegularEndpoints
{
    internal static RegularDto ToDto(this Regular regular) => new()
    {
        Id = regular.Id,
        Class = regular.Class,
        DisplayName = regular.DisplayName,
        FirstSeenUtc = regular.FirstSeenUtc,
        LastSeenUtc = regular.LastSeenUtc,
        Visits = regular.Visits,
        DwellSeconds = regular.DwellSeconds
    };

    internal static IEndpointRouteBuilder MapRegularsFeature(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/regulars").WithTags("Regulars").RequireAuthorization();

        group.MapGet("/", async (UserId userId, RegularsService service, CancellationToken ct) =>
            {
                var regulars = await service.ListAsync(userId, ct);
                return Results.Ok(regulars.OrderByDescending(r => r.Visits).ThenByDescending(r => r.LastSeenUtc).Select(r => r.ToDto()).ToList());
            })
            .WithName("ListRegulars");

        group.MapPost("/observe", async (ObserveRegularRequestDto request, UserId userId, RegularsService service, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Class) || request.Class.Length > 40
                    || request.Signature.Count != RegularMatcher.SignatureBins
                    || request.Signature.Any(v => v < 0 || !float.IsFinite(v)))
                    return Results.BadRequest(new { message = $"class and a {RegularMatcher.SignatureBins}-value non-negative signature are required." });

                var observation = await service.ObserveAsync(userId, request.Class.Trim(), request.Signature, ct);
                return Results.Ok(new ObserveRegularResultDto { Regular = observation.Regular.ToDto(), IsNew = observation.IsNew });
            })
            .WithName("ObserveRegular")
            .WithSummary("Recognise a tracked person, pet or object by its look, or start a new regular (Person 4); regulars are never named.");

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
