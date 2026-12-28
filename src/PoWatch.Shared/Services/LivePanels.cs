namespace PoWatch.Shared.Services;

/// <summary>The Live 3×2 dashboard panels.</summary>
public static class LivePanels
{
    public const string Camera = "camera";

    public static readonly IReadOnlyList<(string Id, string Title)> All =
    [
        ("narration", "What happened"),
        ("metrics", "Session & activity"),
        (Camera, "Camera"),
        ("faces", "Faces & posture"),
        ("inframe", "In frame"),
        ("space", "Movement map"),
    ];

    public static IReadOnlyList<string> DefaultOrder { get; } = [.. All.Select(p => p.Id)];

    public static string Title(string id) => All.FirstOrDefault(p => p.Id == id).Title ?? id;
}
