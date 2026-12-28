using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Recaps;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Snapshots;

internal static class SnapshotEndpoints
{
    internal static IEndpointRouteBuilder MapSnapshotsFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/snapshots", async (string? day, UserId userId, ISnapshotStore store, TimeProvider time, CancellationToken ct) =>
            {
                if (!ApiParsing.TryDay(day, out var localDay))
                    return Results.BadRequest(new { message = "day must be yyyy-MM-dd (the browser's local date)." });
                var todayUtc = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
                if (localDay < todayUtc.AddDays(-1) || localDay > todayUtc.AddDays(1))
                    return Results.BadRequest(new { message = "day must be within one day of today (UTC)." });

                var upload = await store.CreateUploadAsync(userId, localDay, ct);
                return upload is null
                    ? Results.Problem($"Today's snapshot cap ({ISnapshotStore.DailyCap}) is reached.", statusCode: StatusCodes.Status429TooManyRequests)
                    : Results.Ok(new SnapshotUploadDto { Path = upload.Path, UploadUrl = upload.UploadUrl.ToString() });
            })
            .WithTags("Snapshots")
            .RequireAuthorization()
            .WithName("CreateSnapshotUpload")
            .WithSummary("A short-lived, write-only link for one highlight snapshot under the caller's own prefix.");

        app.MapGet("/api/snapshots/file", async (string? path, UserId userId, ISnapshotStore store, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(path)) return Results.BadRequest();
                var bytes = await store.ReadAsync(userId, path, ct);
                return bytes is null ? Results.NotFound() : Results.File(bytes, "image/jpeg");
            })
            .WithTags("Snapshots")
            .RequireAuthorization()
            .WithName("GetSnapshotFile")
            .WithSummary("Same-origin snapshot read for on-device 3D hologram depth estimation.");

        app.MapGet("/api/sessions/{id:guid}/moments", async (
                Guid id,
                UserId userId,
                ISessionRepository sessions,
                RecapService recaps,
                CancellationToken ct) =>
            {
                if (await sessions.GetAsync(userId, id, ct) is not { } session) return Results.NotFound();
                return Results.Ok(await recaps.MomentsAsync(userId, session, ct));
            })
            .WithTags("Sessions")
            .RequireAuthorization()
            .WithName("SessionMoments")
            .WithSummary("A session's notable moments, best first, with snapshot links where one was kept.");

        return app;
    }
}
