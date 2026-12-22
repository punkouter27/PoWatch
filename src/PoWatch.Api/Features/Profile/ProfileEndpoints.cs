using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Profile;

/// <summary>Server-side account choices (retention window).</summary>
internal static class ProfileEndpoints
{
    internal static IEndpointRouteBuilder MapProfileFeature(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/profile").WithTags("Profile").RequireAuthorization();

        group.MapGet("/", async (UserId userId, IProfileStore profiles, CancellationToken ct) =>
            Results.Ok(ToDto(await profiles.GetAsync(userId, ct))))
            .WithName("GetProfile");

        group.MapPut("/", async (UpdateProfileDto request, UserId userId, IProfileStore profiles, CancellationToken ct) =>
            {
                if (request.RetentionDays is { } days && !UserProfile.RetentionChoices.Contains(days))
                    return Results.BadRequest(new { message = $"retentionDays must be one of {string.Join(", ", UserProfile.RetentionChoices)}, or null to keep everything." });

                var existing = await profiles.GetAsync(userId, ct);
                var profile = (existing ?? new UserProfile { UserId = userId }) with
                {
                    TimeZoneId = LocalDay.FindZone(request.TimeZoneId) is not null ? request.TimeZoneId : existing?.TimeZoneId,
                    RetentionDays = request.RetentionDays,
                };
                await profiles.UpsertAsync(profile, ct);
                return Results.Ok(ToDto(profile));
            })
            .WithName("UpdateProfile")
            .WithSummary("Replace the caller's retention window.");

        return app;
    }

    private static ProfileDto ToDto(UserProfile? profile) => new()
    {
        RetentionDays = profile?.RetentionDays,
        RetentionChoices = [.. UserProfile.RetentionChoices],
    };
}
