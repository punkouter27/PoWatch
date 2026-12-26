namespace PoWatch.Client.Services;

// Shapes the sensing JS bridges send to .NET. They arrive as JSON text and are parsed with the
// source-generated PoWatchJsonContext, so nothing here depends on reflection surviving the trimmer.

public sealed class PixelSamplePayload
{
    public DateTimeOffset AtUtc { get; init; }
    public double Motion { get; init; }
    public double Luminance { get; init; }
    public List<float> Grid { get; init; } = [];
    public List<int> Palette { get; init; } = [];
    public int? ColorTempK { get; init; }
}

public sealed class DetectorInfoPayload
{
    public string ModelId { get; init; } = string.Empty;
    public string Device { get; init; } = string.Empty;
    /// <summary>The precision that passed calibration: fp16 or fp32 on WebGPU, q8 or fp32 on WASM.</summary>
    public string? Dtype { get; init; }
    public string? Reason { get; init; }
    public string[]? Rejected { get; init; }
    public string? GpuInfo { get; init; }
}

public sealed class VlmResultPayload
{
    public bool IsAvailable { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Activity { get; init; } = string.Empty;
    /// <summary>The model's reply, wrapped in &lt;S&gt;…&lt;E&gt;; the caption parser strips the markers.</summary>
    public string Caption { get; init; } = string.Empty;
    /// <summary>The caption's sentence embedding (MiniLM, unit length), or null when the embedder is unavailable.</summary>
    public float[]? Embedding { get; init; }
    /// <summary>Visible text strings read via Florence-2 OCR_WITH_REGION, if run on this pass.</summary>
    public string[]? OcrText { get; init; }
    /// <summary>Dense-region scene labels read via Florence-2 DENSE_REGION_CAPTION, if run on this pass.</summary>
    public string[]? SceneRegions { get; init; }
    /// <summary>Caption detail level: standard, detailed, or temporal.</summary>
    public string? DetailLevel { get; init; }
}

public sealed record SoundLabelPayload(string Label, double Score);

public sealed record SceneDepthPayload(List<double> Depths, List<string?> Apparel);

/// <summary>The caption worker's actual model and backend, separate from the pending selection.</summary>
public sealed record InferenceStatusPayload(string? ModelKey, string LoadState, string? Device, string? LoadError, string? ModelId = null, string? OllamaMissing = null);

/// <summary>
/// One browser model's load as its worker last reported it (powatchModels in worker-rpc.js). Phase is
/// downloading (Loaded/Total bytes), warming (built, first run under way), ready, failed, or lost (GPU reset).
/// At is when it was reported, in Unix milliseconds. Reason says why a model meant for WebGPU ended up on the CPU.
/// </summary>
public sealed record ModelLoadPayload(string Name, string Phase, string? Model = null, string? Device = null, string? Dtype = null,
    double Loaded = 0, double Total = 0, double? LoadMs = null, string? Error = null, double At = 0, string? Reason = null);

/// <summary>
/// The in-browser writing model (local-ai.js, "This browser" under WRITES): the browser's built-in model
/// or PoWatch's own, and how far it has loaded. Loaded/Total are bytes, or a 0–1 fraction for the built-in one.
/// </summary>
public sealed record LocalWriterPayload(bool Enabled, string? Engine = null, string Phase = "idle",
    double Loaded = 0, double Total = 0, string? Device = null, string? Error = null);

/// <summary>One batch waiting in the outbox (outbox.js), as its JSON text.</summary>
public sealed class OutboxEntryPayload
{
    public string Key { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string Json { get; init; } = string.Empty;
}

/// <summary>Live Optical Pulse HUD payload pushed at ~4 Hz to pulse-hud.js for 60 fps canvas rendering.</summary>
public sealed class PulseHudPayload
{
    public double? Bpm { get; init; }
    public double? BaselineBpm { get; init; }
    public double? DeltaBpm { get; init; }
    public double PeakHz { get; init; }
    public double SnrDb { get; init; }
    public double DeltaGreenPct { get; init; }
    public double SampleHz { get; init; }
    public string LockState { get; init; } = "Searching";
    public string Algorithm { get; init; } = "POS";
    public double? RespirationBpm { get; init; }
    public double? HrvRmssdMs { get; init; }
    public double? MeanIbiMs { get; init; }
    public double SpectrumMinHz { get; init; } = 0.75;
    public double SpectrumMaxHz { get; init; } = 3.5;
    public IReadOnlyList<double> Waveform { get; init; } = [];
    public IReadOnlyList<int> PeakIndices { get; init; } = [];
    public IReadOnlyList<double> Spectrum { get; init; } = [];
    public IReadOnlyList<double> NoiseCurve { get; init; } = [];
    public IReadOnlyList<double> BpmHistory { get; init; } = [];
    public IReadOnlyList<BehavioralTelemetryPoint> Behavior { get; init; } = [];
}
