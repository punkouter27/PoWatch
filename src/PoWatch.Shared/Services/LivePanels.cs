namespace PoWatch.Shared.Services;

/// <summary>The panels on the Live dashboard and their display titles.</summary>
public static class LivePanels
{
    public const string Camera = "camera";

    public static readonly IReadOnlyList<(string Id, string Title)> All =
    [
        (Camera, "Camera"),
        ("pulse", "Optical pulse"),
        ("narration", "What happened"),
        ("metrics", "This session"),
        ("faces", "Faces"),
        ("inframe", "Who's here"),
        ("activity", "Activity & posture"),
        ("space", "Movement map"),
        ("regulars", "Known people"),
    ];

    public static IReadOnlyList<string> DefaultOrder { get; } = [.. All.Select(p => p.Id)];

    public static string Title(string id) => All.FirstOrDefault(p => p.Id == id).Title ?? id;
}
