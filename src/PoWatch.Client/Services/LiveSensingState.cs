using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>What the Live page shows while a session runs: counters, rates, rolling histories.</summary>
public sealed class LiveSensingState
{
    public const int HistoryLength = 240;
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(10);

    private readonly Queue<DateTimeOffset> _pixelTimes = new();
    private readonly List<double> _motion = [];
    private readonly float[] _heat = new float[144];

    public SessionDto? Session { get; set; }
    public bool Demo { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }

    public long PixelSamples { get; private set; }
    public double PixelHz { get; private set; }
    public double DetectorLatencyMs { get; set; }
    public string? DetectorModel { get; set; }
    public string? DetectorDevice { get; set; }
    public string? DetectorFallbackReason { get; set; }
    public string? DetectorFallbackDetails { get; set; }

    public int PeopleNow { get; private set; }
    public int AnimalsNow { get; private set; }
    public IReadOnlyDictionary<string, int> ClassesNow { get; private set; } = new Dictionary<string, int>();
    public IReadOnlyList<TrackState> Tracks { get; private set; } = [];
    public long Visits { get; private set; }

    /// <summary>How long the current sitting stretch has lasted (<see cref="SittingStreak"/>); zero when nobody is in one.</summary>
    public TimeSpan SittingFor { get; set; }
    public int PeakConcurrency { get; private set; }
    public IReadOnlyDictionary<string, int> ClassesSeen => _classesSeen;
    private readonly Dictionary<string, int> _classesSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many of each presence class were in frame on each recent detector pass.</summary>
    public const int ClassHistoryLength = 120;
    private readonly Dictionary<string, List<int>> _classHistory = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The counts for one class over the last <see cref="ClassHistoryLength"/> passes (empty if unseen).</summary>
    public IReadOnlyList<int> ClassHistory(string name) => _classHistory.TryGetValue(name, out var counts) ? counts : [];

    /// <summary>Live zero-shot scene activity tag derived from detections, posture, motion, and sound.</summary>
    public string SceneActivity =>
        PeopleNow == 0 ? "Empty room"
        : Motion > 0.14 ? "Moving around"
        : SoundLevel > 0.35 ? LoudWord()
        : SittingFor >= TimeSpan.FromSeconds(15) ? "Working at desk"
        : "Present & calm";

    /// <summary>
    /// What a loud room is, by what was last heard: words heard lately read as speaking, a named sound
    /// (music, a dog) as hearing it. A loud room is not called a conversation unless words were heard.
    /// </summary>
    private string LoudWord()
    {
        var now = DateTimeOffset.UtcNow;
        if (LastHeardUtc is { } heard && now - heard < RecentSound) return "Speaking";
        if (LastSound is { Length: > 0 } sound && LastSoundUtc is { } at && now - at < RecentSound)
            return $"Hearing {sound.ToLowerInvariant()}";
        return "Noisy";
    }

    private static readonly TimeSpan RecentSound = TimeSpan.FromSeconds(20);

    /// <summary>When words were last heard (speech transcribed), for <see cref="SceneActivity"/>.</summary>
    public DateTimeOffset? LastHeardUtc { get; private set; }

    public double Motion { get; private set; }
    public IReadOnlyList<double> MotionHistory => _motion;

    /// <summary>1-minute average series for time-varying numeric metrics.</summary>
    public MinuteSeries MotionMinutes { get; } = new();
    public MinuteSeries LightMinutes { get; } = new();
    public MinuteSeries SoundMinutes { get; } = new();
    public MinuteSeries PeopleMinutes { get; } = new();

    /// <summary>The room's mean brightness in [0, 1] from the latest pixel sample (null before the first).</summary>
    public double? Light { get; private set; }

    /// <summary>Approximate correlated color temperature in Kelvin (warm ~2800K to cool ~7000K).</summary>
    public int? ColorTempKelvin { get; private set; }

    /// <summary>Plain-language lighting tone derived from <see cref="ColorTempKelvin"/>.</summary>
    public string? LightingTone => ColorTempKelvin is not { } k ? null : k < 3800 ? "Warm" : k > 5600 ? "Cool" : "Neutral";

    /// <summary>Latest visible OCR strings extracted from the scene (Florence-2).</summary>
    public IReadOnlyList<string> LatestOcr { get; private set; } = [];

    /// <summary>Latest dense-region labels describing smaller scene details (Florence-2).</summary>
    public IReadOnlyList<string> SceneRegions { get; private set; } = [];

    /// <summary>Recent concurrent AudioSet sound labels heard in the last minute.</summary>
    public IReadOnlyList<string> ActiveSounds => _activeSounds.Select(s => s.Label).ToList();
    private readonly List<(string Label, DateTimeOffset AtUtc)> _activeSounds = [];

    /// <summary>Latest acoustic prosody measurements from the most recent utterance.</summary>
    public AudioProsodyReadout? LatestProsody { get; private set; }

    /// <summary>Current person–object interactions detected in the scene.</summary>
    public IReadOnlyList<ActiveInteraction> ActiveInteractions { get; set; } = [];

    /// <summary>Latest depth-aware spatial scene graph snapshot.</summary>
    public SceneGraphSnapshot? SceneGraph { get; set; }

    // Session-wide accumulators so every rich live signal persists into SessionSummaryDto for Journal.
    private readonly List<string> _allOcr = [];
    private readonly List<string> _allRegions = [];
    private readonly List<string> _allSounds = [];
    private readonly List<string> _allApparel = [];
    private readonly List<string> _allRelations = [];
    private long _colorTempSum;
    private int _colorTempCount;
    private double _wpmSum;
    private int _wpmCount;
    private double _pitchSum;
    private int _pitchCount;

    public IReadOnlyList<string> AllOcrText => _allOcr;
    public IReadOnlyList<string> AllSceneRegions => _allRegions;
    public IReadOnlyList<string> AllSoundsHeard => _allSounds;
    public IReadOnlyList<string> AllApparelColors => _allApparel;
    public IReadOnlyList<string> AllSpatialRelations => _allRelations;
    public int? MeanColorTempKelvin => _colorTempCount == 0 ? null : (int)Math.Round((double)_colorTempSum / _colorTempCount);
    public double? MeanWordsPerMin => _wpmCount == 0 ? null : Math.Round(_wpmSum / _wpmCount, 0);
    public double? MeanPitchHz => _pitchCount == 0 ? null : Math.Round(_pitchSum / _pitchCount, 0);

    /// <summary>Exponentially smoothed motion per grid cell, for the overlay.</summary>
    public IReadOnlyList<float> Heat => _heat;

    /// <summary>The microphone: "listening", why it could not, or null when it was not asked to.</summary>
    public string? AudioStatus { get; set; }

    /// <summary>The latest sound the classifier named, and when.</summary>
    public string? LastSound { get; private set; }
    public DateTimeOffset? LastSoundUtc { get; private set; }

    /// <summary>Latest microphone loudness level in [0, 1].</summary>
    public double SoundLevel { get; private set; }

    /// <summary>When the latest highlight snapshot was captured, for HUD feedback.</summary>
    public DateTimeOffset? LastSnapshotUtc { get; private set; }

    /// <summary>Everything this session saw, said, heard, and who came and went, newest last: Live's narration.</summary>
    public IReadOnlyList<TimelineEntry> Narration => _narration;
    private readonly List<TimelineEntry> _narration = [];
    public const int NarrationLength = 200;

    private void Narrate(TimelineEntry entry)
    {
        _narration.Add(entry);
        if (_narration.Count > NarrationLength) _narration.RemoveAt(0);
    }

    public void RecordHeard(DateTimeOffset atUtc, string text, string? speaker = null, AudioProsodyReadout? prosody = null)
    {
        LastHeardUtc = atUtc;
        if (prosody is not null)
        {
            LatestProsody = prosody;
            if (prosody.WordsPerMin is { } wpm && wpm is >= 20 and <= 350)
            {
                _wpmSum += wpm;
                _wpmCount++;
            }
            if (prosody.PitchHz is { } hz && hz is >= 60 and <= 450)
            {
                _pitchSum += hz;
                _pitchCount++;
            }
        }
        Narrate(new TimelineEntry(atUtc, "speech", text, speaker));
    }

    public void RecordSound(DateTimeOffset atUtc, string label)
    {
        LastSound = label;
        LastSoundUtc = atUtc;
        _activeSounds.RemoveAll(s => string.Equals(s.Label, label, StringComparison.OrdinalIgnoreCase) || atUtc - s.AtUtc > TimeSpan.FromSeconds(60));
        _activeSounds.Insert(0, (label, atUtc));
        if (_activeSounds.Count > 5) _activeSounds.RemoveAt(_activeSounds.Count - 1);
        AddUnique(_allSounds, label, 15);
        Narrate(new TimelineEntry(atUtc, "sound", label));
    }

    public void RecordLighting(int? colorTempK)
    {
        if (colorTempK is { } k && k > 0)
        {
            ColorTempKelvin = k;
            _colorTempSum += k;
            _colorTempCount++;
        }
    }

    public void RecordSceneGraph(SceneGraphSnapshot snapshot)
    {
        SceneGraph = snapshot;
        foreach (var node in snapshot.Nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.ApparelColor))
                AddUnique(_allApparel, node.ApparelColor, 8);
        }
        foreach (var rel in snapshot.Relations)
        {
            AddUnique(_allRelations, $"{rel.Subject} {rel.Predicate} {rel.Target}", 8);
        }
    }

    public IReadOnlyList<string> RecordSceneExtras(DateTimeOffset atUtc, string[]? ocrText, string[]? sceneRegions)
    {
        var newOcrLines = new List<string>();
        if (ocrText is { Length: > 0 })
        {
            var cleaned = ocrText.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
            if (cleaned.Count > 0)
            {
                foreach (var t in cleaned) AddUnique(_allOcr, t, 20);
                var changed = !cleaned.SequenceEqual(LatestOcr, StringComparer.OrdinalIgnoreCase);
                LatestOcr = cleaned;
                if (changed)
                {
                    var line = $"Visible text: {string.Join(" · ", cleaned.Take(4))}";
                    Narrate(new TimelineEntry(atUtc, "caption", line));
                    newOcrLines.Add(line);
                }
            }
        }
        if (sceneRegions is { Length: > 0 })
        {
            var cleaned = sceneRegions.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
            if (cleaned.Count > 0)
            {
                foreach (var r in cleaned) AddUnique(_allRegions, r, 20);
                SceneRegions = cleaned;
            }
        }
        return newOcrLines;
    }

    private static void AddUnique(List<string> list, string value, int max)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || list.Count >= max) return;
        if (!list.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
            list.Add(trimmed);
    }

    public void RecordInteraction(DateTimeOffset atUtc, string text) =>
        Narrate(new TimelineEntry(atUtc, "caption", text));

    public void RecordSoundLevel(double mean)
    {
        SoundLevel = Math.Clamp(mean, 0, 1);
        SoundMinutes.Add(SoundLevel, DateTimeOffset.UtcNow);
    }

    public void RecordMoment(DateTimeOffset atUtc, string reason, string? imageUrl = null)
    {
        LastSnapshotUtc = atUtc;
        Narrate(new TimelineEntry(atUtc, "moment", reason, ImageUrl: imageUrl));
    }

    public DateTimeOffset? LastCaptionUtc { get; private set; }

    public long BatchesSent { get; set; }
    public long RejectedBatches { get; set; }
    public int PendingBatches { get; set; }
    public long LostTicks { get; set; }
    public string? LastError { get; set; }

    public void RecordPixel(PixelSample sample, DateTimeOffset nowUtc)
    {
        PixelSamples++;
        PixelHz = Rate(_pixelTimes, nowUtc);
        Motion = sample.Motion;
        Light = sample.Luminance;
        Push(_motion, sample.Motion);
        MotionMinutes.Add(sample.Motion, nowUtc);
        LightMinutes.Add(sample.Luminance, nowUtc);
        if (sample.Grid.Count == _heat.Length)
        {
            for (var i = 0; i < _heat.Length; i++) _heat[i] = (0.85f * _heat[i]) + (0.15f * sample.Grid[i]);
        }
    }

    public void RecordDetections(TrackerFrame frame, DateTimeOffset nowUtc)
    {
        ClassesNow = frame.CountsByLabel;
        Tracks = frame.Active;
        PeopleNow = frame.CountsByLabel.GetValueOrDefault("person");
        PeopleMinutes.Add(PeopleNow, nowUtc);
        AnimalsNow = frame.CountsByLabel.Where(kv => kv.Key != "person" && CentroidTracker.IsPresence(kv.Key)).Sum(kv => kv.Value);
        PeakConcurrency = Math.Max(PeakConcurrency, PeopleNow + AnimalsNow);

        // One point per pass for every presence class ever seen, so a class that leaves goes to zero
        // instead of the line stopping at its last sighting.
        foreach (var name in _classesSeen.Keys.Concat(ClassesNow.Keys)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(CentroidTracker.IsPresence))
        {
            if (!_classHistory.TryGetValue(name, out var counts)) _classHistory[name] = counts = [];
            counts.Add(ClassesNow.GetValueOrDefault(name));
            if (counts.Count > ClassHistoryLength) counts.RemoveAt(0);
        }

        TrackObjectChanges(nowUtc);

        foreach (var entered in frame.Entered)
        {
            _classesSeen[entered.Label] = _classesSeen.GetValueOrDefault(entered.Label) + 1;
            if (!CentroidTracker.IsPresence(entered.Label)) continue;
            Visits++;
            Narrate(new TimelineEntry(nowUtc, "enter", entered.Label, RegularFor(entered.TrackId)?.DisplayName, TrackId: entered.TrackId));
        }

        // Called before the tracker forgets them, so a recognised regular leaves by name.
        foreach (var exited in frame.Exited.Where(t => CentroidTracker.IsPresence(t.Label)))
            Narrate(new TimelineEntry(nowUtc, "exit", exited.Label, RegularFor(exited.TrackId)?.DisplayName, TrackId: exited.TrackId));
    }

    /// <summary>Recognition lands a moment after a track comes in: its lines so far take the name.</summary>
    private void NameLines(string trackId, string name)
    {
        for (var i = 0; i < _narration.Count; i++)
        {
            if (_narration[i].TrackId == trackId && _narration[i].Who != name) _narration[i] = _narration[i] with { Who = name };
        }
    }

    private readonly Dictionary<string, RegularDto> _regularByTrack = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RegularDto> _regularsSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _regularLastSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _regularSessionSeconds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _regularColors = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastDetectionUtc;

    public RegularDto? RegularFor(string trackId) => _regularByTrack.GetValueOrDefault(trackId);

    /// <summary>The regulars recognised this session, one per person, in the order they were first recognised.</summary>
    public IReadOnlyList<RegularDto> Regulars => _regularsSeen.Values.ToList();

    /// <summary>When a regular was last seen in this session.</summary>
    public DateTimeOffset? RegularLastSeen(string regularId) => _regularLastSeen.TryGetValue(regularId, out var at) ? at : null;

    /// <summary>How many seconds a regular has been in view during this session.</summary>
    public double RegularSessionSeconds(string regularId) => _regularSessionSeconds.GetValueOrDefault(regularId);

    /// <summary>Anonymous dominant appearance colour swatch for a regular, derived from their histogram.</summary>
    public string? RegularColor(string regularId) => _regularColors.GetValueOrDefault(regularId);

    /// <summary>The name of a regular seen this session, by id; null when they have not been.</summary>
    public string? RegularNamed(string regularId) => _regularsSeen.TryGetValue(regularId, out var r) ? r.DisplayName : null;

    /// <summary>Names a regular took from the face recognised on them (<see cref="NameRegular"/>), by regular id.</summary>
    private readonly Dictionary<string, string> _nameByRegular = new(StringComparer.Ordinal);

    /// <summary>
    /// Gives a regular the name of the person whose face was recognised on them (the name People shows), so
    /// Camera, Who's here, Known people and the narration all call one person the same thing.
    /// </summary>
    public void NameRegular(string regularId, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || _nameByRegular.GetValueOrDefault(regularId) == name) return;
        _nameByRegular[regularId] = name;
        if (_regularsSeen.TryGetValue(regularId, out var seen)) _regularsSeen[regularId] = Renamed(seen, name);
        foreach (var (trackId, regular) in _regularByTrack.Where(kv => kv.Value.Id == regularId).ToList())
        {
            _regularByTrack[trackId] = Renamed(regular, name);
            NameLines(trackId, name);
        }
    }

    private static RegularDto Renamed(RegularDto r, string name) => new()
    {
        Id = r.Id,
        Class = r.Class,
        DisplayName = name,
        FirstSeenUtc = r.FirstSeenUtc,
        LastSeenUtc = r.LastSeenUtc,
        Visits = r.Visits,
        DwellSeconds = r.DwellSeconds,
    };

    public void AssignRegular(string trackId, RegularDto regular, IReadOnlyList<float>? signature = null)
    {
        if (_nameByRegular.TryGetValue(regular.Id, out var name)) regular = Renamed(regular, name);
        _regularByTrack[trackId] = regular;
        _regularsSeen[regular.Id] = regular;
        _regularLastSeen[regular.Id] = DateTimeOffset.UtcNow;
        if (ColorNamer.HexFromSignature(signature) is { } hex) _regularColors[regular.Id] = hex;
        NameLines(trackId, regular.DisplayName);
    }

    public void UpdateRegularPresence(DateTimeOffset nowUtc)
    {
        var dt = _lastDetectionUtc is { } last ? Math.Clamp((nowUtc - last).TotalSeconds, 0, 5) : 0;
        _lastDetectionUtc = nowUtc;
        var activeRegularIds = Tracks.Select(t => RegularFor(t.TrackId)?.Id).OfType<string>().Distinct(StringComparer.Ordinal);
        foreach (var id in activeRegularIds)
        {
            _regularLastSeen[id] = nowUtc;
            if (dt > 0) _regularSessionSeconds[id] = _regularSessionSeconds.GetValueOrDefault(id) + dt;
        }
    }

    public void ForgetTrack(string trackId) => _regularByTrack.Remove(trackId);

    /// <summary>What has appeared in or gone from the scene since it settled, newest first (things, not people or pets).</summary>
    public IReadOnlyList<ObjectChange> ObjectChanges => _objectChanges;

    /// <summary>Things seen in the first half-minute are the room as it is, not news.</summary>
    private static readonly TimeSpan SceneSettles = TimeSpan.FromSeconds(30);

    /// <summary>How long a thing must stay to have appeared, and stay gone to have left (the detector misses things now and then).</summary>
    private static readonly TimeSpan AppearsAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GoneAfter = TimeSpan.FromSeconds(30);
    private const int ObjectChangesKept = 12;

    private readonly Dictionary<string, bool> _objectSettled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _objectFlipping = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ObjectChange> _objectChanges = [];
    private DateTimeOffset? _firstDetectionUtc;

    /// <summary>
    /// Settles each thing's in-or-out state with a little hysteresis and notes the flips: "laptop appeared
    /// 14:32", "cup gone 14:50". A static list of what is in the room says nothing new; a change does.
    /// </summary>
    private void TrackObjectChanges(DateTimeOffset nowUtc)
    {
        _firstDetectionUtc ??= nowUtc;
        var settling = nowUtc - _firstDetectionUtc.Value < SceneSettles;
        foreach (var name in ClassesNow.Keys.Concat(_objectSettled.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (CentroidTracker.IsPresence(name)) continue;
            var present = ClassesNow.GetValueOrDefault(name) > 0;
            var settled = _objectSettled.GetValueOrDefault(name);
            if (present == settled)
            {
                _objectFlipping.Remove(name);
                continue;
            }
            if (settling && present)
            {
                _objectSettled[name] = true;
                continue;
            }
            if (!_objectFlipping.TryGetValue(name, out var since))
            {
                _objectFlipping[name] = nowUtc;
                continue;
            }
            if (nowUtc - since < (present ? AppearsAfter : GoneAfter)) continue;
            _objectSettled[name] = present;
            _objectFlipping.Remove(name);
            _objectChanges.Insert(0, new ObjectChange(since, name, present));
            if (_objectChanges.Count > ObjectChangesKept) _objectChanges.RemoveAt(_objectChanges.Count - 1);
        }
    }

    public void RecordCaption(ParsedCaption caption, DateTimeOffset atUtc)
    {
        LastCaptionUtc = atUtc;
        Narrate(new TimelineEntry(atUtc, "caption", caption.Text));
    }

    private static void Push(List<double> history, double value)
    {
        history.Add(value);
        if (history.Count > HistoryLength) history.RemoveAt(0);
    }

    private static double Rate(Queue<DateTimeOffset> times, DateTimeOffset nowUtc)
    {
        times.Enqueue(nowUtc);
        while (times.Count > 0 && nowUtc - times.Peek() > RateWindow) times.Dequeue();
        return times.Count / RateWindow.TotalSeconds;
    }
}

/// <summary>A thing that appeared in (or went from) the scene, at the moment it first did.</summary>
public sealed record ObjectChange(DateTimeOffset AtUtc, string Name, bool Appeared);

/// <summary>Observable acoustic prosody from one transcribed utterance (never stores raw audio).</summary>
public sealed record AudioProsodyReadout(double? DurationSec, double? WordsPerMin, double? PitchHz, double? RmsDb, double? VoicedShare);

/// <summary>
/// What the recap card shows: the session, how long the tab was away (null when the session just
/// stopped), and the long-exposure PNG data URL (null when nobody moved).
/// </summary>
public sealed record SessionRecap(SessionDto Session, TimeSpan? AwayFor);
