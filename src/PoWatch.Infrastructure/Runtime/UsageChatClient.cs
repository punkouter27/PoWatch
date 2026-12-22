using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using PoWatch.Application.Contracts;

namespace PoWatch.Infrastructure.Runtime;

/// <summary>
/// Counts what one model is asked. Two sit around the answer cache: the outer one counts requests, the
/// inner one (<paramref name="reachesModel"/>) the calls and tokens that were actually spent.
/// </summary>
internal sealed class UsageChatClient(IChatClient inner, IAiUsageStore usage, TimeProvider time, ILogger? logger, string model, bool reachesModel)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var delta = reachesModel
            ? new AiUsage(day, model, 0, 1, response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0)
            : new AiUsage(day, model, 1, 0, 0, 0);
        try
        {
            // The answer is already paid for, so it is counted even if the caller has given up.
            await usage.AddAsync(delta, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The meter never costs anyone their answer.
            logger?.LogWarning(ex, "AI usage could not be recorded for {Model}.", model);
        }
        return response;
    }
}
