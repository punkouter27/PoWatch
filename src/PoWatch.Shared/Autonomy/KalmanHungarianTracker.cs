using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Predicted 2D bounding-box kinematics maintained per active track (Item 10).</summary>
public readonly record struct TrackKinematics(double Cx, double Cy, double Vx, double Vy, double Width, double Height);

/// <summary>
/// Item 10: Constant-Velocity Kalman &amp; Hungarian Track Association Predictor (75 us cap).
/// Predicts normalized [0, 1] track motion using a 4-state constant-velocity Kalman filter with
/// scale smoothing and solves optimal bipartite assignment via the Hungarian algorithm (N &lt;= 16),
/// falling back to O(N^2) greedy IoU when N &gt; 16.
/// </summary>
public sealed class KalmanHungarianTracker(TimeSpan? gap = null, TimeSpan? confirmAfter = null)
{
    public const string ModuleId = "10.KalmanHungarianTracker";
    public const double BudgetCapUs = 75.0;
    public const int HungarianMaxDim = 16;
    public const double MaxAssociationCost = 0.82;

    private const int Columns = 16;
    private const int Rows = 9;
    private const double ProcessNoisePos = 0.004;
    private const double ProcessNoiseVel = 0.020;
    private const double MeasurementNoise = 0.012;

    private readonly TimeSpan _gap = gap ?? TimeSpan.FromSeconds(8);
    private readonly TimeSpan _confirmAfter = confirmAfter ?? TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, KalmanTrack> _tracks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private int _nextId = 1;

    public IReadOnlyCollection<TrackState> Tracks => _tracks.Values.Select(t => t.State).ToList();

    public TrackKinematics? KinematicsOf(string trackId) =>
        _tracks.TryGetValue(trackId, out var t) ? new TrackKinematics(t.Cx, t.Cy, t.Vx, t.Vy, t.W, t.H) : null;

    public TrackerFrame Update(DateTimeOffset atUtc, IReadOnlyList<Detection> detections)
    {
        ArgumentNullException.ThrowIfNull(detections);
        var confident = detections.Where(d => d.Score >= CentroidTracker.MinScore).ToList();
        var entered = new List<TrackEntered>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Predict every existing track forward to atUtc before matching.
        foreach (var track in _tracks.Values)
        {
            var dt = Math.Clamp((atUtc - track.LastPredictUtc).TotalSeconds, 0.0, 4.0);
            track.Predict(dt, atUtc);
        }

        foreach (var byLabel in confident.GroupBy(d => d.Label, StringComparer.OrdinalIgnoreCase))
        {
            var dets = byLabel.ToList();
            var candidates = _tracks.Values
                .Where(t => string.Equals(t.State.Label, byLabel.Key, StringComparison.OrdinalIgnoreCase) && !seen.Contains(t.State.TrackId))
                .ToList();

            var matchedDets = new HashSet<int>();
            if (dets.Count > 0 && candidates.Count > 0)
            {
                var pairs = dets.Count <= HungarianMaxDim && candidates.Count <= HungarianMaxDim
                    ? SolveHungarian(candidates, dets)
                    : SolveGreedyFallback(candidates, dets);

                foreach (var (trackIdx, detIdx) in pairs)
                {
                    var track = candidates[trackIdx];
                    var det = dets[detIdx];
                    matchedDets.Add(detIdx);
                    seen.Add(track.State.TrackId);
                    track.Correct(det, atUtc);
                }
            }

            for (var i = 0; i < dets.Count; i++)
            {
                if (matchedDets.Contains(i)) continue;
                var det = dets[i];
                var id = $"T{_nextId++}";
                var created = new KalmanTrack(id, det, atUtc);
                _tracks[id] = created;
                seen.Add(id);
                if (_confirmAfter > TimeSpan.Zero) _pending[id] = CentroidTracker.EdgeOf(det);
                else entered.Add(new TrackEntered(id, det.Label, CentroidTracker.EdgeOf(det), atUtc));
            }
        }

        foreach (var (id, edge) in _pending.ToList())
        {
            if (!seen.Contains(id) || _tracks[id].State.Age < _confirmAfter) continue;
            _pending.Remove(id);
            entered.Add(new TrackEntered(id, _tracks[id].State.Label, edge, atUtc));
        }

        foreach (var id in _pending.Keys.Where(id => !seen.Contains(id) && atUtc - _tracks[id].State.LastSeenUtc > _gap).ToList())
        {
            _pending.Remove(id);
            _tracks.Remove(id);
        }

        var exited = _tracks.Values
            .Where(t => !seen.Contains(t.State.TrackId) && atUtc - t.State.LastSeenUtc > _gap)
            .Select(t => new TrackExited(t.State.TrackId, t.State.Label, CentroidTracker.EdgeOf(t.State.Box), atUtc, (t.State.LastSeenUtc - t.State.FirstSeenUtc).TotalSeconds))
            .ToList();
        foreach (var exit in exited) _tracks.Remove(exit.TrackId);

        var active = _tracks.Values
            .Where(t => seen.Contains(t.State.TrackId) && !_pending.ContainsKey(t.State.TrackId))
            .Select(t => t.State)
            .OrderBy(t => t.TrackId, StringComparer.Ordinal)
            .ToList();

        return new TrackerFrame(
            active,
            entered,
            exited,
            active.Where(t => CentroidTracker.IsPresence(t.Label)).Select(t => Cell(t.Box)).ToList(),
            active.GroupBy(t => t.Label, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase));
    }

    private static List<(int TrackIdx, int DetIdx)> SolveHungarian(List<KalmanTrack> tracks, List<Detection> dets)
    {
        var n = Math.Max(tracks.Count, dets.Count);
        var cost = new double[n, n];
        for (var r = 0; r < n; r++)
        {
            for (var c = 0; c < n; c++)
            {
                cost[r, c] = (r < tracks.Count && c < dets.Count)
                    ? AssociationCost(tracks[r], dets[c])
                    : MaxAssociationCost + 0.5;
            }
        }

        // Classic Jonker/Kuhn-Munkres O(N^3) potential algorithm for square matrix n <= 16.
        var u = new double[n + 1];
        var v = new double[n + 1];
        var p = new int[n + 1];
        var way = new int[n + 1];

        for (var i = 1; i <= n; i++)
        {
            p[0] = i;
            var j0 = 0;
            var minv = new double[n + 1];
            var used = new bool[n + 1];
            Array.Fill(minv, double.PositiveInfinity);

            do
            {
                used[j0] = true;
                var i0 = p[j0];
                var delta = double.PositiveInfinity;
                var j1 = 0;

                for (var j = 1; j <= n; j++)
                {
                    if (used[j]) continue;
                    var cur = cost[i0 - 1, j - 1] - u[i0] - v[j];
                    if (cur < minv[j])
                    {
                        minv[j] = cur;
                        way[j] = j0;
                    }

                    if (minv[j] < delta)
                    {
                        delta = minv[j];
                        j1 = j;
                    }
                }

                for (var j = 0; j <= n; j++)
                {
                    if (used[j])
                    {
                        u[p[j]] += delta;
                        v[j] -= delta;
                    }
                    else
                    {
                        minv[j] -= delta;
                    }
                }

                j0 = j1;
            } while (p[j0] != 0);

            do
            {
                var j1 = way[j0];
                p[j0] = p[j1];
                j0 = j1;
            } while (j0 != 0);
        }

        var result = new List<(int, int)>();
        for (var j = 1; j <= n; j++)
        {
            var r = p[j] - 1;
            var c = j - 1;
            if (r >= 0 && r < tracks.Count && c < dets.Count && cost[r, c] <= MaxAssociationCost)
            {
                result.Add((r, c));
            }
        }

        return result;
    }

    private static List<(int TrackIdx, int DetIdx)> SolveGreedyFallback(List<KalmanTrack> tracks, List<Detection> dets)
    {
        var pairs = new List<(int T, int D, double Cost)>();
        for (var t = 0; t < tracks.Count; t++)
        {
            for (var d = 0; d < dets.Count; d++)
            {
                var c = AssociationCost(tracks[t], dets[d]);
                if (c <= MaxAssociationCost) pairs.Add((t, d, c));
            }
        }

        pairs.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));
        var usedT = new HashSet<int>();
        var usedD = new HashSet<int>();
        var result = new List<(int, int)>();
        foreach (var (t, d, _) in pairs)
        {
            if (usedT.Add(t) && usedD.Add(d)) result.Add((t, d));
        }

        return result;
    }

    private static double AssociationCost(KalmanTrack track, Detection det)
    {
        var predBox = track.PredictedBox();
        var iou = Iou(predBox, det);
        var dx = det.CentreX - track.Cx;
        var dy = det.CentreY - track.Cy;
        var dist = Math.Sqrt((dx * dx) + (dy * dy));
        var mahal = dist / Math.Max(0.05, Math.Sqrt(track.PosVar + MeasurementNoise));
        var distTerm = Math.Clamp(mahal / 4.0, 0.0, 1.5);
        var iouTerm = 1.0 - iou;

        var sigTerm = 0.0;
        var hasSig = track.State.Signature.Count > 0 && det.Signature is { Count: > 0 } && track.State.Signature.Count == det.Signature.Count;
        if (hasSig)
        {
            sigTerm = 1.0 - Cosine(track.State.Signature, det.Signature!);
        }

        // Reject physically impossible teleports unless colour + IoU strongly confirm.
        if (dist > 0.35 && iou < 0.05) return 2.0;

        return hasSig
            ? (0.45 * distTerm) + (0.30 * iouTerm) + (0.25 * sigTerm)
            : (0.55 * distTerm) + (0.45 * iouTerm);
    }

    private static double Iou(Detection a, Detection b)
    {
        var ix = Math.Max(0, Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0));
        var iy = Math.Max(0, Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0));
        var inter = ix * iy;
        var union = ((a.X1 - a.X0) * (a.Y1 - a.Y0)) + ((b.X1 - b.X0) * (b.Y1 - b.Y0)) - inter;
        return union <= 0 ? 0 : inter / union;
    }

    private static double Cosine(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na <= 1e-9 || nb <= 1e-9 ? 0 : dot / Math.Sqrt(na * nb);
    }

    private static int Cell(Detection box)
    {
        var column = Math.Clamp((int)(box.CentreX * Columns), 0, Columns - 1);
        var row = Math.Clamp((int)(box.CentreY * Rows), 0, Rows - 1);
        return (row * Columns) + column;
    }

    private sealed class KalmanTrack
    {
        public double Cx { get; private set; }
        public double Cy { get; private set; }
        public double Vx { get; private set; }
        public double Vy { get; private set; }
        public double W { get; private set; }
        public double H { get; private set; }
        public double PosVar { get; private set; } = 0.02;
        public double VelVar { get; private set; } = 0.05;
        public DateTimeOffset LastPredictUtc { get; private set; }
        public TrackState State { get; private set; }

        public KalmanTrack(string id, Detection first, DateTimeOffset atUtc)
        {
            Cx = first.CentreX;
            Cy = first.CentreY;
            W = Math.Max(0.01, first.X1 - first.X0);
            H = Math.Max(0.01, first.Y1 - first.Y0);
            LastPredictUtc = atUtc;
            State = new TrackState(id, first.Label, first, atUtc, atUtc)
            {
                Signature = first.Signature ?? [],
                Posture = first.Posture ?? Posture.Unknown,
            };
        }

        public void Predict(double dt, DateTimeOffset atUtc)
        {
            if (dt > 0)
            {
                Cx = Math.Clamp(Cx + (Vx * dt), 0.0, 1.0);
                Cy = Math.Clamp(Cy + (Vy * dt), 0.0, 1.0);
                // Mild velocity damping prevents runaway extrapolation across long occlusions.
                var damp = Math.Exp(-0.4 * dt);
                Vx *= damp;
                Vy *= damp;
                PosVar += (VelVar * dt * dt) + (ProcessNoisePos * dt);
                VelVar += ProcessNoiseVel * dt;
            }

            LastPredictUtc = atUtc;
        }

        public void Correct(Detection det, DateTimeOffset atUtc)
        {
            var dt = Math.Max(0.1, (atUtc - State.LastSeenUtc).TotalSeconds);
            var kPos = PosVar / (PosVar + MeasurementNoise);
            var innovX = det.CentreX - Cx;
            var innovY = det.CentreY - Cy;

            Cx = Math.Clamp(Cx + (kPos * innovX), 0.0, 1.0);
            Cy = Math.Clamp(Cy + (kPos * innovY), 0.0, 1.0);

            var measVx = Math.Clamp((det.CentreX - State.Box.CentreX) / dt, -0.8, 0.8);
            var measVy = Math.Clamp((det.CentreY - State.Box.CentreY) / dt, -0.8, 0.8);
            var kVel = VelVar / (VelVar + (MeasurementNoise * 2.0));
            Vx += kVel * (measVx - Vx);
            Vy += kVel * (measVy - Vy);

            PosVar = (1.0 - kPos) * PosVar;
            VelVar = (1.0 - kVel) * VelVar;

            W = (0.7 * W) + (0.3 * Math.Max(0.01, det.X1 - det.X0));
            H = (0.7 * H) + (0.3 * Math.Max(0.01, det.Y1 - det.Y0));

            State = State with
            {
                Box = det,
                LastSeenUtc = atUtc,
                Signature = Average(State.Signature, det.Signature),
                Posture = det.Posture ?? State.Posture,
            };
            LastPredictUtc = atUtc;
        }

        public Detection PredictedBox()
        {
            var x0 = Math.Clamp(Cx - (W * 0.5), 0.0, 1.0);
            var y0 = Math.Clamp(Cy - (H * 0.5), 0.0, 1.0);
            var x1 = Math.Clamp(Cx + (W * 0.5), x0, 1.0);
            var y1 = Math.Clamp(Cy + (H * 0.5), y0, 1.0);
            return new Detection(State.Label, State.Box.Score, x0, y0, x1, y1, State.Signature, State.Posture);
        }

        private static IReadOnlyList<float> Average(IReadOnlyList<float> current, IReadOnlyList<float>? incoming)
        {
            if (incoming is null || incoming.Count == 0) return current;
            if (current.Count != incoming.Count) return incoming;
            var merged = new float[current.Count];
            for (var i = 0; i < merged.Length; i++) merged[i] = (0.7f * current[i]) + (0.3f * incoming[i]);
            return merged;
        }
    }
}
