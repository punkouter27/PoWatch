using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Shared.Autonomy;

/// <summary>Optional visual embedding attached to a time-lapse frame for deduplication.</summary>
public readonly record struct FrameFeature(long FrameAtMs, float[]? VisualEmbedding, double ChapterBonus = 0.0);

/// <summary>
/// Item 8: Budget-Constrained Narrative Reel &amp; Chapter Planner (40 us main-thread commit cap).
/// Uses 0/1 knapsack dynamic programming plus temporal/visual-diversity penalties under the
/// ReelPlanner budget (300 frames / 25 s at 12 fps, MaxStars = 8) to build balanced narrative reels.
/// </summary>
public static class DynamicReelPlanner
{
    public const string ModuleId = "08.DynamicReelPlanner";
    public const double BudgetCapUs = 40.0;
    public const double RedundantCosineThreshold = 0.88;

    public static ReelPlan Plan(
        IReadOnlyList<FrameFeature> features,
        ReplayDayDto replay,
        string title,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(replay);
        ArgumentNullException.ThrowIfNull(timeZone);

        if (features.Count == 0)
        {
            return ReelPlanner.Plan([], replay, title, timeZone);
        }

        var ordered = features
            .GroupBy(f => f.FrameAtMs)
            .Select(g => g.First())
            .OrderBy(f => f.FrameAtMs)
            .ToList();

        // Start from baseline ReelPlanner metadata and facts, then solve constrained knapsack selection.
        var basePlan = ReelPlanner.Plan(ordered.Select(f => f.FrameAtMs), replay, title, timeZone);
        if (ordered.Count <= 2) return basePlan;

        var minutes = replay.Minutes.ToDictionary(m => m.AtUtc.ToUnixTimeMilliseconds() / 60_000, m => m);
        var maxMotion = Math.Max(1e-6, replay.Minutes.Select(m => m.Motion).DefaultIfEmpty(0).Max());
        var moments = replay.Events.Where(e => e.Kind == "moment").OrderBy(e => e.AtUtc).ToList();
        var captions = replay.Events.Where(e => e.Kind == "caption" && !string.IsNullOrWhiteSpace(e.Text)).OrderBy(e => e.AtUtc).ToList();

        var starred = new Dictionary<long, string?>();
        var starBudget = Math.Min(ReelPlanner.MaxStars, moments.Count);
        for (var i = 0; i < starBudget; i++)
        {
            var moment = moments[i * moments.Count / Math.Max(1, starBudget)];
            var at = moment.AtUtc.ToUnixTimeMilliseconds();
            var nearest = ordered.MinBy(f => Math.Abs(f.FrameAtMs - at));
            if (Math.Abs(nearest.FrameAtMs - at) <= 90_000)
            {
                starred.TryAdd(nearest.FrameAtMs, moment.Text);
            }
        }

        // Partition frames into 4 narrative acts (opening, build, peak, closing) to enforce chapter diversity.
        var totalSpan = Math.Max(1L, ordered[^1].FrameAtMs - ordered[0].FrameAtMs);
        var actCounts = new int[4];
        var candidates = new List<(FrameFeature Feature, bool IsStar, int CostFrames, double Value, double Level)>(ordered.Count);

        for (var i = 0; i < ordered.Count; i++)
        {
            var f = ordered[i];
            var isStar = starred.ContainsKey(f.FrameAtMs);
            var level = minutes.TryGetValue(f.FrameAtMs / 60_000, out var m) ? Math.Clamp(m.Motion / maxMotion, 0, 1) : 0;
            var occupancy = minutes.TryGetValue(f.FrameAtMs / 60_000, out var m2) ? Math.Min(1.0, m2.Occupancy) : 0;
            var act = Math.Clamp((int)(((f.FrameAtMs - ordered[0].FrameAtMs) * 4L) / (totalSpan + 1)), 0, 3);
            var actDiversityBonus = actCounts[act] == 0 ? 0.35 : 0.0;
            actCounts[act]++;

            // Penalize visually near-duplicate adjacent frames when embeddings are available.
            var redundancyPenalty = 0.0;
            if (i > 0 && f.VisualEmbedding is { } cur && ordered[i - 1].VisualEmbedding is { } prev)
            {
                var sim = Cosine(cur, prev);
                if (sim >= RedundantCosineThreshold) redundancyPenalty = 0.65 * (sim - RedundantCosineThreshold) / (1.0 - RedundantCosineThreshold);
            }

            var value = Math.Max(0.05, level + occupancy + f.ChapterBonus + actDiversityBonus - redundancyPenalty + (isStar ? 10.0 : 0.0));
            var cost = isStar ? ReelPlanner.StarHold : 2;
            candidates.Add((f, isStar, cost, value, level));
        }

        var capacity = ReelPlanner.Budget;
        var chosenIndices = SolveKnapsack(candidates, capacity);

        // Compute remaining frame budget and distribute hold frames cleanly without exceeding Budget.
        var usedStars = chosenIndices.Count(idx => candidates[idx].IsStar);
        var plainCount = Math.Max(1, chosenIndices.Count - usedStars);
        var remaining = Math.Max(plainCount, capacity - (usedStars * ReelPlanner.StarHold));
        var plainHold = Math.Clamp(remaining / plainCount, 1, ReelPlanner.MaxHold);

        var shots = new List<ReelShot>(chosenIndices.Count);
        foreach (var idx in chosenIndices)
        {
            var c = candidates[idx];
            var text = c.IsStar ? starred[c.Feature.FrameAtMs] : CaptionNear(captions, c.Feature.FrameAtMs);
            shots.Add(new ReelShot(c.Feature.FrameAtMs, c.IsStar ? ReelPlanner.StarHold : plainHold, text, c.IsStar, c.Level));
        }

        return new ReelPlan
        {
            Fps = ReelPlanner.Fps,
            Title = basePlan.Title,
            Facts = basePlan.Facts,
            Shots = shots,
        };
    }

    private static List<int> SolveKnapsack(
        List<(FrameFeature Feature, bool IsStar, int CostFrames, double Value, double Level)> items,
        int capacity)
    {
        var n = items.Count;
        // Bounded DP table: at most 300 capacity units; cap N at 240 via deterministic stride if huge day.
        var indices = Enumerable.Range(0, n).ToList();
        if (n > 240)
        {
            indices = indices
                .OrderByDescending(i => items[i].Value)
                .ThenBy(i => items[i].Feature.FrameAtMs)
                .Take(240)
                .Order()
                .ToList();
        }

        var m = indices.Count;
        var dp = new double[m + 1, capacity + 1];
        var take = new bool[m + 1, capacity + 1];

        for (var i = 1; i <= m; i++)
        {
            var item = items[indices[i - 1]];
            var cost = item.CostFrames;
            var val = item.Value;
            for (var w = 0; w <= capacity; w++)
            {
                var best = dp[i - 1, w];
                if (cost <= w)
                {
                    var withItem = dp[i - 1, w - cost] + val;
                    if (withItem > best + 1e-9)
                    {
                        best = withItem;
                        take[i, w] = true;
                    }
                }

                dp[i, w] = best;
            }
        }

        var selected = new List<int>();
        var rem = capacity;
        for (var i = m; i >= 1; i--)
        {
            if (take[i, rem])
            {
                selected.Add(indices[i - 1]);
                rem -= items[indices[i - 1]].CostFrames;
            }
        }

        selected.Reverse();
        return selected;
    }

    private static string? CaptionNear(List<ReplayEventDto> captions, long frameAtMs)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(frameAtMs) + TimeSpan.FromSeconds(90);
        var last = captions.LastOrDefault(c => c.AtUtc <= at);
        return last is not null && at - last.AtUtc <= TimeSpan.FromMinutes(16.5) ? last.Text : null;
    }

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na <= 1e-9 || nb <= 1e-9 ? 0 : dot / Math.Sqrt(na * nb);
    }
}
