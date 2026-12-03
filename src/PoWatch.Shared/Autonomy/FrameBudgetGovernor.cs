namespace PoWatch.Shared.Autonomy;

/// <summary>
/// Staged curriculum progression used to calibrate, validate, and promote learned or adaptive policies
/// from deterministic synthetic scenes through live shadow-mode verification.
/// </summary>
public enum CurriculumStage
{
    SyntheticSandbox = 0,
    CleanSingleSubject = 1,
    MultiSubjectPerturbation = 2,
    LongHorizonShadowActive = 3,
}

/// <summary>Runtime switching mode for modular sensing and RL policies.</summary>
public enum PolicyMode
{
    Deterministic = 0,
    Shadow = 1,
    Active = 2,
}

/// <summary>
/// Modular policy contract allowing zero-cost switching between deterministic baselines, shadow-mode
/// evaluation, and active adaptive/RL policies.
/// </summary>
public interface ISensingPolicy
{
    string ModuleId { get; }
    PolicyMode Mode { get; }
    CurriculumStage Stage { get; }
    ushort PolicyEpoch { get; }
    double BudgetCapMicroseconds { get; }
    bool TryPromote(double candidateUtility, double baselineUtility, int constraintViolations, int shadowSamples);
    void FallbackToDeterministic();
}

/// <summary>Per-module budget allocation and live timing statistics.</summary>
public sealed record ModuleBudgetStats(
    string ModuleId,
    double CapMicroseconds,
    double LastMicroseconds,
    double P50Microseconds,
    double P95Microseconds,
    long Executions,
    long BudgetOverruns,
    long StaleDrops);

/// <summary>
/// Enforces the strict per-frame main-thread execution ceiling (&lt;= 1,000 us / 1.0 ms total,
/// 990 us allocated across all 20 modules, 850 us soft degradation threshold).
/// </summary>
public interface IFrameBudgetGovernor
{
    double HardFrameCapMicroseconds { get; }
    double SoftDegradeMicroseconds { get; }
    double CurrentFrameSpentMicroseconds { get; }
    bool ShouldDegrade { get; }
    void BeginFrame();
    bool CanRun(string moduleId, bool critical = false);
    void RecordExecution(string moduleId, double elapsedMicroseconds);
    void RecordStaleDrop(string moduleId);
    IReadOnlyList<ModuleBudgetStats> Snapshot();
}

/// <summary>
/// Fixed-overhead frame budget governor for all 20 PoWatch AI, autonomy, and RL modules.
/// Uses small circular sample windows per module so telemetry stays O(1) with zero per-frame allocations.
/// </summary>
public sealed class FrameBudgetGovernor : IFrameBudgetGovernor
{
    public const double DefaultHardCapUs = 1000.0;
    public const double DefaultSoftDegradeUs = 850.0;
    public const double AllocatedLedgerSumUs = 990.0;

    /// <summary>Explicit microsecond cap per module across all 20 systems (sum = 990 us &lt;= 1,000 us).</summary>
    public static readonly IReadOnlyDictionary<string, double> DefaultModuleCapsUs = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["01.CadenceGpuController"] = 35,
        ["02.SensorProtectionFsm"] = 25,
        ["03.ErgonomicNudgeGatekeeper"] = 30,
        ["04.SensingStackArbiter"] = 45,
        ["05.SubmodularHighlightScorer"] = 50,
        ["06.PanelSalienceSelector"] = 40,
        ["07.ObservationHtnPlanner"] = 45,
        ["08.DynamicReelPlanner"] = 40,
        ["09.OutboxFlushPlanner"] = 30,
        ["10.KalmanHungarianTracker"] = 75,
        ["11.OccupancyRhythmForecaster"] = 35,
        ["12.CallTurnViterbiPredictor"] = 45,
        ["13.SpatialFlowField"] = 65,
        ["14.FaceQualityGate"] = 55,
        ["15.MultivariateAnomalyEvaluator"] = 45,
        ["16.MultiPrototypeMemory"] = 55,
        ["17.QuantizedCaptionRing"] = 45,
        ["18.RlCaptionPolicy"] = 75,
        ["19.MicroActivityFusion"] = 80,
        ["20.SceneEmbeddingPolicy"] = 75,
    };

    private const int SampleRingSize = 32;
    private readonly Dictionary<string, ModuleTrack> _modules = new(StringComparer.Ordinal);
    private double _frameSpentUs;

    public FrameBudgetGovernor(double hardCapUs = DefaultHardCapUs, double softDegradeUs = DefaultSoftDegradeUs)
    {
        HardFrameCapMicroseconds = Math.Clamp(hardCapUs, 100.0, 2000.0);
        SoftDegradeMicroseconds = Math.Clamp(softDegradeUs, 50.0, HardFrameCapMicroseconds);
        foreach (var (id, cap) in DefaultModuleCapsUs)
        {
            _modules[id] = new ModuleTrack(id, cap);
        }
    }

    public double HardFrameCapMicroseconds { get; }
    public double SoftDegradeMicroseconds { get; }
    public double CurrentFrameSpentMicroseconds => _frameSpentUs;
    public bool ShouldDegrade => _frameSpentUs >= SoftDegradeMicroseconds;

    public void BeginFrame() => _frameSpentUs = 0;

    public bool CanRun(string moduleId, bool critical = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        var cap = _modules.TryGetValue(moduleId, out var track) ? track.CapUs : 50.0;
        if (critical)
        {
            return _frameSpentUs + cap <= HardFrameCapMicroseconds;
        }

        return _frameSpentUs < SoftDegradeMicroseconds && _frameSpentUs + cap <= HardFrameCapMicroseconds;
    }

    public void RecordExecution(string moduleId, double elapsedMicroseconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        var elapsed = double.IsFinite(elapsedMicroseconds) && elapsedMicroseconds >= 0 ? elapsedMicroseconds : 0;
        _frameSpentUs += elapsed;
        if (!_modules.TryGetValue(moduleId, out var track))
        {
            _modules[moduleId] = track = new ModuleTrack(moduleId, 50.0);
        }

        track.Record(elapsed);
    }

    public void RecordStaleDrop(string moduleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        if (!_modules.TryGetValue(moduleId, out var track))
        {
            _modules[moduleId] = track = new ModuleTrack(moduleId, 50.0);
        }

        track.StaleDrops++;
    }

    public IReadOnlyList<ModuleBudgetStats> Snapshot()
    {
        var list = new List<ModuleBudgetStats>(_modules.Count);
        foreach (var track in _modules.Values.OrderBy(m => m.ModuleId, StringComparer.Ordinal))
        {
            list.Add(track.ToStats());
        }

        return list;
    }

    private sealed class ModuleTrack(string moduleId, double capUs)
    {
        private readonly double[] _samples = new double[SampleRingSize];
        private readonly double[] _scratch = new double[SampleRingSize];
        private int _count;
        private int _head;

        public string ModuleId { get; } = moduleId;
        public double CapUs { get; } = capUs;
        public double LastUs { get; private set; }
        public long Executions { get; private set; }
        public long BudgetOverruns { get; private set; }
        public long StaleDrops { get; set; }

        public void Record(double elapsedUs)
        {
            LastUs = elapsedUs;
            Executions++;
            if (elapsedUs > CapUs) BudgetOverruns++;
            _samples[_head] = elapsedUs;
            _head = (_head + 1) % SampleRingSize;
            if (_count < SampleRingSize) _count++;
        }

        public ModuleBudgetStats ToStats()
        {
            if (_count == 0)
            {
                return new ModuleBudgetStats(ModuleId, CapUs, 0, 0, 0, 0, 0, StaleDrops);
            }

            Array.Copy(_samples, _scratch, _count);
            Array.Sort(_scratch, 0, _count);
            var p50 = _scratch[Math.Clamp((int)Math.Floor((_count - 1) * 0.50), 0, _count - 1)];
            var p95 = _scratch[Math.Clamp((int)Math.Floor((_count - 1) * 0.95), 0, _count - 1)];
            return new ModuleBudgetStats(ModuleId, CapUs, Math.Round(LastUs, 2), Math.Round(p50, 2), Math.Round(p95, 2), Executions, BudgetOverruns, StaleDrops);
        }
    }
}

/// <summary>
/// Enforces ADR 0004 (never-inferred traits) across every ML label map, audio classifier,
/// rule engine, and memory store so forbidden inferences cannot enter the pipeline.
/// </summary>
public static class NeverInferredGuard
{
    private static readonly string[] ForbiddenTokens =
    [
        "race", "ethnicity", "ethnic", "ancestry",
        "trustworth", "criminal", "deceit", "deception", "iq", "intelligence",
        "sexual_orientation", "sexuality",
        "illness", "disease", "sick", "fever", "cough", "sneeze", "snore", "snoring",
        "wheeze", "gasp", "vomit", "pregnant", "pregnancy", "disability", "disabled",
        "drunk", "intoxicated", "drinking", "alcohol", "diagnosis", "depression", "anxiety",
    ];

    /// <summary>True when a proposed label or feature name is permitted under ADR 0004.</summary>
    public static bool IsAllowedLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var lower = label.Trim().ToLowerInvariant();
        foreach (var token in ForbiddenTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal)) return false;
        }

        return true;
    }

    /// <summary>Filters a set of scored labels, stripping any ADR 0004 forbidden entries.</summary>
    public static IReadOnlyList<(string Label, double Score)> FilterAllowed(IEnumerable<(string Label, double Score)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var allowed = new List<(string Label, double Score)>();
        foreach (var item in items)
        {
            if (IsAllowedLabel(item.Label) && double.IsFinite(item.Score))
            {
                allowed.Add(item);
            }
        }

        return allowed;
    }
}
