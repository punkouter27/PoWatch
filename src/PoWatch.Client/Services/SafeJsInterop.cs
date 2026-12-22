using System.Diagnostics.CodeAnalysis;
using Microsoft.JSInterop;

namespace PoWatch.Client.Services;

/// <summary>
/// Safe wrappers around <see cref="IJSRuntime"/> that swallow the JSInterop exceptions
/// thrown when an optional JS bridge (audio, blob upload, webcam-shell overlay, …) failed
/// to load or evaluate. every uncaught JSException shows up to the user as the
/// global "An unhandled error has occurred" banner, which is hostile on a kiosk. Bridges
/// are enhancements, not requirements — the app must keep rendering when one is missing.
/// </summary>
public static class SafeJsInterop
{
    // What JSInterop's own InvokeAsync<T> keeps on T so its result can be deserialized; restating it
    // here lets the trim analyzer follow T through the wrapper.
    private const DynamicallyAccessedMemberTypes JsonSerialized =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties;

    // Each bridge lists every lazy script it reads, dependencies first: inference-bridge.js takes
    // powatchCamera when it loads, so camera.js must already be there.
    private static readonly Dictionary<string, string[]> LazyBridges = new(StringComparer.Ordinal)
    {
        ["powatchLocalAi"] = ["js/local-ai.js"],
        ["powatchFiles"] = ["js/files.js"],
        ["powatchCues"] = ["js/cues.js"],
        ["powatchExtras"] = ["js/extras.js"],
        ["powatchFx"] = ["js/fx/camera-fx.js"],
        ["powatchDiorama"] = ["js/three/gl-lite.js", "js/three/diorama.js"],
        ["powatchCompanion"] = ["js/cues.js", "js/three/gl-lite.js", "js/three/companion.js"],
        ["powatchTerrarium"] = ["js/three/gl-lite.js", "js/three/terrarium.js"],
        ["powatchHologram"] = ["js/three/gl-lite.js", "js/three/hologram.js"],
        ["powatchSoundscape"] = ["js/cues.js", "js/soundscape.js"],
        ["powatchTimelapse"] = ["js/cues.js", "js/soundscape.js", "js/timelapse.js"],
        ["powatchBlobUpload"] = ["js/blob-upload.js"],
        ["powatchCaptionIndex"] = ["js/caption-index.js"],
        ["powatchCamera"] = ["js/sensing/camera.js"],
        ["powatchPixels"] = ["js/timelapse.js", "js/sensing/pixel-layer.js"],
        ["powatchAudio"] = ["js/cues.js", "js/sensing/audio-layer.js"],
        ["powatchDetector"] = ["js/sensing/detector-bridge.js"],
        ["powatchInference"] = ["js/sensing/camera.js", "js/caption-index.js", "js/sensing/inference-bridge.js"],
        ["powatchFaces"] = ["js/face-overlay.js"],
        ["powatchPulseHud"] = ["js/pulse-hud.js"],
        ["powatchBodies"] = ["js/mocap-store.js", "js/body-overlay.js"],
        ["powatchMocap"] = ["js/mocap-store.js", "js/mocap-solve.js", "js/mocap-glb.js", "js/mocap.js"],
        ["powatchReplay"] = ["js/cues.js", "js/soundscape.js", "js/timelapse.js", "js/heat-gl.js", "js/replay.js"],
    };

    private static readonly HashSet<string> LoadedBridges = new(StringComparer.Ordinal);

    /// <summary>Ensures any lazy-loaded JS bridge for <paramref name="identifier"/> is loaded before invocation.</summary>
    public static async Task EnsureBridgeAsync(this IJSRuntime js, string identifier)
    {
        var dot = identifier.IndexOf('.', StringComparison.Ordinal);
        var root = dot > 0 ? identifier[..dot] : identifier;
        if (!LazyBridges.TryGetValue(root, out var scripts) || LoadedBridges.Contains(root))
            return;
        if (await js.InvokeAsync<bool>("powatchLoader.ensure", [scripts]))
            LoadedBridges.Add(root);
    }

    /// <summary>Fire-and-forget; never throws. Returns true when the JS call actually ran.</summary>
    public static async Task<bool> TryInvokeVoidAsync(this IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            await js.EnsureBridgeAsync(identifier);
            await js.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (IsBridgeFailure(ex))
        {
            return false;
        }
    }

    /// <summary>Returns <c>default</c> instead of throwing when the bridge is missing.</summary>
    public static async Task<T?> TryInvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] T>(this IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            await js.EnsureBridgeAsync(identifier);
            return await js.InvokeAsync<T?>(identifier, args);
        }
        catch (Exception ex) when (IsBridgeFailure(ex))
        {
            return default;
        }
    }

    /// <summary>
    /// The failures an optional bridge may cause: the browser navigated away or the circuit dropped
    /// (<see cref="JSDisconnectedException"/>); the bridge isn't there or threw (<see cref="JSException"/>);
    /// JSRuntime isn't ready, during prerender or the dispose window (<see cref="InvalidOperationException"/>);
    /// or the call was cancelled.
    /// </summary>
    private static bool IsBridgeFailure(Exception ex) =>
        ex is JSDisconnectedException or JSException or InvalidOperationException or TaskCanceledException;
}
