namespace PoWatch.Client.Services;

/// <summary>The GPU effects drawn over the camera (js/fx/camera-fx.js).</summary>
public sealed record CameraEffects(bool Fluid = true, bool Ghost = false, bool Glass = true, bool Curtain = false)
{
    public bool Any => Fluid || Ghost || Glass || Curtain;

    /// <summary>The picture is deliberately covered, so no snapshot of it is taken either.</summary>
    public bool CoversPicture => Ghost || Curtain;

    /// <summary>Serialises active switches for browser localStorage.</summary>
    public string Serialize()
    {
        var parts = new List<string>(4);
        if (Fluid) parts.Add("fluid");
        if (Glass) parts.Add("glass");
        if (Ghost) parts.Add("ghost");
        if (Curtain) parts.Add("curtain");
        return parts.Count == 0 ? "none" : string.Join(',', parts);
    }

    /// <summary>Restores saved switches; null/empty falls back to the defaults (fluid + glass on).</summary>
    public static CameraEffects Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new CameraEffects();
        if (raw == "none") return new CameraEffects(Fluid: false, Ghost: false, Glass: false, Curtain: false);
        var tokens = new HashSet<string>(raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        return new CameraEffects(
            Fluid: tokens.Contains("fluid"),
            Ghost: tokens.Contains("ghost"),
            Glass: tokens.Contains("glass"),
            Curtain: tokens.Contains("curtain"));
    }
}

public sealed partial class SensingSession
{
    private CameraEffects _effects = new();

    /// <summary>
    /// Kept here so the choice survives moving between pages. The pixel layer is told when the picture is
    /// covered, so it keeps no time-lapse frames of it.
    /// </summary>
    public CameraEffects Effects
    {
        get => _effects;
        set
        {
            _effects = value;
            _ = js.TryInvokeVoidAsync("powatchPixels.covered", value.CoversPicture);
        }
    }
}
