using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using PoWatch.Api.Features.Stats;
using PoWatch.Api.Security;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Alerts;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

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

        app.MapPost("/api/alerts/parse", async (ParseAlertDto request, AssistService assist, IEnumerable<IChatClient> chosen, IAiModelRegistry models, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 200)
                    return Results.BadRequest(new { message = "text is required, at most 200 characters." });

                // Plain sentences are read without a model; the rest go to the chosen one, else Azure.
                if (WatchRuleParser.Parse(request.Text) is { } rules)
                    return Results.Ok(new ParsedAlertDto([.. rules], null));

                var chain = chosen.Any() ? chosen : models.Chain("AzureOpenAi");
                var parsed = await assist.ParseAlertAsync(request.Text, chain, ct);
                return Results.Ok(parsed ?? new ParsedAlertDto([], "Try naming a thing and a time, like \"a dog between 6 and 8pm\"."));
            })
            .WithTags("Alerts")
            .RequireAuthorization()
            .WithName("ParseAlert")
            .WithSummary("Turn a sentence into watch rules; a model is asked only when the simple reader cannot.");

        return app;
    }
}
