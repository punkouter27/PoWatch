namespace PoWatch.Shared.Models;

/// <summary>Model calls and tokens for one model over the last 30 days; Requests − Calls came from saved answers.</summary>
public sealed record AiUsageDto(string Model, long Requests, long Calls, long InputTokens, long OutputTokens);

/// <summary>A day's briefing: the words, and an Azure voice reading them as a data URL (null: let the browser read).</summary>
public sealed record BriefingDto(string Text, string? AudioDataUrl);
