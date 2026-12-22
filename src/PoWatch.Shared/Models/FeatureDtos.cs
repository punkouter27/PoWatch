using PoWatch.Shared.Services;

namespace PoWatch.Shared.Models;

/// <summary>Model calls and tokens for one model over the last 30 days; Requests − Calls came from saved answers.</summary>
public sealed record AiUsageDto(string Model, long Requests, long Calls, long InputTokens, long OutputTokens);

/// <summary>A sentence like "tell me if a dog shows up after 6pm", to be turned into watch rules.</summary>
public sealed record ParseAlertDto(string Text);

/// <summary>The rules a sentence asked for; empty, with why, when it could not be turned into any.</summary>
public sealed record ParsedAlertDto(List<WatchRule> Rules, string? Message);

/// <summary>A day's briefing: the words, and an Azure voice reading them as a data URL (null: let the browser read).</summary>
public sealed record BriefingDto(string Text, string? AudioDataUrl);

/// <summary>How the weather and daylight at a place went with what was observed.</summary>
public sealed record WeatherLinksDto(string Place, int Days, List<string> Findings, string? Message);

/// <summary>One week in numbers, for the postcard.</summary>
public sealed record PostcardDto(DateOnly Week, string Headline, List<string> Lines, bool HasArt);

/// <summary>Whether the weekly postcard is emailed, and whether this server can send email at all.</summary>
public sealed record PostcardSettingsDto(bool Weekly, string? Email, bool EmailAvailable);
