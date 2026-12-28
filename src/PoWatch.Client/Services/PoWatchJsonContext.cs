using System.Text.Json;
using System.Text.Json.Serialization;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>
/// Source-generated JSON metadata for every type crossing the BFF boundary, so the WASM
/// client serializes without reflection and passes the trim analyzer.
/// Options mirror <see cref="System.Text.Json.JsonSerializerDefaults.Web"/> to match the API.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(DiagnosticsSnapshotDto))]
[JsonSerializable(typeof(AuthStateDto))]
[JsonSerializable(typeof(DiagReportDto))]
[JsonSerializable(typeof(StartSessionRequestDto))]
[JsonSerializable(typeof(SessionDto))]
[JsonSerializable(typeof(SessionSummaryDto))]
[JsonSerializable(typeof(List<SessionDto>))]
[JsonSerializable(typeof(SessionStoryDto))]
[JsonSerializable(typeof(Dictionary<string, VoicePrint>))]
[JsonSerializable(typeof(float[]))]
[JsonSerializable(typeof(IngestBatchDto))]
[JsonSerializable(typeof(IngestBatchResultDto))]
[JsonSerializable(typeof(PixelSamplePayload))]
[JsonSerializable(typeof(List<SoundLabelPayload>))]
[JsonSerializable(typeof(SceneDepthPayload))]
[JsonSerializable(typeof(List<OutboxEntryPayload>))]
[JsonSerializable(typeof(PresenceStatsDto))]
[JsonSerializable(typeof(SpaceStatsDto))]
[JsonSerializable(typeof(ObjectStatsDto))]
[JsonSerializable(typeof(PatternStatsDto))]
[JsonSerializable(typeof(EnvironmentStatsDto))]
[JsonSerializable(typeof(PipelineStatsDto))]
[JsonSerializable(typeof(StatsChangedDto))]
[JsonSerializable(typeof(SnapshotUploadDto))]
[JsonSerializable(typeof(RecapDto))]
[JsonSerializable(typeof(PersonProfileDto))]
[JsonSerializable(typeof(List<PersonProfileDto>))]
[JsonSerializable(typeof(ObservePersonRequestDto))]
[JsonSerializable(typeof(ObservePersonResultDto))]
[JsonSerializable(typeof(RenamePersonRequestDto))]
[JsonSerializable(typeof(PersonHistoryDto))]
[JsonSerializable(typeof(List<PersonMergeSuggestionDto>))]
[JsonSerializable(typeof(List<MomentDto>))]
[JsonSerializable(typeof(List<double>))]
[JsonSerializable(typeof(AiModelsDto))]
[JsonSerializable(typeof(SelectAiModelDto))]
[JsonSerializable(typeof(InferenceStatusPayload))]
[JsonSerializable(typeof(List<ModelLoadPayload>))]
[JsonSerializable(typeof(ReplayDayDto))]
[JsonSerializable(typeof(ReelPlan))]
[JsonSerializable(typeof(List<AiUsageDto>))]
[JsonSerializable(typeof(BriefingDto))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PoWatchJsonContext : JsonSerializerContext;
