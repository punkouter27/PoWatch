using Microsoft.AspNetCore.SignalR;
using PoWatch.Api.Features.Stats;
using PoWatch.Api.Security;
using PoWatch.Shared.Models;

namespace PoWatch.Api.Features.Alerts;

/// <summary>Alert relay. There is no free-form Ask: PoWatch answers no questions.</summary>
internal static class AlertEndpoints
{
    public const string AlertMethod = "alert";

    internal static IEndpointRouteBuilder MapAlertsFeature(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/alerts", async (AlertDto alert, UserId userId, IHubContext<StatsHub> hub, TimeProvider time, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(alert.Text) || alert.Text.Length > AlertDto.MaxLength)
                    return Results.BadRequest(new { message = $"text is required, at most {AlertDto.MaxLength} characters." });

                await hub.Clients.User(userId).SendAsync(AlertMethod, new AlertDto { AtUtc = time.GetUtcNow(), Text = alert.Text.Trim() }, ct);
                return Results.Accepted();
            })
            .WithTags("Alerts")
            .RequireAuthorization()
            .WithName("RaiseAlert")
            .WithSummary("Relay a watch-rule alert from the sensing tab to every open tab of the same user.");

        return app;
    }
}
