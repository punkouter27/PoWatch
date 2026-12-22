namespace PoWatch.Client.Services;

/// <summary>The GPU effects drawn over the camera (js/fx/camera-fx.js).</summary>
public sealed record CameraEffects(bool Fluid = false, bool Ghost = false, bool Glass = false, bool Curtain = false)
{
    public bool Any => Fluid || Ghost || Glass || Curtain;

    /// <summary>The picture is deliberately covered, so no snapshot of it is taken either.</summary>
    public bool CoversPicture => Ghost || Curtain;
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
