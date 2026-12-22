namespace PoWatch.Shared.Services;

/// <summary>
/// One detector box, with coordinates normalised to [0, 1] of the frame, and optionally its colour
/// signature and, for a person whose pose was read on this pass, their posture (null when it was not
/// read: the pose model looks only every few passes, and never at things that are not people).
/// </summary>
public sealed record Detection(string Label, double Score, double X0, double Y0, double X1, double Y1, IReadOnlyList<float>? Signature = null, Posture? Posture = null)
{
    public double CentreX => (X0 + X1) / 2;
    public double CentreY => (Y0 + Y1) / 2;
}

public sealed record TrackState(string TrackId, string Label, Detection Box, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc)
{
    /// <summary>The track's look, averaged over its sightings (empty until the detector sends one).</summary>
    public IReadOnlyList<float> Signature { get; init; } = [];

    /// <summary>The posture a person has settled into over their last few sightings (<see cref="PostureRules.Settled"/>).</summary>
    public Posture Posture { get; init; }

    public TimeSpan Age => LastSeenUtc - FirstSeenUtc;
}

public sealed record TrackEntered(string TrackId, string Label, string Edge, DateTimeOffset AtUtc);

public sealed record TrackExited(string TrackId, string Label, string Edge, DateTimeOffset AtUtc, double DwellSeconds);

/// <summary>What changed on one detector frame.</summary>
public sealed record TrackerFrame(
    IReadOnlyList<TrackState> Active,
    IReadOnlyList<TrackEntered> Entered,
    IReadOnlyList<TrackExited> Exited,
    IReadOnlyList<int> PresenceCells,
    IReadOnlyDictionary<string, int> CountsByLabel);

/// <summary>
/// Turns per-frame detections into tracks that persist across frames. Matching is per class:
/// best IoU first, then nearest centre within reach. A track that goes unseen for longer than the
/// gap is closed with its dwell time and the frame edge it was nearest when last seen, so brief
/// occlusions do not split one visitor into two.
/// <para>
/// With <paramref name="confirmAfter"/> set, a new track is on probation: it is not in frame, counted,
/// or entered until it has been seen on two passes at least that far apart, and one that vanishes
/// before then leaves silently. A one-frame phantom box (a reflection, a chair read as a person) or a
/// detector that drops and re-finds someone sitting still then no longer reads as a stream of visits.
/// </para>
/// </summary>
public sealed class CentroidTracker(TimeSpan? gap = null, TimeSpan? confirmAfter = null)
{
    /// <summary>The settings live sensing uses: an 8 s gap and a 2 s probation (see the class remarks).</summary>
    public static CentroidTracker ForLive() => new(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2));

    public const double MinScore = 0.5;

    /// <summary>A weaker box (at least this) may keep a track that already exists alive; it never starts one.</summary>
    public const double LowScore = 0.3;

    public const double MinIou = 0.3;
    public const double MaxCentreJump = 0.15;

    /// <summary>How far ahead a track's motion is projected, at most: past this a guess is worse than none.</summary>
    private const double MaxPredictSeconds = 1.5;

    private readonly Dictionary<string, (double X, double Y)> _velocity = new(StringComparer.Ordinal);

    /// <summary>Within this distance of a side, a track is said to have used that edge.</summary>
    public const double EdgeBand = 0.2;

    private const int Columns = 16;
    private const int Rows = 9;

    private static readonly HashSet<string> PresenceLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "person", "cat", "dog", "bird", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe"
    };

    private readonly TimeSpan _gap = gap ?? TimeSpan.FromSeconds(3);
    private readonly TimeSpan _confirmAfter = confirmAfter ?? TimeSpan.Zero;

    /// <summary>Tracks still on probation, with the edge they first showed at (reported when they are confirmed).</summary>
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    /// <summary>How many of a track's latest posture readings are weighed.</summary>
    private const int PostureReadings = 5;

    /// <summary>A posture nobody has read again for this long is no longer known (posture was switched off, or the model stopped).</summary>
    private static readonly TimeSpan PostureStale = TimeSpan.FromSeconds(20);

    private readonly Dictionary<string, TrackState> _tracks = [];
    private readonly Dictionary<string, (Queue<Posture> Recent, DateTimeOffset ReadUtc)> _postures = [];
    private int _nextId = 1;

    public IReadOnlyCollection<TrackState> Tracks => _tracks.Values;

    public TrackerFrame Update(DateTimeOffset atUtc, IReadOnlyList<Detection> detections)
    {
        ArgumentNullException.ThrowIfNull(detections);
        var confident = detections.Where(d => d.Score >= MinScore).ToList();
        var entered = new List<TrackEntered>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var byLabel in confident.GroupBy(d => d.Label, StringComparer.OrdinalIgnoreCase))
        {
            var candidates = _tracks.Values
                .Where(t => string.Equals(t.Label, byLabel.Key, StringComparison.OrdinalIgnoreCase) && !seen.Contains(t.TrackId))
                .ToList();

            // Greedy: strongest overlaps claim their tracks first. Each box is compared with where the
            // track should be by now (its motion projected), so a walker behind a chair keeps their id.
            var pairs = (from d in byLabel
                         from t in candidates
                         let expected = Predict(t, atUtc)
                         let iou = Iou(d, expected)
                         let jump = Math.Min(Distance(d, expected), Distance(d, t.Box))
                         where iou >= MinIou || jump <= MaxCentreJump
                         orderby iou descending, jump
                         select (Detection: d, Track: t)).ToList();

            var claimed = new HashSet<Detection>(ReferenceEqualityComparer.Instance);
            foreach (var (detection, track) in pairs)
            {
                if (claimed.Contains(detection) || seen.Contains(track.TrackId)) continue;
                claimed.Add(detection);
                seen.Add(track.TrackId);
                Follow(track, detection, atUtc);
                _tracks[track.TrackId] = track with
                {
                    Box = detection,
                    LastSeenUtc = atUtc,
                    Signature = Average(track.Signature, detection.Signature),
                    Posture = Settle(track.TrackId, detection.Posture, atUtc)
                };
            }

            foreach (var detection in byLabel.Where(d => !claimed.Contains(d)))
            {
                var id = $"T{_nextId++}";
                _tracks[id] = new TrackState(id, detection.Label, detection, atUtc, atUtc)
                {
                    Signature = detection.Signature ?? [],
                    Posture = Settle(id, detection.Posture, atUtc)
                };
                seen.Add(id);
                if (_confirmAfter > TimeSpan.Zero) _pending[id] = EdgeOf(detection);
                else entered.Add(new TrackEntered(id, detection.Label, EdgeOf(detection), atUtc));
            }
        }

        // Second pass: a half-hidden object scores low. It keeps a confirmed track it overlaps, no more.
        foreach (var faint in detections.Where(d => d.Score >= LowScore && d.Score < MinScore).OrderByDescending(d => d.Score))
            Sustain(faint, atUtc, seen);

        // Probation ends on a second sighting far enough after the first: the track comes in by its first edge.
        foreach (var (id, edge) in _pending.ToList())
        {
            if (!seen.Contains(id) || _tracks[id].Age < _confirmAfter) continue;
            _pending.Remove(id);
            entered.Add(new TrackEntered(id, _tracks[id].Label, edge, atUtc));
        }

        // A track that vanished while still on probation was never there: no exit, no visit.
        foreach (var id in _pending.Keys.Where(id => !seen.Contains(id) && atUtc - _tracks[id].LastSeenUtc > _gap).ToList())
        {
            _pending.Remove(id);
            _tracks.Remove(id);
            _postures.Remove(id);
            _velocity.Remove(id);
        }

        var exited = _tracks.Values
            .Where(t => !seen.Contains(t.TrackId) && atUtc - t.LastSeenUtc > _gap)
            .Select(t => new TrackExited(t.TrackId, t.Label, EdgeOf(t.Box), atUtc, (t.LastSeenUtc - t.FirstSeenUtc).TotalSeconds))
            .ToList();
        foreach (var exit in exited)
        {
            _tracks.Remove(exit.TrackId);
            _postures.Remove(exit.TrackId);
            _velocity.Remove(exit.TrackId);
        }

        var active = _tracks.Values.Where(t => seen.Contains(t.TrackId) && !_pending.ContainsKey(t.TrackId)).OrderBy(t => t.TrackId, StringComparer.Ordinal).ToList();

        return new TrackerFrame(
            active,
            entered,
            exited,
            active.Where(t => PresenceLabels.Contains(t.Label)).Select(t => Cell(t.Box)).ToList(),
            active.GroupBy(t => t.Label, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Keeps an existing track (never one still on probation) alive from a low-score box that overlaps where it should be.</summary>
    private void Sustain(Detection faint, DateTimeOffset atUtc, HashSet<string> seen)
    {
        var match = _tracks.Values
            .Where(t => !seen.Contains(t.TrackId) && !_pending.ContainsKey(t.TrackId) && string.Equals(t.Label, faint.Label, StringComparison.OrdinalIgnoreCase))
            .Select(t => (Track: t, Overlap: Iou(faint, Predict(t, atUtc))))
            .Where(m => m.Overlap >= MinIou)
            .OrderByDescending(m => m.Overlap)
            .Select(m => m.Track)
            .FirstOrDefault();
        if (match is null) return;

        seen.Add(match.TrackId);
        Follow(match, faint, atUtc);
        // A half-hidden look is a poor one, so the signature and posture stay as they were.
        _tracks[match.TrackId] = match with { Box = faint, LastSeenUtc = atUtc };
    }

    /// <summary>Where the track's box should be by <paramref name="atUtc"/> if it kept moving as it was.</summary>
    private Detection Predict(TrackState track, DateTimeOffset atUtc)
    {
        if (!_velocity.TryGetValue(track.TrackId, out var v)) return track.Box;
        var seconds = Math.Clamp((atUtc - track.LastSeenUtc).TotalSeconds, 0, MaxPredictSeconds);
        var (dx, dy) = (v.X * seconds, v.Y * seconds);
        return track.Box with { X0 = track.Box.X0 + dx, X1 = track.Box.X1 + dx, Y0 = track.Box.Y0 + dy, Y1 = track.Box.Y1 + dy };
    }

    /// <summary>Updates the track's velocity, half old and half new, so one jittery box does not fling the prediction.</summary>
    private void Follow(TrackState track, Detection next, DateTimeOffset atUtc)
    {
        var seconds = (atUtc - track.LastSeenUtc).TotalSeconds;
        if (seconds <= 0) return;
        var (x, y) = ((next.CentreX - track.Box.CentreX) / seconds, (next.CentreY - track.Box.CentreY) / seconds);
        _velocity[track.TrackId] = _velocity.TryGetValue(track.TrackId, out var had) ? ((had.X + x) / 2, (had.Y + y) / 2) : (x, y);
    }

    /// <summary>
    /// Adds a posture reading (when this pass took one) to a track's last few and returns what they
    /// settle on. A pass without a reading changes nothing, until the last one has gone stale.
    /// </summary>
    private Posture Settle(string trackId, Posture? reading, DateTimeOffset atUtc)
    {
        var known = _postures.TryGetValue(trackId, out var kept);
        if (reading is not { } posture)
        {
            if (!known) return Posture.Unknown;
            if (atUtc - kept.ReadUtc <= PostureStale) return PostureRules.Settled(kept.Recent);
            _postures.Remove(trackId);
            return Posture.Unknown;
        }

        var recent = known ? kept.Recent : new Queue<Posture>();
        recent.Enqueue(posture);
        if (recent.Count > PostureReadings) recent.Dequeue();
        _postures[trackId] = (recent, atUtc);
        return PostureRules.Settled(recent);
    }

    public static bool IsPresence(string label) => PresenceLabels.Contains(label);

    /// <summary>The side of the frame a box is nearest, or "None" when it is well inside.</summary>
    public static string EdgeOf(Detection box)
    {
        ArgumentNullException.ThrowIfNull(box);
        var distances = new (string Edge, double Distance)[]
        {
            ("Left", box.X0), ("Right", 1 - box.X1), ("Top", box.Y0), ("Bottom", 1 - box.Y1)
        };
        var nearest = distances.MinBy(d => d.Distance);
        return nearest.Distance <= EdgeBand ? nearest.Edge : "None";
    }

    /// <summary>Exponential average (30% new) so one odd frame cannot redefine a track's look.</summary>
    private static IReadOnlyList<float> Average(IReadOnlyList<float> current, IReadOnlyList<float>? incoming)
    {
        if (incoming is null || incoming.Count == 0) return current;
        if (current.Count != incoming.Count) return incoming;
        return current.Select((v, i) => (0.7f * v) + (0.3f * incoming[i])).ToArray();
    }

    private static int Cell(Detection box)
    {
        var column = Math.Clamp((int)(box.CentreX * Columns), 0, Columns - 1);
        var row = Math.Clamp((int)(box.CentreY * Rows), 0, Rows - 1);
        return row * Columns + column;
    }

    private static double Iou(Detection a, Detection b)
    {
        var ix = Math.Max(0, Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0));
        var iy = Math.Max(0, Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0));
        var intersection = ix * iy;
        var union = ((a.X1 - a.X0) * (a.Y1 - a.Y0)) + ((b.X1 - b.X0) * (b.Y1 - b.Y0)) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    private static double Distance(Detection a, Detection b) =>
        Math.Sqrt(Math.Pow(a.CentreX - b.CentreX, 2) + Math.Pow(a.CentreY - b.CentreY, 2));
}
