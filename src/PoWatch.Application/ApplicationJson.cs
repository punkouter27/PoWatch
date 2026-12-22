using System.Text.Json;
using System.Text.Json.Serialization;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;
using PoWatch.Application.Features.Alerts;

namespace PoWatch.Application;

/// <summary>
/// Source-generated JSON for the chat client's structured replies (web defaults: camelCase, case-insensitive),
/// so the schema the model is given and the reply it is read back with need no reflection.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RecapRewrite))]
[JsonSerializable(typeof(AssistService.HeadlineReply))]
[JsonSerializable(typeof(AssistService.AlertReply))]
[JsonSerializable(typeof(SessionSummaryDto))]
internal sealed partial class AiReplyJson : JsonSerializerContext;

/// <summary>A shared recap's frozen copy, in the default (PascalCase) shape existing share rows were written in.</summary>
[JsonSerializable(typeof(RecapDto))]
internal sealed partial class ShareJson : JsonSerializerContext;

/// <summary>Shared source-generated JSON helpers for <see cref="SessionSummaryDto"/>.</summary>
public static class SessionSummaryJson
{
    public static SessionSummaryDto? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, AiReplyJson.Default.SessionSummaryDto);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(SessionSummaryDto summary) =>
        JsonSerializer.Serialize(summary, AiReplyJson.Default.SessionSummaryDto);
}
