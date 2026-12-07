using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Api.Features.Profile;

/// <summary>Server-side account choices (retention window and Live layout).</summary>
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
                var profile = new UserProfile
                {
                    UserId = userId,
                    TimeZoneId = LocalDay.FindZone(request.TimeZoneId) is not null ? request.TimeZoneId : existing?.TimeZoneId,
                    RetentionDays = request.RetentionDays,
                };
                await profiles.UpsertAsync(profile, ct);
                return Results.Ok(ToDto(profile));
            })
            .WithName("UpdateProfile")
            .WithSummary("Replace the caller's retention window.");

        group.MapGet("/layout", async (UserId userId, IProfileStore profiles, CancellationToken ct) =>
                Results.Ok(ToDto(await profiles.GetLayoutAsync(userId, ct))))
            .WithName("GetLiveLayout");

        group.MapPut("/layout", async (LiveLayoutDto request, UserId userId, IProfileStore profiles, CancellationToken ct) =>
            {
                if (request.Order.Count > LivePanels.All.Count * 2 || request.Hidden.Count > LivePanels.All.Count * 2)
                    return Results.BadRequest(new { message = $"A layout names at most {LivePanels.All.Count} panels." });
                var layout = new LiveLayout(LivePanels.Normalize(request.Order), LivePanels.CleanHidden(request.Hidden));
                await profiles.SaveLayoutAsync(userId, layout, ct);
                return Results.Ok(ToDto(layout));
            })
            .WithName("UpdateLiveLayout")
            .WithSummary("Replace the order and visibility of the caller's Live panels; unknown panel ids are dropped.");

        return app;
    }

    private static LiveLayoutDto ToDto(LiveLayout? layout) => new()
    {
        Order = LivePanels.Normalize(layout?.Order),
        Hidden = LivePanels.CleanHidden(layout?.Hidden)
    };

    private static ProfileDto ToDto(UserProfile? profile) => new()
    {
        RetentionDays = profile?.RetentionDays,
        RetentionChoices = [.. UserProfile.RetentionChoices],
    };
}
