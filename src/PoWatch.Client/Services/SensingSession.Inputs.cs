using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>
/// What the browser reports (pixels, detector boxes, captions, sound and speech) and what the session does with it:
/// tracks, highlights and snapshots, watch-rule alerts, and the demo scene.
/// </summary>
public sealed partial class SensingSession
{
    /// <summary>
    /// A second of loudness from the microphone (audio-layer.js), in [0, 1], and the share of that second
    /// that sounded like a voice (for talking time, <see cref="DeskHabits.OnSound"/>).
    /// </summary>
    [JSInvokable]
    public void OnSoundLevel(double mean, double max, double voiced)
    {
        if (!IsRunning || Paused) return;
        _batcher.AddSound(time.GetUtcNow(), mean, max);
        Live.RecordSoundLevel(mean);
        Desk.OnSound(DeskSeconds, voiced);
    }

    /// <summary>Words the speech model heard, starting at <paramref name="atIso"/>, with the speaker's voice embedding (JSON), if one was taken.</summary>
    [JSInvokable]
    public void OnHeard(string atIso, string text, string? voiceJson) =>
        OnHeardDetailed(atIso, text, voiceJson, null, null, null, null, null);

    /// <summary>Words the speech model heard plus on-device acoustic prosody (duration, WPM, pitch, dB, voiced share).</summary>
    [JSInvokable]
    public void OnHeardDetailed(
        string atIso,
        string text,
        string? voiceJson,
        double? durationSec,
        double? wordsPerMin,
        double? pitchHz,
        double? rmsDb,
        double? voicedShare)
    {
        if (!IsRunning || Paused || string.IsNullOrWhiteSpace(text)) return;
        float[]? voice = null;
        try
        {
            voice = string.IsNullOrEmpty(voiceJson) ? null : JsonSerializer.Deserialize(voiceJson, Json.SingleArray);
        }
        catch (JsonException)
        {
            // The words still count without the voice.
        }
        var prosody = durationSec is not null || wordsPerMin is not null || pitchHz is not null
            ? new AudioProsodyReadout(durationSec, wordsPerMin, pitchHz, rmsDb, voicedShare)
            : null;
        AddHeard(At(atIso), text.Trim(), voice, prosody);
    }

    /// <summary>A sound the classifier named (an AudioSet label).</summary>
    [JSInvokable]
    public void OnSound(string atIso, string label, double score)
    {
        if (!IsRunning || Paused || string.IsNullOrWhiteSpace(label)) return;
        AddSound(At(atIso), label.Trim(), score);
    }

    /// <summary>Up to three concurrent AudioSet labels heard in the same audio window.</summary>
    [JSInvokable]
    public void OnSoundsDetected(string atIso, string json)
    {
        if (!IsRunning || Paused || string.IsNullOrWhiteSpace(json)) return;
        List<SoundLabelPayload>? items = null;
        try
        {
            items = JsonSerializer.Deserialize(json, Json.ListSoundLabelPayload);
        }
        catch (JsonException)
        {
            return;
        }
        if (items is not { Count: > 0 }) return;
        var at = At(atIso);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.Label))
                AddSound(at, item.Label.Trim(), item.Score);
        }
    }

    private readonly Dictionary<string, double> _depthByTrack = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _apparelByTrack = new(StringComparer.Ordinal);
    private TrackerFrame? _lastTrackerFrame;

    /// <summary>Throttled on-device Depth Anything V2 percentiles and observable torso apparel hex colors.</summary>
    [JSInvokable]
    public void OnSceneDepth(string json)
    {
        if (!IsRunning || Paused || string.IsNullOrWhiteSpace(json) || _lastTrackerFrame is not { } frame) return;
        SceneDepthPayload? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize(json, Json.SceneDepthPayload);
        }
        catch (JsonException)
        {
            return;
        }
        if (payload is null) return;
        for (var i = 0; i < frame.Active.Count && i < payload.Depths.Count; i++)
        {
            var track = frame.Active[i];
            _depthByTrack[track.TrackId] = payload.Depths[i];
            if (i < payload.Apparel.Count && payload.Apparel[i] is { Length: 7 } hex
                && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                _apparelByTrack[track.TrackId] = ColorNamer.Describe(rgb);
            }
        }
        Live.RecordSceneGraph(Graph.Update(frame, _depthByTrack, _apparelByTrack, Live.LightingTone, Live.ColorTempKelvin,
            id => Live.RegularFor(id)?.DisplayName));
        Notify();
    }

    private DateTimeOffset At(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : time.GetUtcNow();

    private void AddHeard(DateTimeOffset atUtc, string text, float[]? voice = null, AudioProsodyReadout? prosody = null)
    {
        var line = text.Length > SceneEventDto.MaxTextLength ? text[..SceneEventDto.MaxTextLength] : text;
        var (speakerId, speakerName, source) = ResolveSpeaker(atUtc, prosody?.DurationSec ?? 1.5, voice);
        Conversation.RecordTurn(atUtc, speakerName, line, prosody?.DurationSec, prosody?.WordsPerMin, prosody?.PitchHz, source);
        _batcher.AddSpeech(atUtc, line, speakerId);
        Live.RecordHeard(atUtc, line, speakerName, prosody);
        Notify();
    }

    private void AddSound(DateTimeOffset atUtc, string label, double score)
    {
        _batcher.AddSoundEvent(atUtc, label, score);
        Live.RecordSound(atUtc, label);
        Notify();
    }

    [JSInvokable]
    public void OnPixelSample(string json)
    {
        if (!IsRunning || Paused || JsonSerializer.Deserialize(json, Json.PixelSamplePayload) is not { } p) return;
        Live.RecordLighting(p.ColorTempK);
        AddPixel(new PixelSample(p.AtUtc, p.Motion, p.Luminance, p.Grid, p.Palette));
    }

    /// <summary>
    /// The detector's boxes as typed arrays (detector-bridge.js), not JSON: one label per box, and in
    /// <paramref name="values"/> (a Float64Array) per box its score, x0, y0, x1, y1, the length of its
    /// colour signature, the signature itself, the length of its body keypoints (0 when its pose was not
    /// read) and the keypoints (<see cref="PostureRules.Classify"/>).
    /// </summary>
    [JSExport]
    [SupportedOSPlatform("browser")]
    internal static void OnDetectorBoxes(
        [JSMarshalAs<JSType.Date>] DateTimeOffset atUtc,
        double latencyMs,
        [JSMarshalAs<JSType.Array<JSType.String>>] string[] labels,
        [JSMarshalAs<JSType.Array<JSType.Number>>] double[] values) =>
        s_detecting?.OnDetections(atUtc, latencyMs, labels, values);

    private void OnDetections(DateTimeOffset atUtc, double latencyMs, string[] labels, double[] values)
    {
        if (!IsRunning || Paused) return;
        var detections = new List<Detection>(labels.Length);
        var at = 0;
        foreach (var label in labels)
        {
            if (at + 6 > values.Length) break;
            var length = (int)values[at + 5];
            if (length < 0 || at + 6 + length > values.Length) break;
            float[]? signature = length == 0 ? null : new float[length];
            for (var i = 0; i < length; i++) signature![i] = (float)values[at + 6 + i];
            var next = at + 6 + length;
            if (next >= values.Length) break;
            var joints = (int)values[next];
            if (joints < 0 || next + 1 + joints > values.Length) break;
            Posture? posture = joints == 0 ? null : PostureRules.Classify(new ArraySegment<double>(values, next + 1, joints));
            detections.Add(new Detection(label, values[at], values[at + 1], values[at + 2], values[at + 3], values[at + 4], signature, posture));
            at = next + 1 + joints;
        }

        Live.DetectorLatencyMs = latencyMs;
        // A detector error is over once a frame is detected again; it does not stay in the tray all session.
        if (Live.LastError?.StartsWith("Detector:", StringComparison.Ordinal) == true) Live.LastError = null;
        AddDetections(atUtc, detections);
    }

    [JSInvokable]
    public void OnDetectorError(string message)
    {
        Live.LastError = $"Detector: {message}";
        Cue("error");
        Notify();
    }

    private void AddPixel(PixelSample sample)
    {
        _batcher.AddPixel(sample);
        _vlm.ObserveMotion(sample.Motion);
        Live.RecordPixel(sample, time.GetUtcNow());
        Consider(_highlights.OnPixel(sample), sample.AtUtc);
        Notify();
    }

    private void AddDetections(DateTimeOffset atUtc, IReadOnlyList<Detection> detections)
    {
        var frame = _tracker.Update(atUtc, detections);
        _lastTrackerFrame = frame;
        _inFrame = [.. frame.Active.Select(t => t.Label)];
        _batcher.AddDetections(atUtc, frame, trackId => Live.RegularFor(trackId)?.Id);
        var now = time.GetUtcNow();
        Live.RecordDetections(frame, now);
        Live.UpdateRegularPresence(now);
        foreach (var exited in frame.Exited)
        {
            Live.ForgetTrack(exited.TrackId);
            _depthByTrack.Remove(exited.TrackId);
            _apparelByTrack.Remove(exited.TrackId);
        }
        var interactionEvents = Interactions.Observe(atUtc, frame, Bodies.InView, Faces, id => Live.RegularFor(id)?.DisplayName);
        Live.ActiveInteractions = Interactions.Active;
        foreach (var evt in interactionEvents)
        {
            Live.RecordInteraction(atUtc, evt);
            _batcher.AddCaption(atUtc, evt);
        }
        Live.RecordSceneGraph(Graph.Update(frame, _depthByTrack, _apparelByTrack, Live.LightingTone, Live.ColorTempKelvin,
            id => Live.RegularFor(id)?.DisplayName));
        foreach (var entered in frame.Entered) Announce(entered);
        CallWhenMoving(atUtc, frame);
        Consider(_highlights.OnDetections(frame), atUtc);
        NudgeIfSittingLong(atUtc, frame);
        RecogniseStableTracks(frame);
        Notify();
    }

    private void AddCaption(DateTimeOffset atUtc, string raw, float[]? embedding = null)
    {
        if (CaptionParser.Parse(raw) is not { } caption) return;
        _batcher.AddCaption(atUtc, caption.Text, caption.Notable ? 1 : null);
        Live.RecordCaption(caption, atUtc);
        Consider(_highlights.OnCaption(caption, embedding), atUtc);
        Notify();
    }

    /// <summary>
    /// A soft blip (or a synthesised animal call) from the side of the frame a person or animal entered on, plus
    /// an alert for any watch rule the arrival matches, people, animals or things.
    /// </summary>
    private void Announce(TrackEntered track)
    {
        var presence = CentroidTracker.IsPresence(track.Label);
        if (presence)
        {
            var pan = track.Edge switch { "Left" => -0.8, "Right" => 0.8, _ => 0 };
            var energy = Math.Clamp(Live.Motion * 4, 0.2, 1.0);
            Cue(IsAnimal(track.Label) ? $"animal:{track.Label.ToLowerInvariant()}" : "enter", pan, depth: 0, energy: energy);
        }

        var now = time.GetLocalNow();
        foreach (var rule in Rules.Where(r => r.Matches(track.Label, now)))
        {
            // "Anything" means a person or an animal, not every cup the detector notices.
            if (!presence && rule.Class == WatchRule.Any) continue;
            if (_lastAlert.TryGetValue(rule, out var last) && now - last < AlertCooldown) continue;
            _lastAlert[rule] = now;
            var text = $"{char.ToUpperInvariant(track.Label[0])}{track.Label[1..]} seen at {now:HH:mm}";
            Cue("alert");
            _ = js.TryInvokeVoidAsync("powatchCues.notify", text);
            // The hub relays it to every open tab of this user, this one included (the tray lists it).
            _ = api.RaiseAlertAsync(text);
        }
    }

    private static bool IsAnimal(string label) =>
        CentroidTracker.IsPresence(label) && !string.Equals(label, "person", StringComparison.OrdinalIgnoreCase);

    private readonly Dictionary<string, (double X, double Y, DateTimeOffset At)> _calledFrom = [];

    /// <summary>A pet that has moved well away from where it last called speaks again: left or right by where it is, further by how small it looks.</summary>
    private void CallWhenMoving(DateTimeOffset atUtc, TrackerFrame frame)
    {
        foreach (var track in frame.Active.Where(t => IsAnimal(t.Label)))
        {
            var (x, y) = (track.Box.CentreX, track.Box.CentreY);
            if (!_calledFrom.TryGetValue(track.TrackId, out var last))
            {
                _calledFrom[track.TrackId] = (x, y, atUtc);
                continue;
            }

            var moved = Math.Sqrt(((x - last.X) * (x - last.X)) + ((y - last.Y) * (y - last.Y)));
            if (moved < 0.15 || atUtc - last.At < TimeSpan.FromSeconds(12)) continue;
            _calledFrom[track.TrackId] = (x, y, atUtc);
            Cue($"animal:{track.Label.ToLowerInvariant()}", pan: (x * 2) - 1,
                depth: Math.Clamp(1 - ((track.Box.Y1 - track.Box.Y0) * 2), 0, 1), energy: Math.Clamp(moved * 3, 0.3, 1));
        }

        foreach (var exit in frame.Exited) _calledFrom.Remove(exit.TrackId);
    }

    /// <summary>Says once, and again after each further stretch, that someone has sat for <see cref="SitNudgeMinutes"/> minutes without a break.</summary>
    private void NudgeIfSittingLong(DateTimeOffset atUtc, TrackerFrame frame)
    {
        var people = frame.Active.Where(t => string.Equals(t.Label, "person", StringComparison.OrdinalIgnoreCase)).Select(t => t.Posture).ToList();
        var due = _sitting.Observe(atUtc, people);
        Live.SittingFor = _sitting.Current;
        if (due is not { } sat) return;

        var text = $"Sitting for {(int)Math.Round(sat.TotalMinutes)} minutes without a break: time to stand up";
        Cue("alert");
        _ = js.TryInvokeVoidAsync("powatchCues.notify", text);
        _ = api.RaiseAlertAsync(text);
    }

    private void Cue(string name, double pan = 0, double depth = 0, double? energy = null) =>
        _ = js.TryInvokeVoidAsync("powatchCues.play", name, pan, depth, energy ?? 0.5);

    /// <summary>
    /// Records a highlight as a Notable moment. With a camera, a snapshot of the frame is uploaded
    /// first (the only image that ever leaves the browser); in demo mode, or without image storage,
    /// the moment is kept without a picture.
    /// </summary>
    private Task CapturePeriodicSnapshotAsync()
    {
        if (!IsRunning || Paused || _capturing || _video is null || _scene is not null) return Task.CompletedTask;
        Consider(new Highlight("Periodic check-in snapshot", 0.5), time.GetUtcNow());
        return Task.CompletedTask;
    }

    private void Consider(Highlight? highlight, DateTimeOffset atUtc)
    {
        if (highlight is null) return;
        if (_scene is not null || _capturing || _video is null || Effects.CoversPicture)
        {
            AddMoment(highlight, atUtc, imagePath: null);
            return;
        }

        _capturing = true;
        _ = CaptureAsync(highlight, atUtc);
    }

    private async Task CaptureAsync(Highlight highlight, DateTimeOffset atUtc)
    {
        // Offline or out of storage: the moment is kept without its picture.
        string? path = null;
        string? previewUrl = null;
        try
        {
            var image = await js.TryInvokeAsync<string>("powatchPixels.snapshot", _video);
            previewUrl = image;
            var upload = image is null ? null : await api.CreateSnapshotUploadAsync(DateOnly.FromDateTime(atUtc.ToLocalTime().DateTime));
            if (upload is not null && await js.TryInvokeVoidAsync("powatchBlobUpload.uploadFrame", upload.UploadUrl, image))
                path = upload.Path;
        }
        finally
        {
            _capturing = false;
        }

        AddMoment(highlight, atUtc, path, previewUrl);
    }

    private void AddMoment(Highlight highlight, DateTimeOffset atUtc, string? imagePath, string? previewUrl = null)
    {
        _batcher.AddEvent(new SceneEventDto { AtUtc = atUtc, Kind = "Notable", Text = highlight.Reason, Score = highlight.Score, ImagePath = imagePath });
        Live.RecordMoment(atUtc, highlight.Reason, previewUrl);
        Notify();
    }

    /// <summary>Asks the server who each settled person or pet is, once per track.</summary>
    private void RecogniseStableTracks(TrackerFrame frame)
    {
        foreach (var track in frame.Active)
        {
            if (!CentroidTracker.IsPresence(track.Label) || track.Signature.Count == 0 || track.Age < RecogniseAfter) continue;
            if (Live.RegularFor(track.TrackId) is not null || !_observing.Add(track.TrackId)) continue;
            _ = RecogniseAsync(track);
        }
    }

    private async Task RecogniseAsync(TrackState track)
    {
        // Unanswered (offline or refused): this track stays unrecognised; it is asked again when it next enters.
        var result = await api.ObserveRegularAsync(new ObserveRegularRequestDto { Class = track.Label, Signature = [.. track.Signature] });
        if (result is null || !IsRunning) return;
        // Regulars stay anonymous ("Person 3"): nobody is asked to name them.
        Live.AssignRegular(track.TrackId, result.Regular, track.Signature);
        Notify();
    }

    private Task DemoTickAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var withCaption = _vlm.IsDue;
        var frame = _scene!.Next(now, withCaption);
        AddPixel(frame.Pixels);
        // The demo room is heard too, so the transcript and the story's sounds work without a microphone.
        var sound = _scene.Hear(now);
        _batcher.AddSound(now, sound.Level, sound.Level);
        if (sound.Speech is { } said) AddHeard(now, said);
        if (sound.Sound is { } label)
        {
            AddSound(now, label, 0.8);
            // In synthetic demo mode (no live mic), synthesize the matching procedural animal cue.
            if (CentroidTracker.IsPresence(label) && !string.Equals(label, "person", StringComparison.OrdinalIgnoreCase))
                Cue($"animal:{label.ToLowerInvariant()}", pan: 0.35, depth: 0.25, energy: Math.Clamp(sound.Level, 0.3, 1.0));
        }
        if (_demoStep++ % 4 == 0) AddDetections(now, frame.Detections);
        if (frame.Caption is { } caption)
        {
            _vlm.MarkRun();
            AddCaption(now, caption);
        }

        Live.DetectorModel ??= "synthetic scene";
        return Task.CompletedTask;
    }

    private async Task VlmTickAsync(CancellationToken ct)
    {
        // The grounded prompt doubles as the scene key: same objects, same counts, same prompt.
        var prompt = CaptionParser.Prompt(_inFrame ?? []);
        var scene = _inFrame is null ? null : prompt;
        if (!Captions || Paused || _vlmBusy || !_vlm.IsDueFor(scene) || _video is null) return;
        _vlmBusy = true;
        try
        {
            _vlm.MarkRun(scene);
            var result = await js.TryInvokeAsync<VlmResultPayload>("powatchInference.captureAndInfer", prompt, _video, CaptionParser.MaxNewTokens, CaptionModel);
            if (result is { IsAvailable: true })
            {
                var at = time.GetUtcNow();
                AddCaption(at, string.IsNullOrWhiteSpace(result.Caption) ? result.Activity : result.Caption, result.Embedding);
                foreach (var ocrLine in Live.RecordSceneExtras(at, result.OcrText, result.SceneRegions))
                    _batcher.AddCaption(at, ocrLine);
            }
        }
        finally
        {
            _vlmBusy = false;
        }
    }

    private async Task LoadDetectorAsync(ElementReference video, CancellationToken ct)
    {
        var info = await js.TryInvokeAsync<DetectorInfoPayload>("powatchDetector.load");
        if (ct.IsCancellationRequested) return;
        if (info is null)
        {
            Live.LastError = "The object detector could not be loaded; pixel stats continue.";
            Notify();
            return;
        }

        Live.DetectorModel = info.ModelId;
        Live.DetectorDevice = info.Dtype is null ? info.Device : $"{info.Device} · {info.Dtype}";
        s_detecting = this;
        await js.TryInvokeVoidAsync("powatchDetector.start", video, _self, 1000, CentroidTracker.LowScore, ReadPosture);
        Notify();
    }
}
