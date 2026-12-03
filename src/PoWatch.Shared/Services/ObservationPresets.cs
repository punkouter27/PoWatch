namespace PoWatch.Shared.Services;

/// <summary>
/// One-click sensing preset that configures which on-device models and nudges run for a camera setup
/// (desk work, pet/room watch, window/street view, or the full observer stack).
/// </summary>
public sealed record ObservationPreset(
    string Id,
    string Name,
    string Summary,
    bool Captions,
    bool Listening,
    bool ReadPosture,
    bool ReadFaces,
    int SitNudgeMinutes);

/// <summary>Built-in observation presets and matching logic shared by the browser and tests.</summary>
public static class ObservationPresets
{
    public const string FullId = "full";
    public const string DeskId = "desk";
    public const string PetId = "pet";
    public const string WindowId = "window";
    public const string CustomId = "custom";

    public static readonly IReadOnlyList<ObservationPreset> All =
    [
        new(FullId, "Full", "Captions, mic, posture, faces and 45 min sit nudge",
            Captions: true, Listening: true, ReadPosture: true, ReadFaces: true, SitNudgeMinutes: 45),
        new(DeskId, "Desk", "Focus, posture, faces, mic and 45 min sit nudge; captions off to save GPU",
            Captions: false, Listening: true, ReadPosture: true, ReadFaces: true, SitNudgeMinutes: 45),
        new(PetId, "Pet & room", "Objects, captions and room sounds; faces and posture off to save CPU",
            Captions: true, Listening: true, ReadPosture: false, ReadFaces: false, SitNudgeMinutes: 0),
        new(WindowId, "Window", "Objects, motion, light and captions only; mic, faces and posture off",
            Captions: true, Listening: false, ReadPosture: false, ReadFaces: false, SitNudgeMinutes: 0),
    ];

    /// <summary>Finds a preset by id (case-insensitive), or null when unknown.</summary>
    public static ObservationPreset? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns the matching preset id for the current sensing switches, or <see cref="CustomId"/>.</summary>
    public static string Match(bool captions, bool listening, bool readPosture, bool readFaces, int sitNudgeMinutes)
    {
        foreach (var preset in All)
        {
            if (preset.Captions == captions
                && preset.Listening == listening
                && preset.ReadPosture == readPosture
                && preset.ReadFaces == readFaces
                && preset.SitNudgeMinutes == sitNudgeMinutes)
            {
                return preset.Id;
            }
        }

        return CustomId;
    }
}
