namespace PoWatch.Shared.Services;

/// <summary>The Live 3×2 dashboard panels (Optical pulse stays available in split-screen focus HUD).</summary>
public static class LivePanels
{
    public const string Camera = "camera";

    public static readonly IReadOnlyList<(string Id, string Title)> All =
    [
        ("narration", "What happened"),
        ("metrics", "Session & activity"),
        (Camera, "Camera"),
        ("faces", "Faces & posture"),
        ("inframe", "People & regulars"),
        ("space", "Movement map"),
    ];

    public static IReadOnlyList<string> DefaultOrder { get; } = [.. All.Select(p => p.Id)];

    public static string Title(string id) => id == "pulse"
        ? "Optical pulse"
        : All.FirstOrDefault(p => p.Id == id).Title ?? id;
}
