namespace PoWatch.Shared.Services;

/// <summary>The Live 3×3 dashboard panels (Camera dead-center at slot 5; Optical pulse in slot 9).</summary>
public static class LivePanels
{
    public const string Camera = "camera";

    public static readonly IReadOnlyList<(string Id, string Title)> All =
    [
        ("narration", "What happened"),
        ("metrics", "This session"),
        ("activity", "Activity & motion"),
        ("faces", "Faces & posture"),
        (Camera, "Camera"),
        ("inframe", "People & objects"),
        ("regulars", "Known people"),
        ("space", "Movement map"),
        ("pulse", "Optical pulse"),
    ];

    public static IReadOnlyList<string> DefaultOrder { get; } = [.. All.Select(p => p.Id)];

    public static string Title(string id) => All.FirstOrDefault(p => p.Id == id).Title ?? id;
}
