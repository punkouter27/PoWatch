namespace PoWatch.Shared.Services;

/// <summary>The Live 2×2 dashboard panels.</summary>
public static class LivePanels
{
    public const string Camera = "camera";

    public static readonly IReadOnlyList<(string Id, string Title)> All =
    [
        (Camera, "Camera"),
        ("metrics", "Focus & voice"),
        ("faces", "Vitals, posture & faces"),
        ("narration", "Events & workspace"),
    ];

    public static IReadOnlyList<string> DefaultOrder { get; } = [.. All.Select(p => p.Id)];

    public static string Title(string id) => All.FirstOrDefault(p => p.Id == id).Title ?? id;
}
