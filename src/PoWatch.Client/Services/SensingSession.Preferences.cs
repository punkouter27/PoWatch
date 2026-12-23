using System.Globalization;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>This browser's sensing choices: one place that knows their localStorage keys, reads them and writes them.</summary>
public sealed partial class SensingSession
{
    public const string CaptionsKey = "powatch:captions";
    public const string ListeningKey = "powatch:listening";
    public const string PostureKey = "powatch:posture";
    public const string FacesKey = "powatch:faces";
    public const string SitNudgeKey = "powatch:sit-nudge";
    public const string MocapKey = "powatch:mocap";
    public const string FxKey = "powatch:fx";

    /// <summary>The observation preset matching the current switches, or <see cref="ObservationPresets.CustomId"/>.</summary>
    public string ActivePreset => ObservationPresets.Match(Captions, Listening, ReadPosture, ReadFaces, SitNudgeMinutes);

    /// <summary>Applies what this browser remembered; anything never chosen keeps its default.</summary>
    public async Task LoadPreferencesAsync()
    {
        var captions = Stored(CaptionsKey);
        var listening = Stored(ListeningKey);
        var posture = Stored(PostureKey);
        var faces = Stored(FacesKey);
        var sitNudge = Stored(SitNudgeKey);
        var mocap = Stored(MocapKey);
        var fx = Stored(FxKey);
        var captionModel = Stored(CaptionModels.Key);
        await Task.WhenAll(captions, listening, posture, faces, sitNudge, mocap, fx, captionModel);

        if (await captions == "off") Captions = false;
        if (await listening == "off") Listening = false;
        if (await posture == "off") ReadPosture = false;
        if (await faces == "off") ReadFaces = false;
        if (await mocap == "on") FullBodyCapture = true;
        if (int.TryParse(await sitNudge, CultureInfo.InvariantCulture, out var nudge)) SitNudgeMinutes = nudge;
        Effects = CameraEffects.Parse(await fx);
        CaptionModel = CaptionModels.Normalize(await captionModel);
    }

    /// <summary>Turns captions on or off for this browser.</summary>
    public Task SetCaptionsAsync(bool on)
    {
        Captions = on;
        return Store(CaptionsKey, on ? "on" : "off");
    }

    /// <summary>Turns listening on or off for this browser.</summary>
    public Task SetListeningAsync(bool on)
    {
        Listening = on;
        return Store(ListeningKey, on ? "on" : "off");
    }

    /// <summary>Turns full-body capture on or off for this browser.</summary>
    public Task SetFullBodyCaptureAsync(bool on)
    {
        FullBodyCapture = on;
        return Store(MocapKey, on ? "on" : "off");
    }

    /// <summary>Updates camera shader effects and persists the choice in this browser.</summary>
    public Task SetEffectsAsync(CameraEffects effects)
    {
        Effects = effects;
        return Store(FxKey, effects.Serialize());
    }

    /// <summary>Applies a built-in <see cref="ObservationPreset"/> and remembers every switch in this browser.</summary>
    public Task ApplyPresetAsync(string presetId)
    {
        if (ObservationPresets.Find(presetId) is not { } preset) return Task.CompletedTask;
        Captions = preset.Captions;
        Listening = preset.Listening;
        ReadPosture = preset.ReadPosture;
        ReadFaces = preset.ReadFaces;
        SitNudgeMinutes = preset.SitNudgeMinutes;
        return Task.WhenAll(
            Store(CaptionsKey, Captions ? "on" : "off"),
            Store(ListeningKey, Listening ? "on" : "off"),
            Store(PostureKey, ReadPosture ? "on" : "off"),
            Store(FacesKey, ReadFaces ? "on" : "off"),
            Store(SitNudgeKey, SitNudgeMinutes.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Chooses the caption model for this browser.</summary>
    public Task SetCaptionModelAsync(string model)
    {
        CaptionModel = model;
        return Store(CaptionModels.Key, CaptionModel);
    }

    private Task<string?> Stored(string key) => js.TryInvokeAsync<string>("localStorage.getItem", key);

    private Task Store(string key, string value) => js.TryInvokeVoidAsync("localStorage.setItem", key, value);
}
