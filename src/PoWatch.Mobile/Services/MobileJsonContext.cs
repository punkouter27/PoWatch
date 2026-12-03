using System.Text.Json;
using System.Text.Json.Serialization;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Mobile.Services;

/// <summary>Source-generated JSON with the web client's options (camelCase, case-insensitive, numbers as strings allowed).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(AuthStateDto))]
[JsonSerializable(typeof(AuthConfigDto))]
[JsonSerializable(typeof(StartSessionRequestDto))]
[JsonSerializable(typeof(SessionDto))]
[JsonSerializable(typeof(List<SessionDto>))]
[JsonSerializable(typeof(IngestBatchDto))]
[JsonSerializable(typeof(IngestBatchResultDto))]
[JsonSerializable(typeof(SnapshotUploadDto))]
[JsonSerializable(typeof(RecapDto))]
[JsonSerializable(typeof(SessionStoryDto))]
[JsonSerializable(typeof(List<MomentDto>))]
[JsonSerializable(typeof(List<RegularDto>))]
[JsonSerializable(typeof(RegularDto))]
[JsonSerializable(typeof(ObserveRegularRequestDto))]
[JsonSerializable(typeof(ObserveRegularResultDto))]
[JsonSerializable(typeof(AlertDto))]
[JsonSerializable(typeof(AiModelsDto))]
[JsonSerializable(typeof(SelectAiModelDto))]
[JsonSerializable(typeof(ProfileDto))]
[JsonSerializable(typeof(UpdateProfileDto))]
[JsonSerializable(typeof(List<PlaceDto>))]
[JsonSerializable(typeof(CreateShareDto))]
[JsonSerializable(typeof(ShareDto))]
[JsonSerializable(typeof(List<ShareDto>))]
[JsonSerializable(typeof(WeekDigestDto))]
[JsonSerializable(typeof(PresenceStatsDto))]
[JsonSerializable(typeof(ObjectStatsDto))]
[JsonSerializable(typeof(EnvironmentStatsDto))]
[JsonSerializable(typeof(DiagReportDto))]
[JsonSerializable(typeof(List<WatchRule>))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class MobileJsonContext : JsonSerializerContext;
