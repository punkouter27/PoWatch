using System.Diagnostics;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>
/// The desk habits of the person in front of the camera (<see cref="DeskHabits"/>): focus, screen distance,
/// head down, tiredness and talking, fed from the face landmarks, the face blendshapes and the microphone.
/// Held for this session only; never batched, stored or sent.
/// </summary>
public sealed partial class SensingSession
{
    private long _deskStarted = Stopwatch.GetTimestamp();
    private int? _deskSlot;

    /// <summary>This session's desk habits; empty when no camera session runs.</summary>
    public DeskHabits Desk { get; private set; } = new();

    /// <summary>The clock <see cref="Desk"/> runs on: seconds since this session's camera started.</summary>
    public double DeskSeconds => Stopwatch.GetElapsedTime(_deskStarted).TotalSeconds;

    private void StartDesk()
    {
        Desk = new DeskHabits();
        _deskStarted = Stopwatch.GetTimestamp();
        _deskSlot = null;
    }

    private void StopDesk()
    {
        Desk = new DeskHabits();
        _deskSlot = null;
    }

    /// <summary>
    /// The person at the desk is the best-seen face of the frame (the most frontal and largest); with
    /// nobody's face analysable, nothing is counted and the habit runs pause.
    /// </summary>
    private void FeedDeskFaces(IReadOnlyList<(int Slot, FaceFrameMetrics Metrics)> frame)
    {
        if (frame.Count == 0)
        {
            _deskSlot = null;
            return;
        }
        var (slot, m) = frame.MaxBy(f => f.Metrics.Quality);
        _deskSlot = slot;
        Desk.OnFace(DeskSeconds, new DeskFrame(m.LookingAtScreen, m.DistanceBand == "Too close", m.PitchDeg, m.EyesClosed, m.MouthOpen));
        StepAutonomyOnDeskFace(m, Math.Clamp(m.MouthOpen * 4.0, 0.0, 1.0));
    }

    /// <summary>The desk face's jaw-open blendshape from one blendshape handover ([smile, brow, blink, jawOpen, …] per slot).</summary>
    private void FeedDeskJaw(IReadOnlyList<double> slots, IReadOnlyList<double> values)
    {
        if (_deskSlot is not { } desk || slots.Count == 0) return;
        var stride = values.Count / slots.Count;
        if (stride < 5) return;
        for (var i = 0; i < slots.Count; i++)
        {
            if ((int)slots[i] == desk) Desk.OnJaw(DeskSeconds, values[(i * stride) + 3]);
        }
    }
}
