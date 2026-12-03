using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Auto-discovered semantic zone on the 16x9 spatial grid (Item 13).</summary>
public enum SpatialZoneKind
{
    Open = 0,
    DeskZone = 1,
    DoorwayZone = 2,
    StaticMask = 3,
}

/// <summary>Summary snapshot of the 16x9 spatiotemporal potential and flow field.</summary>
public sealed record SpatialFieldSnapshot(
    float[] OccupancyDensity,
    float[] FlowX,
    float[] FlowY,
    SpatialZoneKind[] Zones,
    int DeskCells,
    int DoorwayCells,
    int StaticMaskedCells);

/// <summary>
/// Item 13: 16x9 Spatiotemporal Occupancy, Flow &amp; Dwell-Zone Field Evaluator (65 us cap).
/// Maintains a fixed 144-cell potential and velocity field that automatically discovers desk zones,
/// doorway corridors, and static false-positive masks, decaying masks over 10 minutes or resetting on camera bumps.
/// </summary>
public sealed class SpatialFlowField
{
    public const string ModuleId = "13.SpatialFlowField";
    public const double BudgetCapUs = 65.0;
    public const int Columns = 16;
    public const int Rows = 9;
    public const int Cells = Columns * Rows;
    public const double StaticMaskDecaySeconds = 600.0;

    private readonly float[] _occupancy = new float[Cells];
    private readonly float[] _diffused = new float[Cells];
    private readonly float[] _flowX = new float[Cells];
    private readonly float[] _flowY = new float[Cells];
    private readonly float[] _edgeTraffic = new float[Cells];
    private readonly float[] _staticAccum = new float[Cells];
    private readonly SpatialZoneKind[] _zones = new SpatialZoneKind[Cells];
    private readonly Dictionary<string, (double Cx, double Cy)> _prevTrackPos = new(StringComparer.Ordinal);
    private double _lastUpdateSec = double.NaN;

    public void ResetOnCameraBump()
    {
        Array.Clear(_staticAccum);
        Array.Clear(_flowX);
        Array.Clear(_flowY);
        _prevTrackPos.Clear();
    }

    public SpatialFieldSnapshot Update(
        double nowSeconds,
        IReadOnlyList<float>? motionGrid144,
        TrackerFrame? frame,
        bool cameraBumped = false)
    {
        if (cameraBumped) ResetOnCameraBump();

        var dt = double.IsNaN(_lastUpdateSec) ? 1.0 : Math.Clamp(nowSeconds - _lastUpdateSec, 0.05, 10.0);
        _lastUpdateSec = nowSeconds;

        // Exponential decay keeps field bounded and responsive to lighting/layout changes.
        var occDecay = (float)Math.Exp(-dt / 180.0);
        var staticDecay = (float)Math.Exp(-dt / StaticMaskDecaySeconds);
        var flowDecay = (float)Math.Exp(-dt / 30.0);

        for (var i = 0; i < Cells; i++)
        {
            _occupancy[i] *= occDecay;
            _edgeTraffic[i] *= occDecay;
            _staticAccum[i] *= staticDecay;
            _flowX[i] *= flowDecay;
            _flowY[i] *= flowDecay;
        }

        if (frame is not null)
        {
            var activeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in frame.Active)
            {
                activeIds.Add(track.TrackId);
                var cell = CellOf(track.Box.CentreX, track.Box.CentreY);
                if (CentroidTracker.IsPresence(track.Label))
                {
                    _occupancy[cell] = Math.Min(10.0f, _occupancy[cell] + (float)(0.25 * dt));
                    if (_prevTrackPos.TryGetValue(track.TrackId, out var prev))
                    {
                        var vx = (float)(track.Box.CentreX - prev.Cx);
                        var vy = (float)(track.Box.CentreY - prev.Cy);
                        _flowX[cell] = (0.7f * _flowX[cell]) + (0.3f * vx);
                        _flowY[cell] = (0.7f * _flowY[cell]) + (0.3f * vy);
                    }

                    _prevTrackPos[track.TrackId] = (track.Box.CentreX, track.Box.CentreY);
                }
                else
                {
                    // Non-living stationary box (chair, coat, plant): accumulate into static false-positive mask.
                    var cellMotion = motionGrid144 is { Count: Cells } ? motionGrid144[cell] : 0.0;
                    if (cellMotion < 0.03)
                    {
                        _staticAccum[cell] = Math.Min(5.0f, _staticAccum[cell] + (float)(0.2 * dt));
                    }
                }
            }

            foreach (var entered in frame.Entered)
            {
                var track = frame.Active.FirstOrDefault(t => t.TrackId == entered.TrackId);
                if (track is not null && IsBorderCell(CellOf(track.Box.CentreX, track.Box.CentreY)))
                {
                    _edgeTraffic[CellOf(track.Box.CentreX, track.Box.CentreY)] += 1.0f;
                }
            }

            foreach (var stale in _prevTrackPos.Keys.Where(id => !activeIds.Contains(id)).ToList())
            {
                _prevTrackPos.Remove(stale);
            }
        }

        // Single 4-neighbor diffusion pass (O(144) fixed cost).
        for (var r = 0; r < Rows; r++)
        {
            for (var c = 0; c < Columns; c++)
            {
                var idx = (r * Columns) + c;
                var sum = _occupancy[idx] * 0.6f;
                var count = 0.6f;
                if (r > 0) { sum += _occupancy[idx - Columns] * 0.1f; count += 0.1f; }
                if (r < Rows - 1) { sum += _occupancy[idx + Columns] * 0.1f; count += 0.1f; }
                if (c > 0) { sum += _occupancy[idx - 1] * 0.1f; count += 0.1f; }
                if (c < Columns - 1) { sum += _occupancy[idx + 1] * 0.1f; count += 0.1f; }
                _diffused[idx] = sum / count;
            }
        }

        int desk = 0, doorway = 0, masked = 0;
        for (var i = 0; i < Cells; i++)
        {
            var speed = MathF.Sqrt((_flowX[i] * _flowX[i]) + (_flowY[i] * _flowY[i]));
            if (_staticAccum[i] >= 1.5f && _diffused[i] < 0.25f)
            {
                _zones[i] = SpatialZoneKind.StaticMask;
                masked++;
            }
            else if (IsBorderCell(i) && (_edgeTraffic[i] >= 0.8f || (speed >= 0.02f && _diffused[i] >= 0.15f)))
            {
                _zones[i] = SpatialZoneKind.DoorwayZone;
                doorway++;
            }
            else if (_diffused[i] >= 0.6f && speed < 0.025f)
            {
                _zones[i] = SpatialZoneKind.DeskZone;
                desk++;
            }
            else
            {
                _zones[i] = SpatialZoneKind.Open;
            }
        }

        return new SpatialFieldSnapshot(
            (float[])_diffused.Clone(),
            (float[])_flowX.Clone(),
            (float[])_flowY.Clone(),
            (SpatialZoneKind[])_zones.Clone(),
            desk,
            doorway,
            masked);
    }

    public bool IsStaticFalsePositiveCell(double cx, double cy) => _zones[CellOf(cx, cy)] == SpatialZoneKind.StaticMask;

    private static int CellOf(double cx, double cy)
    {
        var col = Math.Clamp((int)(cx * Columns), 0, Columns - 1);
        var row = Math.Clamp((int)(cy * Rows), 0, Rows - 1);
        return (row * Columns) + col;
    }

    private static bool IsBorderCell(int index)
    {
        var row = index / Columns;
        var col = index % Columns;
        return row == 0 || row == Rows - 1 || col == 0 || col == Columns - 1;
    }
}
