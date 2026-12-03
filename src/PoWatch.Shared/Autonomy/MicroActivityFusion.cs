namespace PoWatch.Shared.Autonomy;

/// <summary>One scored observe-only room activity or acoustic event (Item 19, ADR 0004 filtered).</summary>
public readonly record struct MicroActivityEvent(string Label, double Confidence);

/// <summary>3-second trajectory &amp; audio summary dispatched to the micro-activity worker.</summary>
public readonly record struct MicroActivityInput(
    double AudioRms,
    double VoicedShare,
    double MotionMean,
    double PersonSpeed,
    bool Seated,
    bool PetInFrame);

/// <summary>Fused top-K micro-activity output produced by the worker.</summary>
public sealed record MicroActivityOutput(
    IReadOnlyList<MicroActivityEvent> TopEvents,
    double RmsFallbackLevel,
    bool VoicedFallback);

/// <summary>
/// Item 19: Async Multi-Modal Micro-Activity &amp; Acoustic-Event Classifier
/// (80 us cap: 45 us dispatch + 35 us ingest).
/// Fuses quantized audio-event worker probabilities with 3 s pose/trajectory features to tag
/// observe-only room events (typing, door_open, pet_vocal, appliance_hum, music, conversation, footsteps).
/// Strips all ADR 0004 health-adjacent audio labels and decays stale packets (soft = 500 ms, max = 2000 ms)
/// down to deterministic scalar RMS + voicing fallback.
/// </summary>
public sealed class MicroActivityFusion : ISensingPolicy
{
    public const string Id = "19.MicroActivityFusion";
    public const double DispatchCapUs = 45.0;
    public const double IngestCapUs = 35.0;
    public const double TotalBudgetCapUs = DispatchCapUs + IngestCapUs;
    public const double SoftStaleMs = 500.0;
    public const double MaxStaleMs = 2000.0;

    /// <summary>Permitted observe-only environmental activity taxonomy.</summary>
    public static readonly IReadOnlySet<string> AllowedEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "typing", "door_open", "pet_vocal", "appliance_hum", "music", "conversation", "footsteps", "quiet",
    };

    private readonly SpscObservationRing<MicroActivityInput> _obsRing = new(capacity: 4);
    private readonly DoubleBufferedActionSlot<MicroActivityOutput> _outputSlot = new(SoftStaleMs, MaxStaleMs);

    public string ModuleId => Id;
    public PolicyMode Mode { get; private set; } = PolicyMode.Active;
    public CurriculumStage Stage { get; private set; } = CurriculumStage.CleanSingleSubject;
    public ushort PolicyEpoch { get; private set; } = 1;
    public double BudgetCapMicroseconds => TotalBudgetCapUs;

    public uint Dispatch(double nowMs, in MicroActivityInput input) =>
        _obsRing.Enqueue(nowMs, PolicyEpoch, input);

    /// <summary>
    /// Publishes raw audio-classifier top-K labels from audio-worker.js, stripping any ADR 0004
    /// forbidden or out-of-taxonomy labels and fusing with the latest trajectory window.
    /// </summary>
    public void PublishWorkerClassification(
        uint frameSeq,
        double obsTimeMs,
        ushort epoch,
        IReadOnlyList<(string Label, double Score)> rawAudioEvents,
        in MicroActivityInput context)
    {
        var fused = new List<MicroActivityEvent>(4);
        foreach (var (rawLabel, rawScore) in NeverInferredGuard.FilterAllowed(rawAudioEvents))
        {
            var normalized = NormalizeLabel(rawLabel);
            if (normalized is null || !AllowedEvents.Contains(normalized)) continue;

            // Fuse acoustic probability with trajectory/visual context (temperature-calibrated).
            var boost = normalized switch
            {
                "typing" when context.Seated && context.MotionMean < 0.08 => 0.15,
                "footsteps" when context.PersonSpeed >= 0.03 => 0.20,
                "pet_vocal" when context.PetInFrame => 0.20,
                "conversation" when context.VoicedShare >= 0.30 => 0.15,
                _ => 0.0,
            };

            var conf = Math.Clamp(rawScore + boost, 0.0, 1.0);
            if (conf >= 0.25) fused.Add(new MicroActivityEvent(normalized, Math.Round(conf, 3)));
        }

        fused.Sort(static (a, b) => b.Confidence.CompareTo(a.Confidence));
        if (fused.Count > 4) fused.RemoveRange(4, fused.Count - 4);

        _outputSlot.Publish(
            frameSeq,
            obsTimeMs,
            epoch,
            new MicroActivityOutput(fused, context.AudioRms, context.VoicedShare >= 0.30));
    }

    /// <summary>Main-thread bounded ingest (&lt;= 35 us) with linear staleness decay to RMS + voicing fallback.</summary>
    public StaleIngestResult<MicroActivityOutput> Ingest(
        double nowMs,
        double currentRms,
        double currentVoicedShare,
        IFrameBudgetGovernor? governor = null)
    {
        var fallback = BuildDeterministicFallback(currentRms, currentVoicedShare);
        if (Mode == PolicyMode.Deterministic)
        {
            return new StaleIngestResult<MicroActivityOutput>(fallback, 1.0, 0.0, false, true, 0);
        }

        var result = _outputSlot.Ingest(
            nowMs,
            PolicyEpoch,
            fallback,
            blend: (fresh, _, weight) =>
            {
                var decayed = fresh.TopEvents
                    .Select(e => new MicroActivityEvent(e.Label, Math.Round(e.Confidence * weight, 3)))
                    .Where(e => e.Confidence >= 0.15)
                    .ToList();
                return new MicroActivityOutput(decayed, currentRms, currentVoicedShare >= 0.30);
            });

        if (result.UsedFallback) governor?.RecordStaleDrop(Id);
        return result;
    }

    public bool TryPromote(double candidateUtility, double baselineUtility, int constraintViolations, int shadowSamples)
    {
        if (constraintViolations > 0 || shadowSamples < 20 || candidateUtility <= baselineUtility) return false;
        Stage = CurriculumStage.LongHorizonShadowActive;
        Mode = PolicyMode.Active;
        PolicyEpoch++;
        return true;
    }

    public void FallbackToDeterministic()
    {
        Mode = PolicyMode.Deterministic;
        PolicyEpoch++;
        _outputSlot.Clear();
    }

    private static MicroActivityOutput BuildDeterministicFallback(double rms, double voicedShare)
    {
        var events = new List<MicroActivityEvent>(1);
        if (voicedShare >= 0.30) events.Add(new MicroActivityEvent("conversation", Math.Round(Math.Clamp(voicedShare, 0.3, 1.0), 3)));
        else if (rms < 0.02) events.Add(new MicroActivityEvent("quiet", 1.0));
        return new MicroActivityOutput(events, Math.Clamp(rms, 0.0, 1.0), voicedShare >= 0.30);
    }

    private static string? NormalizeLabel(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        if (s.Contains("keyboard", StringComparison.Ordinal) || s.Contains("typing", StringComparison.Ordinal)) return "typing";
        if (s.Contains("door", StringComparison.Ordinal) || s.Contains("knock", StringComparison.Ordinal)) return "door_open";
        if (s.Contains("bark", StringComparison.Ordinal) || s.Contains("meow", StringComparison.Ordinal) || s.Contains("pet", StringComparison.Ordinal)) return "pet_vocal";
        if (s.Contains("hum", StringComparison.Ordinal) || s.Contains("fan", StringComparison.Ordinal) || s.Contains("appliance", StringComparison.Ordinal)) return "appliance_hum";
        if (s.Contains("music", StringComparison.Ordinal) || s.Contains("guitar", StringComparison.Ordinal) || s.Contains("piano", StringComparison.Ordinal)) return "music";
        if (s.Contains("speech", StringComparison.Ordinal) || s.Contains("conversation", StringComparison.Ordinal) || s.Contains("talk", StringComparison.Ordinal)) return "conversation";
        if (s.Contains("footstep", StringComparison.Ordinal) || s.Contains("walk", StringComparison.Ordinal)) return "footsteps";
        return AllowedEvents.Contains(s) ? s : null;
    }
}
