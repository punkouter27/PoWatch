using System.Globalization;
using PoWatch.Domain.Models;
using static PoWatch.Application.Features.Stories.NarrationWords;

namespace PoWatch.Application.Features.Stories;

/// <summary>
/// Tells what happened in front of the camera from the scene events: who came in and from where, what
/// the caption model saw them doing, who left, when the lights changed. Times are the only numbers, so
/// a recap reads as a story rather than a table; the numbers themselves stay in the recap's grid.
/// </summary>
public static class SceneNarrator
{
    /// <summary>Events further apart than this start a new beat of the story.</summary>
    private static readonly TimeSpan BeatGap = TimeSpan.FromMinutes(3);

    /// <summary>A long day keeps its busiest beats, still told in order.</summary>
    private const int MaxBeats = 6;

    /// <summary>The story of <paramref name="events"/>, or null when nothing happened worth telling.</summary>
    /// <param name="names">Regular id → the name it goes by, for tracks that were recognised.</param>
    public static string? Tell(IEnumerable<SceneEvent> events, TimeZoneInfo zone, IReadOnlyDictionary<string, string> names)
    {
        ArgumentNullException.ThrowIfNull(events);
        var ordered = events.Where(Tellable).OrderBy(e => e.AtUtc).ToList();
        if (ordered.Count == 0) return null;
        // A track is only recognised as a regular by the time it leaves; its exit names its entrance too.
        var regularOf = ordered.Where(e => e is { Kind: SceneEventKind.TrackExit, RegularId: not null, TrackId: not null })
            .GroupBy(e => e.TrackId!).ToDictionary(g => g.Key, g => g.Last().RegularId!);
        ordered = [.. ordered.Select(e => e.RegularId is null && e.TrackId is { } track && regularOf.TryGetValue(track, out var regular) ? e with { RegularId = regular } : e)];

        var beats = new List<List<SceneEvent>> { new() { ordered[0] } };
        foreach (var e in ordered.Skip(1))
        {
            if (e.AtUtc - beats[^1][^1].AtUtc > BeatGap) beats.Add([]);
            beats[^1].Add(e);
        }
        var told = beats.Count <= MaxBeats
            ? beats
            : [.. beats.OrderByDescending(b => b.Count).Take(MaxBeats).OrderBy(b => b[0].AtUtc)];

        var seenCaptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sentences = new List<string>();
        for (var i = 0; i < told.Count; i++)
        {
            var beat = told[i];
            var when = $"{(i == 0 ? "At" : Opener(i))} {Clock(beat[0].AtUtc, zone)}";
            var arrived = Who(beat.Where(e => e.Kind == SceneEventKind.TrackEnter && IsMover(e)), names);
            var objects = Things(beat.Where(e => e.Kind == SceneEventKind.TrackEnter && !IsMover(e)));
            var left = Who(beat.Where(e => e.Kind == SceneEventKind.TrackExit && IsMover(e)), names);
            var caption = beat.Where(e => e.Kind == SceneEventKind.Caption && seenCaptions.Add(e.Text!.Trim())).Select(e => e.Text!.Trim()).FirstOrDefault();
            var lights = beat.LastOrDefault(e => e.Kind is SceneEventKind.LightsOn or SceneEventKind.LightsOff);
            var line = beat.FirstOrDefault(e => e.Kind == SceneEventKind.Speech && !IsFillerSpeech(e.Text));
            var said = line?.Text!.Trim();
            // Who said it, when their voice was known; otherwise "someone".
            var speaker = line?.RegularId is { } speakerId && names.TryGetValue(speakerId, out var speakerName) ? speakerName : "someone";
            var heard = Sounds(beat);

            if (arrived.Count > 0)
            {
                var edge = beat.First(e => e.Kind == SceneEventKind.TrackEnter && IsMover(e)).Edge;
                sentences.Add($"{when}, {Join(arrived)} came in{From(edge)}.");
            }
            else if (caption is not null)
            {
                sentences.Add($"{when}, the camera saw this: “{Sentence(caption)}”");
                caption = null;
            }
            else if (said is not null)
            {
                sentences.Add($"{when}, {speaker} said: “{Sentence(said)}”");
                said = null;
            }
            else if (heard.Count > 0)
            {
                sentences.Add($"{when}, the microphone picked up {Join(heard)}.");
                heard = [];
            }
            else if (lights is not null)
            {
                sentences.Add($"{when}, the lights went {(lights.Kind == SceneEventKind.LightsOn ? "on" : "off")}.");
                lights = null;
            }
            else if (objects.Count > 0)
            {
                sentences.Add($"{when}, {Join(objects)} {(objects.Count == 1 ? "was" : "were")} in view.");
                objects = [];
            }
            else if (left.Count > 0)
            {
                sentences.Add($"{when}, {Join(left)} left.");
                left = [];
            }
            else continue;

            if (caption is not null) sentences.Add($"The camera saw this: “{Sentence(caption)}”");
            if (said is not null) sentences.Add($"{Capital(speaker)} said: “{Sentence(said)}”");
            if (heard.Count > 0) sentences.Add($"The microphone picked up {Join(heard)}.");
            if (objects.Count > 0) sentences.Add($"{Capital(Join(objects))} {(objects.Count == 1 ? "was" : "were")} in view.");
            if (left.Count > 0) sentences.Add($"{Capital(Join(left))} left again{To(beat.Last(e => e.Kind == SceneEventKind.TrackExit && IsMover(e)).Edge)}.");
            if (lights is not null) sentences.Add($"The lights went {(lights.Kind == SceneEventKind.LightsOn ? "on" : "off")}.");
        }

        if (sentences.Count == 0) return null;
        // Ending on everyone gone says so; a story that ends on the lights or a caption ends there.
        if (ordered[^1] is { Kind: SceneEventKind.TrackExit } last && IsMover(last) && Inside(ordered) == 0)
            sentences.Add($"By {Clock(last.AtUtc, zone)} the room was quiet again.");
        return string.Join(' ', sentences);
    }

    /// <summary>
    /// The feel of the window from its telemetry, in words: the light and its colour, the liveliest
    /// moment and the longest still stretch, where in the frame things moved, how people held themselves
    /// (where posture was read), how many were in view at once and who stayed longest. Null when there are no ticks.
    /// </summary>
    public static string? Atmosphere(IReadOnlyList<Tick> ticks, IEnumerable<SceneEvent> events, TimeZoneInfo zone, IReadOnlyDictionary<string, string> names)
    {
        ArgumentNullException.ThrowIfNull(ticks);
        ArgumentNullException.ThrowIfNull(events);
        if (ticks.Count == 0) return null;
        var ordered = ticks.OrderBy(t => t.StartUtc).ToList();
        var sentences = new List<string>();

        // Light: how it started and ended, and its colour — and, when the room dipped or brightened in
        // between, that too: "stayed bright throughout" is wrong about a room that sat dark for an hour.
        var opening = Light(ordered.Take(6).Average(t => t.LuminanceMean));
        var closing = Light(ordered.TakeLast(6).Average(t => t.LuminanceMean));
        var trough = Light(ordered.Min(t => t.LuminanceMean));
        var peak = Light(ordered.Max(t => t.LuminanceMean));
        var colour = Colour(ordered.SelectMany(t => t.Palette.Take(1)).ToList());
        var words = ordered.Select(t => Light(t.LuminanceMean)).Distinct().Count();
        if (opening != closing) sentences.Add($"The room went from {opening} to {closing}{colour}.");
        else if (words == 1) sentences.Add($"The room stayed {opening}{colour} throughout.");
        else if (trough != opening) sentences.Add($"The room was {opening}{colour} for most of the session, dropping to {trough}.");
        else sentences.Add($"The room was {opening}{colour} for most of the session, reaching {peak}.");

        // Motion: the liveliest moment, and the longest stretch where nothing moved.
        var liveliest = ordered.MaxBy(t => t.MotionMax)!;
        if (liveliest.MotionMax >= 0.05) sentences.Add($"The liveliest moment came at {Clock(liveliest.StartUtc, zone)}.");
        if (LongestStill(ordered) is { } still && still.To - still.From >= TimeSpan.FromMinutes(5))
            sentences.Add($"Between {Clock(still.From, zone)} and {Clock(still.To, zone)} nothing moved at all.");

        // Where: the busiest third of the frame, across and from front to back.
        if (Where(ordered) is { } where) sentences.Add($"Most of the movement was {where}.");

        // Sound: how loud the room was, and its loudest moment (only when the microphone was listening).
        var listened = ordered.Where(t => t.SoundMax > 0).ToList();
        if (listened.Count > 0)
        {
            sentences.Add(listened.Average(t => t.SoundMean) switch
            {
                < 0.15 => "It was quiet.",
                < 0.35 => "There was a soft background murmur.",
                < 0.55 => "It was fairly noisy.",
                _ => "It was loud."
            });
            var loudest = listened.MaxBy(t => t.SoundMax)!;
            if (loudest.SoundMax >= 0.6) sentences.Add($"The loudest moment was at {Clock(loudest.StartUtc, zone)}.");
        }

        // Phone sensors (the native app only): measured light, the pressure trend, and the camera being moved.
        sentences.AddRange(PhoneSensors(ordered, zone));

        // Posture: how the time in frame was mostly spent, once there is a minute of it to go on.
        if (Posture(ordered) is { } posture) sentences.Add(posture);

        // Company: the most in view at once, and the longest stay.
        var together = ordered.Max(t => t.Classes.Where(c => EntityClasses.IsPresence(c.Key)).Sum(c => c.Value.Max));
        if (together >= 2) sentences.Add($"At the busiest, {Count(together)} were in view together.");
        var stay = events.Where(e => e.Kind == SceneEventKind.TrackExit && IsMover(e) && e.DwellSeconds is > 60).MaxBy(e => e.DwellSeconds);
        if (stay is not null)
        {
            var who = stay.RegularId is { } id && names.TryGetValue(id, out var name) ? name : Article(stay.Class!);
            sentences.Add($"{Capital(who)} stayed longest, {Stay(stay.DwellSeconds!.Value)}.");
        }

        return string.Join(' ', sentences);
    }

    /// <summary>A posture held for this share of the time someone's posture was read is how the time was "mostly" spent.</summary>
    private const double MostlyShare = 0.7;

    private static string? Posture(IReadOnlyList<Tick> ticks)
    {
        var (sitting, standing, lying) = (ticks.Sum(t => t.SittingSeconds), ticks.Sum(t => t.StandingSeconds), ticks.Sum(t => t.LyingSeconds));
        var read = sitting + standing + lying;
        if (read < 60) return null;
        if (sitting >= read * MostlyShare) return "Most of the time in frame was spent sitting down.";
        if (standing >= read * MostlyShare) return "Most of the time in frame was spent on foot.";
        if (lying >= read * MostlyShare) return "Most of the time in frame was spent lying down.";
        return lying > Math.Max(sitting, standing)
            ? "The time in frame was split between lying down and being up."
            : "The time in frame was split between sitting and being on foot.";
    }

    /// <summary>
    /// Sentences from a phone's own sensors, each only when that sensor reported: the measured light
    /// range, a pressure swing big enough to mean weather (2 hPa or more), and when the camera itself moved.
    /// </summary>
    internal static IEnumerable<string> PhoneSensors(IReadOnlyList<Tick> ordered, TimeZoneInfo zone)
    {
        var lit = ordered.Where(t => t.AmbientLux is not null).ToList();
        if (lit.Count > 0)
        {
            var low = lit.Min(t => t.AmbientLux!.Value);
            var high = lit.Max(t => t.AmbientLux!.Value);
            yield return high - low < 20
                ? $"The light meter read a steady {Lux(low)} lux."
                : $"The light meter ranged from {Lux(low)} to {Lux(high)} lux.";
        }

        var pressed = ordered.Where(t => t.PressureHpa is not null).ToList();
        if (pressed.Count >= 2)
        {
            // Opening vs closing readings, never overlapping (a short session has fewer than twelve).
            var span = Math.Min(6, pressed.Count / 2);
            var swing = pressed.TakeLast(span).Average(t => t.PressureHpa!.Value) - pressed.Take(span).Average(t => t.PressureHpa!.Value);
            if (Math.Abs(swing) >= 2)
                yield return swing < 0
                    ? $"Air pressure fell {Math.Abs(swing):0} hPa — weather moving in."
                    : $"Air pressure rose {swing:0} hPa — weather clearing.";
        }

        var moved = ordered.Where(t => t.DeviceMovedSeconds > 0).ToList();
        if (moved.Count > 0)
            yield return moved.Count == 1
                ? $"The camera itself was moved at {Clock(moved[0].StartUtc, zone)}."
                : $"The camera itself was moved {moved.Count} times, first at {Clock(moved[0].StartUtc, zone)}.";

        static string Lux(double v) => v < 10 ? v.ToString("0.#", CultureInfo.InvariantCulture) : v.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static (DateTimeOffset From, DateTimeOffset To)? LongestStill(IReadOnlyList<Tick> ordered)
    {
        (DateTimeOffset From, DateTimeOffset To)? best = null;
        DateTimeOffset? start = null;
        foreach (var t in ordered.Append(null))
        {
            if (t is not null && t.MotionMean < 0.005)
            {
                start ??= t.StartUtc;
                continue;
            }
            if (start is { } from)
            {
                var to = t?.StartUtc ?? ordered[^1].StartUtc.AddSeconds(ordered[^1].DurationSeconds);
                if (best is null || to - from > best.Value.To - best.Value.From) best = (from, to);
            }
            start = null;
        }
        return best;
    }

    private static string? Where(IReadOnlyList<Tick> ticks)
    {
        var sum = new double[SpatialGrid.Cells];
        foreach (var t in ticks.Where(t => t.MotionGrid.Count == SpatialGrid.Cells))
            for (var i = 0; i < SpatialGrid.Cells; i++) sum[i] += t.MotionGrid[i];
        var total = sum.Sum();
        if (total <= 0) return null;

        var thirds = new double[3];
        var halves = new double[2];
        for (var i = 0; i < SpatialGrid.Cells; i++)
        {
            thirds[Math.Min(2, i % SpatialGrid.Columns * 3 / SpatialGrid.Columns)] += sum[i];
            halves[i / SpatialGrid.Columns < SpatialGrid.Rows / 2 ? 0 : 1] += sum[i];
        }
        var across = Array.IndexOf(thirds, thirds.Max());
        // Only worth saying when one part clearly leads; an even spread says nothing.
        var side = thirds[across] / total >= 0.45 ? across switch { 0 => "on the left", 2 => "on the right", _ => "in the middle" } : null;
        var depth = halves.Max() / total >= 0.65 ? (halves[0] > halves[1] ? "toward the back" : "near the camera") : null;
        return (side, depth) switch
        {
            (null, null) => null,
            ({ } s, null) => $"{s} of the frame",
            (null, { } d) => d,
            ({ } s, { } d) => $"{s} of the frame, {d}"
        };
    }

    private static bool Tellable(SceneEvent e) => e.Kind switch
    {
        SceneEventKind.TrackEnter or SceneEventKind.TrackExit => !string.IsNullOrWhiteSpace(e.Class),
        SceneEventKind.Caption or SceneEventKind.Speech or SceneEventKind.Sound => !string.IsNullOrWhiteSpace(e.Text),
        SceneEventKind.LightsOn or SceneEventKind.LightsOff => true,
        _ => false
    };

    private static bool IsMover(SceneEvent e) => e.Class is { Length: > 0 } name && EntityClasses.IsPresence(name);

    /// <summary>The beat's recognised sounds, each once, as a phrase: "a dog barking", "music".</summary>
    private static List<string> Sounds(IEnumerable<SceneEvent> beat) =>
        [.. beat.Where(e => e.Kind == SceneEventKind.Sound && !Untold(e.Text!)).Select(e => SoundPhrase(e.Text!)).Distinct()];

    /// <summary>
    /// Who in the beat, each once, in order: a regular by label ("Person 3"), anyone else as "a dog". More than
    /// three keeps the first two by name and counts the rest ("Person 11, Person 3 and 3 others"): a list of five
    /// labels in one sentence is unreadable, and is usually one person recognised several ways.
    /// </summary>
    private static List<string> Who(IEnumerable<SceneEvent> tracks, IReadOnlyDictionary<string, string> names)
    {
        var who = Everyone(tracks, names);
        return who.Count <= MaxNamed ? who : [who[0], who[1], $"{who.Count - 2} others"];
    }

    private const int MaxNamed = 3;

    private static List<string> Everyone(IEnumerable<SceneEvent> tracks, IReadOnlyDictionary<string, string> names) =>
        [.. tracks
            .GroupBy(e => e.RegularId is { } id && names.TryGetValue(id, out var known) ? known : e.Class!.ToLowerInvariant())
            .Select(g => names.Values.Contains(g.Key)
                ? g.Key
                // The same regular coming back is one of them; only different ones (or unknown tracks) add up.
                : g.Select(e => e.RegularId ?? e.TrackId).Distinct().Count() switch
                {
                    1 => Article(g.Key),
                    2 => $"two {Plural(g.Key)}",
                    _ => $"several {Plural(g.Key)}"
                })];

    private static List<string> Things(IEnumerable<SceneEvent> tracks) =>
        [.. tracks.Select(e => Article(e.Class!)).Distinct()];

    /// <summary>Tracks in frame after the last event: entrances minus exits.</summary>
    private static int Inside(IEnumerable<SceneEvent> events) =>
        events.Where(IsMover).GroupBy(e => e.TrackId).Count(g => g.Last().Kind == SceneEventKind.TrackEnter);

    private static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static readonly HashSet<string> FillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "mmm", "mhm", "uh", "um", "umm", "hmm", "hm", "ah", "oh", "eh", "er", "yeah", "yep", "ok", "okay"
    };

    /// <summary>Skips 1-word filler utterances ("Mm.", "Uh.") so they do not clutter recaps.</summary>
    internal static bool IsFillerSpeech(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var letters = new string([.. text.Where(c => char.IsLetter(c) || char.IsWhiteSpace(c))]).Trim();
        if (letters.Length < 4) return true;
        var words = letters.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 1 && FillerWords.Contains(words[0]);
    }
}
