using System.Globalization;
using System.Text.RegularExpressions;
using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Application.Features.Recaps;

/// <summary>Everything a recap is written from, gathered once.</summary>
public sealed record RecapFacts(
    string Title,
    string Subtitle,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    TimeZoneInfo Zone,
    PresenceStatsDto Presence,
    ObjectStatsDto Objects,
    EnvironmentStatsDto Environment,
    PatternStatsDto? Patterns,
    IReadOnlyList<MomentDto> Moments,
    IReadOnlyList<SceneEvent>? Events = null,
    IReadOnlyList<Tick>? Ticks = null,
    SpaceStatsDto? Space = null,
    SessionSummaryDto? DaySummary = null,
    IReadOnlyList<string>? NamedPeople = null,
    IReadOnlyList<string>? ContinuityNotes = null);

/// <summary>
/// The deterministic recap: always available, needs no AI, and is what an AI rewrite falls back to.
/// Builds a headline, vs-usual comparison, vibe pills, 24-hour occupancy rhythm, filtered highlights,
/// and a crisp spoken briefing script.
/// </summary>
public static partial class TemplateRecap
{
    /// <summary>The whole summary of a window in which nothing was observed.</summary>
    public const string NothingObserved = "Nothing was observed in this window.";

    // Low-signal clothing/camera tokens excluded from "The model kept mentioning" highlights.
    private static readonly HashSet<string> NoisyKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "man", "woman", "person", "people", "front", "back", "side", "black", "white", "grey", "gray",
        "shirt", "tshirt", "mirror", "reflection", "camera", "image", "photo", "background", "looking",
        "wearing", "sitting", "standing", "room", "chair", "table", "wall", "video", "screen", "view"
    };

    public static RecapDto Build(RecapFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var p = facts.Presence;
        var observed = TimeSpan.FromSeconds(p.SecondsObserved);
        var names = ResolveNames(facts);
        var vsUsual = BuildVsUsual(facts);
        var vibes = BuildVibes(facts, vsUsual);
        var hourly = BuildHourlyOccupancy(facts);
        var hourlyStates = BuildHourlyStates(facts, hourly);
        var headline = BuildHeadline(facts, names, vsUsual);

        return new RecapDto
        {
            Title = facts.Title,
            Subtitle = facts.Subtitle,
            Headline = headline,
            VsUsual = vsUsual,
            Vibes = vibes,
            PullQuotes = BuildPullQuotes(facts.Events),
            HourlyOccupancy = hourly,
            HourlyStates = hourlyStates,
            FromUtc = facts.FromUtc,
            ToUtc = facts.ToUtc,
            Summary = Summary(facts, names),
            Highlights = Highlights(facts, vsUsual),
            Numbers =
            [
                new() { Label = "Observed", Value = Duration(observed) },
                new() { Label = "Occupancy", Value = p.Occupancy.ToString("0%", CultureInfo.InvariantCulture) },
                new() { Label = "Visits", Value = p.Visits.ToString(CultureInfo.InvariantCulture) },
                new() { Label = "Peak at once", Value = p.PeakConcurrency.ToString(CultureInfo.InvariantCulture) },
                new() { Label = "Busiest", Value = Local(p.BusiestStartUtc, facts.Zone) },
                new() { Label = "Longest empty", Value = Duration(TimeSpan.FromSeconds(p.LongestEmptySeconds)) },
                new() { Label = "Things seen", Value = facts.Objects.Classes.Count.ToString(CultureInfo.InvariantCulture) },
                new() { Label = "Captions", Value = facts.Environment.CaptionCount.ToString(CultureInfo.InvariantCulture) },
                .. PostureNumbers(p),
            ],
            Moments = DeskWellness.DeduplicateMoments(facts.Moments, maxCount: 6, minGapMinutes: 3),
            Source = "template"
        };
    }

    /// <summary>An ear-first spoken script for "Listen".</summary>
    public static string SpokenBriefing(RecapDto recap, string? storyText = null)
    {
        ArgumentNullException.ThrowIfNull(recap);
        const int budget = 1400;
        const int sentenceCap = 4;

        var parts = new List<string> { $"Here is {recap.Title}." };
        if (!string.IsNullOrWhiteSpace(recap.Headline))
            parts.Add(EnsurePeriod(ForSpeech(recap.Headline)));

        var sourceBody = !string.IsNullOrWhiteSpace(storyText) ? storyText.Trim() : (recap.Summary?.Trim() ?? string.Empty);
        if (sourceBody.Length > 0)
        {
            var paragraphs = sourceBody.Replace("\n\n", " ", StringComparison.Ordinal);
            var sentences = SentenceSplit().Split(paragraphs).Where(s => !string.IsNullOrWhiteSpace(s)).Take(sentenceCap);
            parts.Add(EnsurePeriod(ForSpeech(string.Join(' ', sentences))));
        }

        if (recap.PullQuotes.Count > 0)
            parts.Add($"One line overheard: \"{ForSpeech(recap.PullQuotes[0])}\".");

        if (!string.IsNullOrWhiteSpace(recap.VsUsual))
            parts.Add(EnsurePeriod(ForSpeech(recap.VsUsual)));

        var text = string.Join(' ', parts);
        if (text.Length <= budget) return text;
        var cut = text[..budget];
        var lastSpace = cut.LastIndexOf(' ');
        return (lastSpace > 40 ? cut[..lastSpace] : cut).TrimEnd(' ', ',', ';') + "…";
    }

    private static List<string> BuildPullQuotes(IReadOnlyList<SceneEvent>? events)
    {
        if (events is null || events.Count == 0) return [];
        return [.. events
            .Where(e => e.Kind == SceneEventKind.Speech && !NarrationWords.IsFillerSpeech(e.Text))
            .Select(e => string.Join(' ', e.Text!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim())
            .Where(q => q.Length >= 8 && q.Length <= 180)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)];
    }

    private static string ForSpeech(string text)
    {
        var cleaned = text.Replace(" · ", ", ", StringComparison.Ordinal).Replace("·", ",", StringComparison.Ordinal);
        cleaned = KelvinToken().Replace(cleaned, string.Empty);
        cleaned = ClockToken().Replace(cleaned, m =>
        {
            var h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var period = h >= 12 ? "PM" : "AM";
            var h12 = h % 12;
            if (h12 == 0) h12 = 12;
            return min == 0 ? $"{h12} {period}" : $"{h12}:{min:00} {period}";
        });
        return string.Join(' ', cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    /// <summary>Maps face profile names when unambiguous.</summary>
    private static Dictionary<string, string> ResolveNames(RecapFacts facts)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        return names;
    }

    private static string BuildHeadline(RecapFacts facts, IReadOnlyDictionary<string, string> names, string? vsUsual)
    {
        var p = facts.Presence;
        if (p.SecondsObserved <= 0) return NothingObserved;

        var pace = p.Occupancy switch
        {
            >= 0.7 => "Busy",
            >= 0.35 => "Steady",
            > 0 => "Quiet",
            _ => "Empty",
        };
        var partOfDay = p.BusiestStartUtc is { } peak
            ? TimeZoneInfo.ConvertTime(peak, facts.Zone).Hour switch
            {
                < 12 => "morning",
                < 17 => "afternoon",
                < 21 => "evening",
                _ => "late night",
            }
            : null;
        var subject = facts.NamedPeople is { Count: > 0 } np
            ? $"with {np[0]}"
            : names.Values.FirstOrDefault(n => !AnonymousPerson().IsMatch(n)) is { } real
                ? $"with {real}"
                : null;
        var lead = string.Join(' ', new[] { pace, partOfDay, subject }.Where(s => s is not null));
        var tail = p.BusiestStartUtc is not null
            ? $"peaked at {Local(p.BusiestStartUtc, facts.Zone)}"
            : $"{Duration(TimeSpan.FromSeconds(p.SecondsObserved))} observed";
        return !string.IsNullOrWhiteSpace(vsUsual)
            ? $"{lead} — {tail}"
            : $"{lead} · {tail}";
    }

    private static string? BuildVsUsual(RecapFacts facts)
    {
        if (facts.Patterns is not { } patterns) return null;
        var occ = patterns.Anomalies.FirstOrDefault(a => a.Metric.Equals("occupancy", StringComparison.OrdinalIgnoreCase));
        double? usualMean = occ?.Mean > 0 ? occ.Mean
            : patterns.UsualProfile.Count > 0 && patterns.UsualProfile.Any(v => v > 0) ? patterns.UsualProfile.Average()
            : null;
        if (usualMean is not { } mean || mean < 0.01) return null;

        var deltaPct = (int)Math.Round(100 * (facts.Presence.Occupancy - mean) / mean);
        var paceText = Math.Abs(deltaPct) < 5
            ? "Right in line with your usual day"
            : deltaPct > 0
                ? $"{deltaPct}% busier than usual"
                : $"{Math.Abs(deltaPct)}% quieter than usual";

        if (facts.Presence.BusiestStartUtc is { } peak && patterns.UsualProfile.Count == 24 && patterns.UsualProfile.Any(v => v > 0))
        {
            var actualHour = TimeZoneInfo.ConvertTime(peak, facts.Zone).Hour;
            var usualHour = patterns.UsualProfile.Select((v, i) => (v, i)).MaxBy(x => x.v).i;
            if (Math.Abs(actualHour - usualHour) >= 2)
                return $"{paceText} · peaked at {actualHour:00}:00 vs {usualHour:00}:00 usual";
        }
        return paceText;
    }

    private static List<string> BuildVibes(RecapFacts facts, string? vsUsual)
    {
        var vibes = new List<string>(4);
        if (facts.Presence.BusiestStartUtc is not null)
            vibes.Add($"Peak {Local(facts.Presence.BusiestStartUtc, facts.Zone)}");
        if (facts.DaySummary?.Desk is { FocusSeconds: >= 60 } desk)
            vibes.Add($"Focus {ShortDuration(desk.FocusSeconds)}");
        if (facts.DaySummary?.Bodies is { PostureScore: { } score })
            vibes.Add($"{score:0}% upright");
        if (facts.DaySummary?.Faces?.EmotionShares is { Count: > 0 } emo)
            vibes.Add($"Mood {emo.MaxBy(e => e.Value).Key}");
        if (vibes.Count < 4 && !string.IsNullOrWhiteSpace(vsUsual) && vsUsual.Contains('%'))
            vibes.Add(vsUsual.Split(" · ")[0]);
        return [.. vibes.Take(4)];
    }

    private static List<double> BuildHourlyOccupancy(RecapFacts facts)
    {
        var buckets = new double[24];
        var counts = new int[24];
        if (facts.Ticks is { Count: > 0 } ticks)
        {
            foreach (var t in ticks)
            {
                var h = TimeZoneInfo.ConvertTime(t.StartUtc, facts.Zone).Hour;
                buckets[h] += t.Classes.Keys.Any(EntityClasses.IsPresence) ? 1.0 : 0.0;
                counts[h]++;
            }
        }
        else if (facts.Presence.Series.Count > 0)
        {
            foreach (var pt in facts.Presence.Series)
            {
                var h = TimeZoneInfo.ConvertTime(pt.AtUtc, facts.Zone).Hour;
                buckets[h] += pt.Occupancy;
                counts[h]++;
            }
        }
        else
        {
            return [];
        }

        return [.. Enumerable.Range(0, 24).Select(h => counts[h] > 0 ? Math.Round(buckets[h] / counts[h], 3) : 0.0)];
    }

    /// <summary>Classifies each of the 24 local hours into "focus", "talk", "slouch", or "away" for the colour-coded Journal strip.</summary>
    private static List<string> BuildHourlyStates(RecapFacts facts, List<double> hourlyOccupancy)
    {
        if (hourlyOccupancy.Count != 24) return [];
        var speechByHour = new int[24];
        if (facts.Events is { Count: > 0 } events)
        {
            foreach (var e in events)
            {
                if (e.Kind == SceneEventKind.Speech && !NarrationWords.IsFillerSpeech(e.Text))
                    speechByHour[TimeZoneInfo.ConvertTime(e.AtUtc, facts.Zone).Hour]++;
            }
        }
        var soundSum = new double[24];
        var soundCount = new int[24];
        if (facts.Ticks is { Count: > 0 } ticks)
        {
            foreach (var t in ticks)
            {
                var h = TimeZoneInfo.ConvertTime(t.StartUtc, facts.Zone).Hour;
                if (t.SoundMean > 0) { soundSum[h] += t.SoundMean; soundCount[h]++; }
            }
        }
        var lowPostureDay = facts.DaySummary?.Bodies?.PostureScore is < 65;
        var states = new List<string>(24);
        for (var h = 0; h < 24; h++)
        {
            if (hourlyOccupancy[h] <= 0.02)
            {
                states.Add("away");
            }
            else if (speechByHour[h] >= 2 || (soundCount[h] > 0 && soundSum[h] / soundCount[h] >= 0.32))
            {
                states.Add("talk");
            }
            else if (lowPostureDay)
            {
                states.Add("slouch");
            }
            else
            {
                states.Add("focus");
            }
        }
        return states;
    }

    private static IEnumerable<RecapNumberDto> PostureNumbers(PresenceStatsDto p)
    {
        if (p.SittingSeconds + p.StandingSeconds + p.LyingSeconds < 1) yield break;
        yield return new() { Label = "Sitting", Value = Duration(TimeSpan.FromSeconds(p.SittingSeconds)) };
        yield return new() { Label = "Standing", Value = Duration(TimeSpan.FromSeconds(p.StandingSeconds)) };
        if (p.LongestSittingSeconds >= 60)
            yield return new() { Label = "Longest sit", Value = Duration(TimeSpan.FromSeconds(p.LongestSittingSeconds)) };
    }

    private static string Summary(RecapFacts facts, IReadOnlyDictionary<string, string> names)
    {
        var p = facts.Presence;
        if (p.SecondsObserved <= 0) return NothingObserved;

        var events = facts.Events ?? [];
        var told = string.Join(' ', new[]
        {
            SceneNarrator.Tell(events, facts.Zone, names),
            SceneNarrator.Atmosphere(facts.Ticks ?? [], events, facts.Zone, names)
        }.Where(s => s is not null));
        if (told.Length > 0) return told;

        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"PoWatch watched for {Duration(TimeSpan.FromSeconds(p.SecondsObserved))} and someone was in frame {p.Occupancy:0%} of that time.")
        };

        parts.Add(p.Visits switch
        {
            0 => "Nobody came or went.",
            1 => "There was one visit.",
            _ => string.Create(CultureInfo.InvariantCulture, $"There were {p.Visits} visits, about {p.VisitsPerHour:0.#} an hour, with up to {p.PeakConcurrency} at once.")
        });

        if (p.BusiestStartUtc is { } busiest)
            parts.Add($"The busiest minute was {Local(busiest, facts.Zone)}.");

        if (facts.Patterns?.Anomalies.FirstOrDefault(a => a.Flagged) is { } unusual)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{char.ToUpperInvariant(unusual.Metric[0])}{unusual.Metric[1..]} was unusual — {Math.Abs(unusual.Z ?? 0):0.0}σ {(unusual.Z > 0 ? "above" : "below")} your usual."));

        return string.Join(' ', parts);
    }

    private static List<string> Highlights(RecapFacts facts, string? vsUsual)
    {
        var highlights = new List<string>();
        if (facts.NamedPeople is { Count: > 0 } people)
            highlights.Add($"With you: {string.Join(", ", people)}.");
        if (!string.IsNullOrWhiteSpace(vsUsual))
            highlights.Add($"Compared to usual: {vsUsual}.");
        if (facts.DaySummary?.Desk is { FocusSeconds: >= 60 } desk)
        {
            var streak = desk.LongestFocusSeconds >= 60 ? $" (longest streak {ShortDuration(desk.LongestFocusSeconds)})" : string.Empty;
            var talk = desk.TalkingSeconds >= 60 ? $" · talking {ShortDuration(desk.TalkingSeconds)}" : string.Empty;
            highlights.Add($"Focus: {ShortDuration(desk.FocusSeconds)}{streak}{talk}.");
        }
        if (facts.DaySummary?.Bodies is { PostureScore: { } posture })
            highlights.Add($"Posture: {posture:0}% upright.");
        if (facts.DaySummary?.Scene is { } scene)
        {
            var topActs = scene.InteractionSeconds.Where(kv => kv.Value >= 5).OrderByDescending(kv => kv.Value).Take(4)
                .Select(kv => $"{kv.Key.ToLowerInvariant()} ({ShortDuration(kv.Value)})").ToList();
            if (topActs.Count > 0) highlights.Add($"Activities: {string.Join(", ", topActs)}.");
            if (scene.VisibleTextOcr.Count > 0) highlights.Add($"Visible text read: “{string.Join(" · ", scene.VisibleTextOcr.Take(5))}”.");
            if (scene.SceneRegions.Count > 0) highlights.Add($"Scene details: {string.Join(", ", scene.SceneRegions.Take(5))}.");
            if (scene.ConversationTurns > 0)
            {
                var parts = new List<string> { $"{scene.ConversationTurns} turn{(scene.ConversationTurns == 1 ? string.Empty : "s")} ({scene.TurnSwitches} switch{(scene.TurnSwitches == 1 ? string.Empty : "es")})" };
                if (scene.SpeakerWordShares.Count > 0)
                    parts.Add(string.Join(", ", scene.SpeakerWordShares.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Key} {kv.Value:0}%")));
                if (scene.MeanWordsPerMin is { } wpm) parts.Add($"~{wpm:0} wpm");
                if (scene.MeanPitchHz is { } hz) parts.Add($"{hz:0} Hz");
                highlights.Add($"Conversation: {string.Join(" · ", parts)}.");
            }
            var meaningfulSounds = scene.ConcurrentSounds.Where(s => !DeskWellness.IsBackgroundNoise(s)).Take(5).ToList();
            if (meaningfulSounds.Count > 0) highlights.Add($"Sounds heard: {string.Join(", ", meaningfulSounds)}.");
            var envParts = new List<string>();
            if (DeskWellness.LightingComfort(scene.MeanColorTempKelvin, null, 12) is { } comfort)
                envParts.Add($"lighting: {comfort.Pill} · {comfort.Advice}");
            else if (!string.IsNullOrWhiteSpace(scene.LightingTone) && scene.MeanColorTempKelvin is { } k)
                envParts.Add($"lighting {scene.LightingTone.ToLowerInvariant()} ({k}K)");
            if (scene.ApparelColors.Count > 0) envParts.Add($"apparel: {string.Join(", ", scene.ApparelColors.Take(4))}");
            if (envParts.Count > 0) highlights.Add($"Workspace: {string.Join(" · ", envParts)}.");
        }
        if (facts.DaySummary?.Faces is { } faceSum)
        {
            var gazeParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(faceSum.DominantGazeTarget))
            {
                var share = faceSum.GazeTargetShares.TryGetValue(faceSum.DominantGazeTarget, out var pct) ? $" ({pct:0}%)" : string.Empty;
                gazeParts.Add($"gaze mostly {faceSum.DominantGazeTarget.ToLowerInvariant()}{share}");
            }
            if (faceSum.LongestFocusStreakSec is >= 5) gazeParts.Add($"longest focus {ShortDuration(faceSum.LongestFocusStreakSec.Value)}");
            if (faceSum.MutualGazeShare is >= 0.01) gazeParts.Add($"mutual gaze {faceSum.MutualGazeShare.Value:P0}");
            var plainExpr = DeskWellness.HumanizeActionUnits(faceSum.TopActionUnits, 4);
            if (plainExpr.Count > 0) gazeParts.Add($"expressions: {string.Join(", ", plainExpr)}");
            if (gazeParts.Count > 0) highlights.Add($"Gaze & expressions: {string.Join(" · ", gazeParts)}.");
        }
        if (facts.DaySummary?.Bodies is { } bodySum)
        {
            var kinParts = new List<string>();
            if (bodySum.MeanNeckAngleDeg is { } na) kinParts.Add($"{na:0}° neck bend");
            if (bodySum.MeanTrunkAngleDeg is { } ta) kinParts.Add($"{ta:0}° trunk lean");
            if (bodySum.MeanFidgetIndex is { } fi) kinParts.Add($"fidget {fi:0}");
            if (bodySum.InterpersonalDistanceMeters is { } dist) kinParts.Add($"spacing {dist:0.0} m");
            if (kinParts.Count > 0) highlights.Add($"Ergonomics: {string.Join(", ", kinParts)}.");
        }

        if (facts.Environment.Switches.Count > 0)
            highlights.Add($"The lights were switched {Quantity(facts.Environment.Switches.Count, "time")}.");

        var keywords = facts.Environment.Words
            .Select(w => w.Word)
            .Where(w => w.Length >= 3 && !NoisyKeywords.Contains(w) && !DeskWellness.IsTrivialObject(w))
            .Take(4)
            .ToList();
        if (keywords.Count > 0)
            highlights.Add($"Key themes: {string.Join(", ", keywords)}.");

        if (facts.Environment.WeirdestCaption is { } weird)
            highlights.Add($"Weirdest caption: “{weird}”");
        if (facts.Presence.LongestSittingSeconds >= 1800)
            highlights.Add($"Longest sit: {Duration(TimeSpan.FromSeconds(facts.Presence.LongestSittingSeconds))} without a break.");
        if (facts.Presence.LongestStillSeconds >= 600)
            highlights.Add($"Stillest stretch: {Duration(TimeSpan.FromSeconds(facts.Presence.LongestStillSeconds))} without anything moving.");
        return highlights;
    }

    internal static string Duration(TimeSpan span)
    {
        if (span.TotalSeconds < 1) return "no time";
        var units = new (int Value, string Name)[]
        {
            (span.Days / 7, "week"),
            (span.Days % 7, "day"),
            (span.Hours, "hour"),
            (span.Minutes, "minute"),
            (span.Seconds, "second"),
        };
        var parts = new List<string>(2);
        foreach (var (value, name) in units)
        {
            if (value <= 0) continue;
            parts.Add(Quantity(value, name));
            if (parts.Count == 2) break;
        }
        return parts.Count == 0 ? "no time" : string.Join(", ", parts);
    }

    private static string ShortDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h {span.Minutes:00}m")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))}m");
    }

    private static string EnsurePeriod(string s) =>
        s.EndsWith('.') || s.EndsWith('!') || s.EndsWith('?') ? s : s + '.';

    private static string Quantity(long count, string singular) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? singular : $"{singular}s")}");

    private static string Local(DateTimeOffset? instant, TimeZoneInfo zone) =>
        instant is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture) : "—";

    [GeneratedRegex(@"^Person\s+#?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex AnonymousPerson();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceSplit();

    [GeneratedRegex(@"\s*\(?\b\d{4,5}\s*K\)?")]
    private static partial Regex KelvinToken();

    [GeneratedRegex(@"\b([01]?\d|2[0-3]):([0-5]\d)\b")]
    private static partial Regex ClockToken();
}
