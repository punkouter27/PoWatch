using System.Numerics.Tensors;

namespace PoWatch.Domain.Models;

/// <summary>Building a rollup from a tick or an event, and merging two.</summary>
public sealed partial record Rollup
{
    public static Rollup FromTick(Tick tick)
    {
        ArgumentNullException.ThrowIfNull(tick);

        var presenceCount = tick.Classes
            .Where(kv => EntityClasses.IsPresence(kv.Key))
            .Sum(kv => kv.Value.Max);

        return new Rollup
        {
            BucketStartUtc = tick.StartUtc,
            Ticks = 1,
            Seconds = tick.DurationSeconds,
            PixelSamples = tick.PixelSamples,
            DetectorSamples = tick.DetectorSamples,
            OccupiedTicks = presenceCount > 0 ? 1 : 0,
            PeakConcurrency = presenceCount,
            Motion = RunningStat.Of(tick.MotionMean),
            MotionPeak = RunningStat.Of(tick.MotionMax),
            Luminance = RunningStat.Of(tick.LuminanceMean),
            Grid = tick.MotionGrid.Count == SpatialGrid.Cells ? tick.MotionGrid.ToArray() : ReadOnlyMemory<float>.Empty,
            PresenceGrid = tick.PresenceGrid.Count == SpatialGrid.Cells ? tick.PresenceGrid.ToArray() : ReadOnlyMemory<float>.Empty,
            SittingSeconds = tick.SittingSeconds,
            StandingSeconds = tick.StandingSeconds,
            LyingSeconds = tick.LyingSeconds,
            Classes = tick.Classes
                .Where(kv => kv.Value.Max > 0)
                .ToDictionary(kv => kv.Key, kv => new ClassTotals(1, kv.Value.Max, kv.Value.Mean), StringComparer.Ordinal),
            Palette = tick.Palette
                .GroupBy(QuantizeColor)
                .ToDictionary(g => g.Key, g => (long)g.Count())
        };
    }

    /// <summary>
    /// Folds a scene event into a rollup: people and animals entering count as visits, exits carry
    /// their dwell time, and both record which edge of the frame they used. Other events carry no
    /// counters and fold in as <see cref="Empty"/> apart from their timestamp.
    /// </summary>
    public static Rollup FromEvent(SceneEvent sceneEvent)
    {
        ArgumentNullException.ThrowIfNull(sceneEvent);
        var rollup = new Rollup { BucketStartUtc = sceneEvent.AtUtc };

        if (sceneEvent.Kind == SceneEventKind.Caption)
            return rollup with { Captions = 1 };

        if (sceneEvent.Class is null || !EntityClasses.IsPresence(sceneEvent.Class))
            return rollup;

        return sceneEvent.Kind switch
        {
            SceneEventKind.TrackEnter => rollup with
            {
                Visits = 1,
                Entries = new Dictionary<FrameEdge, long> { [sceneEvent.Edge] = 1 }
            },
            SceneEventKind.TrackExit => rollup with
            {
                Exits = new Dictionary<FrameEdge, long> { [sceneEvent.Edge] = 1 },
                DwellHistogram = sceneEvent.DwellSeconds is { } dwell
                    ? new Dictionary<int, long> { [DwellBin(dwell)] = 1 }
                    : new Dictionary<int, long>(),
                DwellMaxSeconds = sceneEvent.DwellSeconds ?? 0,
                Regulars = sceneEvent.RegularId is { } regular
                    ? new Dictionary<string, RegularTotals> { [regular] = new(1, sceneEvent.DwellSeconds ?? 0) }
                    : new Dictionary<string, RegularTotals>()
            },
            _ => rollup
        };
    }

    /// <summary>Quarter-octave bin for a dwell time: four bins per doubling, about 19% wide.</summary>
    public static int DwellBin(double seconds) => (int)Math.Floor(4 * Math.Log2(Math.Max(1, seconds)));

    /// <summary>The geometric centre of a <see cref="DwellBin"/>, in seconds.</summary>
    public static double DwellBinCentre(int bin) => Math.Pow(2, (bin + 0.5) / 4);

    /// <summary>Folds a sequence of rollups in a single pass, allocating grids and dictionaries once.</summary>
    public static Rollup MergeAll(IEnumerable<Rollup> rollups)
    {
        ArgumentNullException.ThrowIfNull(rollups);
        using var enumerator = rollups.GetEnumerator();
        if (!enumerator.MoveNext()) return Empty;
        var first = enumerator.Current;
        if (!enumerator.MoveNext()) return first;

        var start = first.BucketStartUtc;
        var ticks = first.Ticks;
        var seconds = first.Seconds;
        var pixelSamples = first.PixelSamples;
        var detectorSamples = first.DetectorSamples;
        var occupiedTicks = first.OccupiedTicks;
        var peakConcurrency = first.PeakConcurrency;
        var motion = first.Motion;
        var motionPeak = first.MotionPeak;
        var luminance = first.Luminance;
        float[]? grid = first.Grid.IsEmpty ? null : first.Grid.ToArray();
        float[]? presenceGrid = first.PresenceGrid.IsEmpty ? null : first.PresenceGrid.ToArray();
        var sitting = first.SittingSeconds;
        var standing = first.StandingSeconds;
        var lying = first.LyingSeconds;
        var classes = new Dictionary<string, ClassTotals>(first.Classes, StringComparer.Ordinal);
        var palette = new Dictionary<int, long>(first.Palette);
        var visits = first.Visits;
        var captions = first.Captions;
        var dwellHistogram = new Dictionary<int, long>(first.DwellHistogram);
        var dwellMax = first.DwellMaxSeconds;
        var entries = new Dictionary<FrameEdge, long>(first.Entries);
        var exits = new Dictionary<FrameEdge, long>(first.Exits);
        var regulars = new Dictionary<string, RegularTotals>(first.Regulars, StringComparer.Ordinal);

        do
        {
            var r = enumerator.Current;
            if (r.BucketStartUtc < start) start = r.BucketStartUtc;
            ticks += r.Ticks;
            seconds += r.Seconds;
            pixelSamples += r.PixelSamples;
            detectorSamples += r.DetectorSamples;
            occupiedTicks += r.OccupiedTicks;
            if (r.PeakConcurrency > peakConcurrency) peakConcurrency = r.PeakConcurrency;
            motion = motion.Merge(r.Motion);
            motionPeak = motionPeak.Merge(r.MotionPeak);
            luminance = luminance.Merge(r.Luminance);
            AccumulateGrid(ref grid, r.Grid);
            AccumulateGrid(ref presenceGrid, r.PresenceGrid);
            sitting += r.SittingSeconds;
            standing += r.StandingSeconds;
            lying += r.LyingSeconds;
            foreach (var (k, v) in r.Classes) classes[k] = classes.TryGetValue(k, out var e) ? e.Merge(v) : v;
            foreach (var (k, v) in r.Palette) palette[k] = palette.TryGetValue(k, out var e) ? e + v : v;
            visits += r.Visits;
            captions += r.Captions;
            foreach (var (k, v) in r.DwellHistogram) dwellHistogram[k] = dwellHistogram.TryGetValue(k, out var e) ? e + v : v;
            if (r.DwellMaxSeconds > dwellMax) dwellMax = r.DwellMaxSeconds;
            foreach (var (k, v) in r.Entries) entries[k] = entries.TryGetValue(k, out var e) ? e + v : v;
            foreach (var (k, v) in r.Exits) exits[k] = exits.TryGetValue(k, out var e) ? e + v : v;
            foreach (var (k, v) in r.Regulars) regulars[k] = regulars.TryGetValue(k, out var e) ? e.Merge(v) : v;
        }
        while (enumerator.MoveNext());

        return new Rollup
        {
            BucketStartUtc = start,
            Ticks = ticks,
            Seconds = seconds,
            PixelSamples = pixelSamples,
            DetectorSamples = detectorSamples,
            OccupiedTicks = occupiedTicks,
            PeakConcurrency = peakConcurrency,
            Motion = motion,
            MotionPeak = motionPeak,
            Luminance = luminance,
            Grid = grid is null ? ReadOnlyMemory<float>.Empty : grid,
            PresenceGrid = presenceGrid is null ? ReadOnlyMemory<float>.Empty : presenceGrid,
            SittingSeconds = sitting,
            StandingSeconds = standing,
            LyingSeconds = lying,
            Classes = classes,
            Palette = palette,
            Visits = visits,
            Captions = captions,
            DwellHistogram = dwellHistogram,
            DwellMaxSeconds = dwellMax,
            Entries = entries,
            Exits = exits,
            Regulars = regulars
        };
    }

    private static void AccumulateGrid(ref float[]? target, ReadOnlyMemory<float> incoming)
    {
        if (incoming.IsEmpty) return;
        if (target is null)
        {
            target = incoming.ToArray();
            return;
        }
        TensorPrimitives.Add(target, incoming.Span, target);
    }

    public static Rollup Merge(Rollup a, Rollup b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        return new Rollup
        {
            BucketStartUtc = a.BucketStartUtc < b.BucketStartUtc ? a.BucketStartUtc : b.BucketStartUtc,
            Ticks = a.Ticks + b.Ticks,
            Seconds = a.Seconds + b.Seconds,
            PixelSamples = a.PixelSamples + b.PixelSamples,
            DetectorSamples = a.DetectorSamples + b.DetectorSamples,
            OccupiedTicks = a.OccupiedTicks + b.OccupiedTicks,
            PeakConcurrency = Math.Max(a.PeakConcurrency, b.PeakConcurrency),
            Motion = a.Motion.Merge(b.Motion),
            MotionPeak = a.MotionPeak.Merge(b.MotionPeak),
            Luminance = a.Luminance.Merge(b.Luminance),
            Grid = MergeGrids(a.Grid, b.Grid),
            PresenceGrid = MergeGrids(a.PresenceGrid, b.PresenceGrid),
            SittingSeconds = a.SittingSeconds + b.SittingSeconds,
            StandingSeconds = a.StandingSeconds + b.StandingSeconds,
            LyingSeconds = a.LyingSeconds + b.LyingSeconds,
            Classes = MergeMaps(a.Classes, b.Classes, (x, y) => x.Merge(y)),
            Palette = MergeMaps(a.Palette, b.Palette, (x, y) => x + y),
            Visits = a.Visits + b.Visits,
            Captions = a.Captions + b.Captions,
            DwellHistogram = MergeMaps(a.DwellHistogram, b.DwellHistogram, (x, y) => x + y),
            DwellMaxSeconds = Math.Max(a.DwellMaxSeconds, b.DwellMaxSeconds),
            Entries = MergeMaps(a.Entries, b.Entries, (x, y) => x + y),
            Exits = MergeMaps(a.Exits, b.Exits, (x, y) => x + y),
            Regulars = MergeMaps(a.Regulars, b.Regulars, (x, y) => x.Merge(y))
        };
    }

    /// <summary>Folds an 0xRRGGBB colour into a 12-bit 0xRGB bin (top four bits per channel).</summary>
    public static int QuantizeColor(int rgb) =>
        (((rgb >> 20) & 0xF) << 8) | (((rgb >> 12) & 0xF) << 4) | ((rgb >> 4) & 0xF);

    private static ReadOnlyMemory<float> MergeGrids(ReadOnlyMemory<float> a, ReadOnlyMemory<float> b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;

        var sum = new float[SpatialGrid.Cells];
        TensorPrimitives.Add(a.Span, b.Span, sum);
        return sum;
    }

    private static IReadOnlyDictionary<TKey, TValue> MergeMaps<TKey, TValue>(
        IReadOnlyDictionary<TKey, TValue> a,
        IReadOnlyDictionary<TKey, TValue> b,
        Func<TValue, TValue, TValue> merge)
        where TKey : notnull
    {
        if (a.Count == 0) return b;
        if (b.Count == 0) return a;
        var result = new Dictionary<TKey, TValue>(a);
        foreach (var (key, value) in b)
            result[key] = result.TryGetValue(key, out var existing) ? merge(existing, value) : value;
        return result;
    }
}
