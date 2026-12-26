namespace PoWatch.Shared.Services;

/// <summary>One attributed spoken turn with observable acoustic prosody.</summary>
public sealed record SpeakerTurn(
    DateTimeOffset AtUtc,
    string Speaker,
    int Words,
    double? DurationSec,
    double? WordsPerMin,
    double? PitchHz,
    string AttributionSource);

/// <summary>Per-speaker share inside the current conversation.</summary>
public sealed record SpeakerShare(string Speaker, int Turns, int Words, double Share);

/// <summary>Summary of active speaker turns and turn-taking during a session.</summary>
public sealed record ConversationSummary(
    int TotalTurns,
    int TurnSwitches,
    string? LastSpeaker,
    IReadOnlyList<SpeakerShare> Shares);

/// <summary>
/// Fuses Whisper transcription timestamps with on-device WavLM voice matches and per-face visual
/// lip/jaw motion to attribute who spoke and measure conversation turn-taking. All state stays in
/// memory for the current session only.
/// </summary>
public sealed class ConversationTracker
{
    private const int MaxTurns = 40;
    private static readonly TimeSpan VisualWindow = TimeSpan.FromSeconds(6);

    private readonly List<VisualSample> _visual = [];
    private readonly List<SpeakerTurn> _turns = [];
    private readonly Dictionary<string, (int Turns, int Words)> _stats = new(StringComparer.Ordinal);
    private string? _lastSpeaker;
    private int _turnSwitches;
    private int _totalTurns;
    private int _totalWords;

    public IReadOnlyList<SpeakerTurn> RecentTurns => _turns;

    /// <summary>Records a visual lip/jaw activity reading from one visible face.</summary>
    public void ObserveVisualSpeech(DateTimeOffset atUtc, int slot, string displayName, double lipActivity, bool isTalking)
    {
        var label = string.IsNullOrWhiteSpace(displayName) ? $"Face {slot}" : displayName.Trim();
        _visual.Add(new VisualSample(atUtc, slot, label, Math.Clamp(lipActivity, 0, 1), isTalking));
        var cutoff = atUtc - VisualWindow;
        while (_visual.Count > 0 && _visual[0].AtUtc < cutoff) _visual.RemoveAt(0);
    }

    /// <summary>
    /// Chooses the most likely speaker using (1) WavLM voice match, (2) dominant visible lip/jaw
    /// movement during the utterance window, or (3) sole tracked regular in frame.
    /// </summary>
    public (string? Speaker, string Source) AttributeSpeaker(
        DateTimeOffset atUtc,
        double durationSec,
        string? voiceMatchedSpeaker,
        string? singleTrackedRegular)
    {
        if (!string.IsNullOrWhiteSpace(voiceMatchedSpeaker))
            return (voiceMatchedSpeaker.Trim(), "voice");

        var start = atUtc - TimeSpan.FromSeconds(1.5);
        var end = atUtc + TimeSpan.FromSeconds(Math.Max(durationSec, 2.0));
        var grouped = _visual
            .Where(v => v.AtUtc >= start && v.AtUtc <= end)
            .GroupBy(v => v.DisplayName, StringComparer.Ordinal)
            .Select(g => new
            {
                Name = g.Key,
                Score = g.Average(x => x.LipActivity + (x.IsTalking ? 0.25 : 0.0)),
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        if (grouped.Count > 0)
        {
            var top = grouped[0];
            var runnerUp = grouped.Count > 1 ? grouped[1].Score : 0.0;
            if (top.Score >= 0.08 && (runnerUp <= 0.01 || top.Score >= runnerUp * 1.35))
                return (top.Name, "visual-lip");
        }

        if (!string.IsNullOrWhiteSpace(singleTrackedRegular))
            return (singleTrackedRegular.Trim(), "sole-person");

        return (null, "unknown");
    }

    /// <summary>Records one spoken turn and updates turn-switch counts and speaker shares.</summary>
    public void RecordTurn(
        DateTimeOffset atUtc,
        string? speaker,
        string text,
        double? durationSec,
        double? wordsPerMin,
        double? pitchHz,
        string source)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var label = string.IsNullOrWhiteSpace(speaker) ? "Unknown" : speaker.Trim();
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words <= 0) return;

        if (_lastSpeaker is not null && !string.Equals(_lastSpeaker, label, StringComparison.Ordinal))
            _turnSwitches++;
        _lastSpeaker = label;
        _totalTurns++;
        _totalWords += words;

        var (t, w) = _stats.GetValueOrDefault(label);
        _stats[label] = (t + 1, w + words);

        _turns.Add(new SpeakerTurn(atUtc, label, words, durationSec, wordsPerMin, pitchHz, source));
        if (_turns.Count > MaxTurns) _turns.RemoveAt(0);
    }

    public ConversationSummary Summary()
    {
        var shares = _stats
            .OrderByDescending(kv => kv.Value.Words)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new SpeakerShare(
                kv.Key,
                kv.Value.Turns,
                kv.Value.Words,
                _totalWords > 0 ? Math.Round((double)kv.Value.Words / _totalWords, 2) : 0))
            .ToList();

        return new ConversationSummary(_totalTurns, _turnSwitches, _lastSpeaker, shares);
    }

    private readonly record struct VisualSample(DateTimeOffset AtUtc, int Slot, string DisplayName, double LipActivity, bool IsTalking);
}
