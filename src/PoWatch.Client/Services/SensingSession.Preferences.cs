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
    public const string SaveDeskHistoryKey = "powatch:save-desk-history";

    /// <summary>The observation preset matching the current switches, or <see cref="ObservationPresets.CustomId"/>.</summary>
    public string ActivePreset => ObservationPresets.Match(Captions, Listening, ReadPosture, ReadFaces, SitNudgeMinutes);

    /// <summary>Applies what this browser remembered; anything never chosen keeps its default.</summary>
    public async Task LoadPreferencesAsync()
    {
        if (await Stored(CaptionsKey) == "off") Captions = false;
        if (await Stored(ListeningKey) == "off") Listening = false;
        if (await Stored(PostureKey) == "off") ReadPosture = false;
        if (await Stored(FacesKey) == "off") ReadFaces = false;
        if (await Stored(SaveDeskHistoryKey) == "on") SaveDeskHistory = true;
        if (int.TryParse(await Stored(SitNudgeKey), CultureInfo.InvariantCulture, out var nudge)) SitNudgeMinutes = nudge;
        CaptionModel = CaptionModels.Normalize(await Stored(CaptionModels.Key));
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

    /// <summary>Turns posture reading (and the sitting nudge) on or off for this browser.</summary>
    public Task SetPostureAsync(bool on)
    {
        ReadPosture = on;
        return Store(PostureKey, on ? "on" : "off");
    }

    /// <summary>Turns face landmark &amp; desk-habit reading on or off for this browser.</summary>
    public Task SetFacesAsync(bool on)
    {
        ReadFaces = on;
        return Store(FacesKey, on ? "on" : "off");
    }

    /// <summary>Opts in or out of saving compact numeric desk-habit aggregates with each session.</summary>
    public Task SetSaveDeskHistoryAsync(bool on)
    {
        SaveDeskHistory = on;
        return Store(SaveDeskHistoryKey, on ? "on" : "off");
    }

    /// <summary>Sets how long a sit lasts before the nudge (minutes, 0 for never) for this browser.</summary>
    public Task SetSitNudgeAsync(int minutes)
    {
        SitNudgeMinutes = minutes;
        return Store(SitNudgeKey, SitNudgeMinutes.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Applies a built-in <see cref="ObservationPreset"/> and remembers every switch in this browser.</summary>
    public async Task ApplyPresetAsync(string presetId)
    {
        if (ObservationPresets.Find(presetId) is not { } preset) return;
        await SetCaptionsAsync(preset.Captions);
        await SetListeningAsync(preset.Listening);
        await SetPostureAsync(preset.ReadPosture);
        await SetFacesAsync(preset.ReadFaces);
        await SetSitNudgeAsync(preset.SitNudgeMinutes);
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
