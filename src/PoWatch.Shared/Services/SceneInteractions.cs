namespace PoWatch.Shared.Services;

/// <summary>One active person–object interaction or temporal activity inferred from spatial overlap and motion.</summary>
public sealed record ActiveInteraction(string PersonLabel, string Activity, string? ObjectLabel, double Confidence);

/// <summary>
/// Infers concrete human–object interactions (drinking, using laptop/phone, reading, with pet,
/// carrying bag, seated/resting) and temporal activities (standing up, sitting down, pacing) from
/// tracked bounding boxes, posture, and gaze. Strictly observable kinematic/spatial rules only.
/// </summary>
public sealed class SceneInteractions
{
    private static readonly TimeSpan EventCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxStep = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, TrackMotion> _motion = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastEventAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _activitySeconds = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastTick;

    public IReadOnlyList<ActiveInteraction> Active { get; private set; } = [];

    public IReadOnlyDictionary<string, double> ActivitySeconds => _activitySeconds;

    /// <summary>Updates active interactions from one tracker frame and returns newly started notable event labels.</summary>
    public IReadOnlyList<string> Observe(
        DateTimeOffset atUtc,
        TrackerFrame frame,
        IReadOnlyList<BodyReadout> bodies,
        IReadOnlyList<FaceReadout> faces,
        Func<string, string?> nameForTrack)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(bodies);
        ArgumentNullException.ThrowIfNull(faces);
        ArgumentNullException.ThrowIfNull(nameForTrack);

        var dt = _lastTick is { } last && atUtc > last && atUtc - last <= MaxStep
            ? (atUtc - last).TotalSeconds
            : 0;
        _lastTick = atUtc;

        var people = frame.Active.Where(t => string.Equals(t.Label, "person", StringComparison.OrdinalIgnoreCase)).ToList();
        var objects = frame.Active.Where(t => !string.Equals(t.Label, "person", StringComparison.OrdinalIgnoreCase)).ToList();
        var singleGaze = faces.Count == 1 ? faces[0].GazeTarget : null;
        var singleBody = bodies.Count == 1 ? bodies[0] : null;
        var current = new List<ActiveInteraction>();
        var events = new List<string>();
        var seenPeople = new HashSet<string>(StringComparer.Ordinal);

        foreach (var person in people)
        {
            seenPeople.Add(person.TrackId);
            var label = nameForTrack(person.TrackId) ?? "Someone";
            var state = _motion.TryGetValue(person.TrackId, out var existing) ? existing : (_motion[person.TrackId] = new TrackMotion());

            if (state.LastPosture is { } prevPosture && prevPosture != person.Posture && person.Posture != Posture.Unknown && prevPosture != Posture.Unknown)
            {
                var transition = (prevPosture, person.Posture) switch
                {
                    (Posture.Sitting, Posture.Standing) => "stood up",
                    (Posture.Standing, Posture.Sitting) => "sat down",
                    (_, Posture.Lying) => "lay down",
                    (Posture.Lying, Posture.Standing or Posture.Sitting) => "got up",
                    _ => null,
                };
                if (transition is not null && ShouldEmit(atUtc, $"{person.TrackId}:{transition}"))
                    events.Add($"{label} {transition}");
            }
            state.LastPosture = person.Posture;

            var pacing = state.ObservePosition(atUtc, person.Box.CentreX);
            if (pacing)
            {
                AddInteraction(current, new ActiveInteraction(label, "Pacing", null, 0.75), dt);
                if (ShouldEmit(atUtc, $"{person.TrackId}:pacing")) events.Add($"{label} pacing");
            }

            if (singleBody is { Activity: BodyActivity.Waving or BodyActivity.Stretching } bodyAct)
            {
                var act = bodyAct.Activity == BodyActivity.Waving ? "Waving" : "Stretching";
                AddInteraction(current, new ActiveInteraction(label, act, null, 0.8), dt);
                if (ShouldEmit(atUtc, $"{person.TrackId}:{act}")) events.Add($"{label} {act.ToLowerInvariant()}");
            }

            var pBox = person.Box;
            var pHeight = Math.Max(0.05, pBox.Y1 - pBox.Y0);
            var upperY1 = pBox.Y0 + (pHeight * 0.45);
            var upper = pBox with { Y1 = upperY1 };

            foreach (var obj in objects)
            {
                var objLabel = obj.Label.ToLowerInvariant();
                var iou = Iou(pBox, obj.Box);
                var dist = Distance(pBox.CentreX, pBox.CentreY, obj.Box.CentreX, obj.Box.CentreY);

                if (objLabel is "cup" or "bottle" or "wine glass" && Overlaps(upper, obj.Box))
                {
                    AddInteraction(current, new ActiveInteraction(label, "Drinking", objLabel, 0.8), dt);
                    if (ShouldEmit(atUtc, $"{person.TrackId}:drink:{objLabel}")) events.Add($"{label} drinking ({objLabel})");
                }
                else if (objLabel is "laptop" or "keyboard" or "mouse" && (iou > 0.02 || dist < 0.22))
                {
                    AddInteraction(current, new ActiveInteraction(label, "Using laptop", objLabel, 0.75), dt);
                }
                else if (objLabel == "cell phone" && (Overlaps(pBox, obj.Box) || dist < 0.16))
                {
                    var conf = singleGaze == "Desk / down" ? 0.9 : 0.72;
                    AddInteraction(current, new ActiveInteraction(label, "Using phone", objLabel, conf), dt);
                }
                else if (objLabel == "book" && (Overlaps(pBox, obj.Box) || dist < 0.20))
                {
                    AddInteraction(current, new ActiveInteraction(label, "Reading", objLabel, 0.75), dt);
                }
                else if (objLabel is "dog" or "cat" or "bird" && dist < 0.22)
                {
                    AddInteraction(current, new ActiveInteraction(label, "With pet", objLabel, 0.8), dt);
                    if (ShouldEmit(atUtc, $"{person.TrackId}:pet:{objLabel}")) events.Add($"{label} with {objLabel}");
                }
                else if (objLabel is "backpack" or "handbag" or "suitcase" && Overlaps(pBox, obj.Box) && state.RecentTravel > 0.06)
                {
                    AddInteraction(current, new ActiveInteraction(label, "Carrying bag", objLabel, 0.7), dt);
                }
                else if (objLabel is "couch" or "bed" && iou > 0.08 && person.Posture == Posture.Lying)
                {
                    AddInteraction(current, new ActiveInteraction(label, "Resting", objLabel, 0.75), dt);
                }
                else if (objLabel is "chair" or "couch" && iou > 0.08 && person.Posture == Posture.Sitting)
                {
                    AddInteraction(current, new ActiveInteraction(label, "Seated", objLabel, 0.7), dt);
                }
            }
        }

        foreach (var gone in _motion.Keys.Where(id => !seenPeople.Contains(id)).ToList())
            _motion.Remove(gone);

        Active = [.. current
            .GroupBy(i => (i.PersonLabel, i.Activity))
            .Select(g => g.OrderByDescending(x => x.Confidence).First())
            .Take(8)];

        return events;
    }

    public void Clear()
    {
        _motion.Clear();
        _lastEventAt.Clear();
        _activitySeconds.Clear();
        _lastTick = null;
        Active = [];
    }

    private void AddInteraction(List<ActiveInteraction> list, ActiveInteraction item, double dt)
    {
        list.Add(item);
        if (dt > 0) _activitySeconds[item.Activity] = _activitySeconds.GetValueOrDefault(item.Activity) + dt;
    }

    private bool ShouldEmit(DateTimeOffset atUtc, string key)
    {
        if (_lastEventAt.TryGetValue(key, out var last) && atUtc - last < EventCooldown) return false;
        _lastEventAt[key] = atUtc;
        return true;
    }

    private static bool Overlaps(Detection a, Detection b) =>
        a.X0 < b.X1 && a.X1 > b.X0 && a.Y0 < b.Y1 && a.Y1 > b.Y0;

    private static double Iou(Detection a, Detection b)
    {
        var x0 = Math.Max(a.X0, b.X0);
        var y0 = Math.Max(a.Y0, b.Y0);
        var x1 = Math.Min(a.X1, b.X1);
        var y1 = Math.Min(a.Y1, b.Y1);
        if (x1 <= x0 || y1 <= y0) return 0;
        var inter = (x1 - x0) * (y1 - y0);
        var areaA = Math.Max(0, a.X1 - a.X0) * Math.Max(0, a.Y1 - a.Y0);
        var areaB = Math.Max(0, b.X1 - b.X0) * Math.Max(0, b.Y1 - b.Y0);
        var union = areaA + areaB - inter;
        return union > 1e-6 ? inter / union : 0;
    }

    private static double Distance(double ax, double ay, double bx, double by) =>
        Math.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)));

    private sealed class TrackMotion
    {
        private readonly Queue<(DateTimeOffset At, double X)> _samples = new();
        public Posture? LastPosture { get; set; }
        public double RecentTravel { get; private set; }

        public bool ObservePosition(DateTimeOffset atUtc, double x)
        {
            _samples.Enqueue((atUtc, x));
            var cutoff = atUtc - TimeSpan.FromSeconds(12);
            while (_samples.Count > 0 && _samples.Peek().At < cutoff) _samples.Dequeue();

            var list = _samples.ToList();
            if (list.Count < 4)
            {
                RecentTravel = 0;
                return false;
            }

            var travel = 0.0;
            var dir = 0;
            var reversals = 0;
            for (var i = 1; i < list.Count; i++)
            {
                var dx = list[i].X - list[i - 1].X;
                travel += Math.Abs(dx);
                if (Math.Abs(dx) >= 0.025)
                {
                    var nextDir = dx > 0 ? 1 : -1;
                    if (dir != 0 && nextDir != dir) reversals++;
                    dir = nextDir;
                }
            }
            RecentTravel = travel;
            return reversals >= 3 && travel >= 0.12;
        }
    }
}
