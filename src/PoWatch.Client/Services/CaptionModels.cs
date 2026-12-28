namespace PoWatch.Client.Services;

/// <summary>
/// The caption models Settings offers, keyed as in wwwroot/js/caption-models.js. The choice is kept
/// per browser: it depends on this device's GPU, not on the account.
/// </summary>
public static class CaptionModels
{
    public const string Key = "powatch:caption-model";

    /// <summary>
    /// Key and the label Settings shows, default first. The Ollama tags run on this PC's own Ollama server
    /// with automatic in-browser Florence-2 fallback when Ollama is unavailable.
    /// </summary>
    public static readonly IReadOnlyList<(string Key, string Label)> All =
    [
        ("qwen3-vl:8b-instruct", "QWEN3-VL 8B · OLLAMA · MOST DETAIL"),
        ("gemma4:12b", "GEMMA 4 12B · OLLAMA"),
        ("florence-2", "FLORENCE-2 · WEBGPU"),
    ];

    public static string Default => All[0].Key;

    public static string Label(string key) => All.FirstOrDefault(m => m.Key == key).Label ?? All[0].Label;

    public static string Normalize(string? key) => All.Any(m => m.Key == key) ? key! : Default;
}
