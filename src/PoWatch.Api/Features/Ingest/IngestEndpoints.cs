using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Hybrid;
using PoWatch.Api.Features.Stats;
using PoWatch.Api.Security;
using PoWatch.Application.Features.Ingest;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;
using PoWatch.Shared.Validation;

namespace PoWatch.Api.Features.Ingest;

internal static class IngestEndpoints
{
    internal static IEndpointRouteBuilder MapIngestFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/sessions/{id:guid}/batches", async (
                Guid id,
                IngestBatchDto batch,
                UserId userId,
                IFormValidator<IngestBatchDto> validator,
                IngestService service,
                HybridCache cache,
                IHubContext<StatsHub> hub,
                TimeProvider time,
                CancellationToken ct) =>
            {

                var shapeErrors = validator.Validate(batch);
                if (shapeErrors.Count > 0)
                    return Results.BadRequest(Rejected(shapeErrors.Select(e => e.ErrorMessage)));

                var outcome = await service.IngestAsync(
                    userId,
                    id,
                    batch.BatchKey,
                    batch.Ticks.Select(t => t.ToDomain(id)).ToList(),
                    batch.Events.Select(e => e.ToDomain(id)).ToList(),
                    ct);

                if (!outcome.SessionFound) return Results.NotFound();
                if (!outcome.Accepted) return Results.BadRequest(Rejected(outcome.Errors));
                if (!outcome.Replayed)
                {
                    await cache.RemoveByTagAsync(StatsEndpoints.CacheTag(userId), ct);
                    await hub.NotifyStatsChangedAsync(userId, new StatsChangedDto
                    {
                        AtUtc = time.GetUtcNow(),
                        SessionId = id,
                        Ticks = batch.Ticks.Count,
                        Events = batch.Events.Count
                    }, ct);
                }

                return Results.Ok(new IngestBatchResultDto
                {
                    Accepted = true,
                    Replayed = outcome.Replayed,
                    Ticks = batch.Ticks.Count,
                    Events = batch.Events.Count
                });
            })
            .WithTags("Ingest")
            .RequireAuthorization()
            .WithName("IngestBatch")
            .WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024))
            .WithSummary("Store a batch of ticks and scene events; a replayed batch key is stored but not re-counted.");

        return app;
    }

    private static IngestBatchResultDto Rejected(IEnumerable<string> errors) => new() { Accepted = false, Errors = errors.ToList() };

    internal static Tick ToDomain(this TickDto dto, Guid sessionId) => new()
    {
        SessionId = sessionId,
        StartUtc = dto.StartUtc,
        DurationSeconds = dto.DurationSeconds,
        PixelSamples = dto.PixelSamples,
        DetectorSamples = dto.DetectorSamples,
        MotionMean = dto.MotionMean,
        MotionMax = dto.MotionMax,
        LuminanceMean = dto.LuminanceMean,
        SoundMean = dto.SoundMean,
        SoundMax = dto.SoundMax,
        AmbientLux = dto.AmbientLux,
        PressureHpa = dto.PressureHpa,
        DeviceMovedSeconds = dto.DeviceMovedSeconds,
        SittingSeconds = dto.SittingSeconds,
        StandingSeconds = dto.StandingSeconds,
        LyingSeconds = dto.LyingSeconds,
        Palette = dto.Palette,
        MotionGrid = dto.MotionGrid,
        PresenceGrid = dto.PresenceGrid,
        Classes = dto.Classes.ToDictionary(kv => kv.Key, kv => new ClassCount(kv.Value.Max, kv.Value.Mean), StringComparer.Ordinal),
        ActiveTrackIds = dto.ActiveTrackIds
    };

    internal static SceneEvent ToDomain(this SceneEventDto dto, Guid sessionId) => new()
    {
        SessionId = sessionId,
        AtUtc = dto.AtUtc,
        Kind = Enum.Parse<SceneEventKind>(dto.Kind, ignoreCase: true),
        TrackId = dto.TrackId,
        Class = dto.Class,
        Edge = string.IsNullOrWhiteSpace(dto.Edge) ? FrameEdge.None : Enum.Parse<FrameEdge>(dto.Edge, ignoreCase: true),
        Text = dto.Text,
        Score = dto.Score,
        DwellSeconds = dto.DwellSeconds,
        ImagePath = dto.ImagePath,
        RegularId = dto.RegularId
    };
}

/// <summary>Shape checks that must pass before the batch can be mapped; domain invariants are checked after.</summary>
internal sealed class IngestBatchValidator : IFormValidator<IngestBatchDto>
{
    public IReadOnlyList<FieldError> Validate(IngestBatchDto batch)
    {
        List<FieldError>? errors = null;
        if (batch.BatchKey == Guid.Empty)
            (errors ??= []).Add(new(nameof(IngestBatchDto.BatchKey), "'Batch Key' must not be empty."));
        if (batch.Ticks.Count > IngestBatchDto.MaxTicks)
            (errors ??= []).Add(new(nameof(IngestBatchDto.Ticks), $"A batch holds at most {IngestBatchDto.MaxTicks} ticks."));
        if (batch.Events.Count > IngestBatchDto.MaxEvents)
            (errors ??= []).Add(new(nameof(IngestBatchDto.Events), $"A batch holds at most {IngestBatchDto.MaxEvents} events."));

        foreach (var x in batch.Events)
        {
            if (!(Enum.TryParse<SceneEventKind>(x.Kind, ignoreCase: true, out var kind) && Enum.IsDefined(kind)))
                (errors ??= []).Add(new(nameof(SceneEventDto.Kind), $"Unknown event kind '{x.Kind}'."));
            // Caption and moment text later reaches the recap prompt; nothing sensing produces is longer.
            if (x.Text is { Length: > SceneEventDto.MaxTextLength })
                (errors ??= []).Add(new(nameof(SceneEventDto.Text), $"Text must be at most {SceneEventDto.MaxTextLength} characters."));
            if (x.Class is { Length: > SceneEventDto.MaxNameLength })
                (errors ??= []).Add(new(nameof(SceneEventDto.Class), $"Class must be at most {SceneEventDto.MaxNameLength} characters."));
            if (x.TrackId is { Length: > SceneEventDto.MaxNameLength })
                (errors ??= []).Add(new(nameof(SceneEventDto.TrackId), $"TrackId must be at most {SceneEventDto.MaxNameLength} characters."));
            if (x.RegularId is { Length: > SceneEventDto.MaxNameLength })
                (errors ??= []).Add(new(nameof(SceneEventDto.RegularId), $"RegularId must be at most {SceneEventDto.MaxNameLength} characters."));
            if (x.ImagePath is { Length: > SceneEventDto.MaxTextLength })
                (errors ??= []).Add(new(nameof(SceneEventDto.ImagePath), $"ImagePath must be at most {SceneEventDto.MaxTextLength} characters."));
            if (!string.IsNullOrWhiteSpace(x.Edge) && !(Enum.TryParse<FrameEdge>(x.Edge, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)))
                (errors ??= []).Add(new(nameof(SceneEventDto.Edge), $"Unknown frame edge '{x.Edge}'."));
        }

        return errors ?? (IReadOnlyList<FieldError>)[];
    }
}
