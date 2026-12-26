using System.Globalization;
using PoWatch.Domain.Models;
using static PoWatch.Application.Features.Stories.NarrationWords;

namespace PoWatch.Application.Features.Stories;

/// <summary>
/// What one session's story is told from: the clock, the cast, the beats in order and one note on the
/// room itself. Every line is a fact, not a sentence, so a model has something to tell rather than
/// something to reword.
/// </summary>
public sealed record StoryPlan(
    string From,
    string To,
    string Lasted,
    IReadOnlyList<string> Timeline,
    IReadOnlyList<string> Cast,
    string? Room)
{
    /// <summary>No beats: the session left nothing a story could be told from.</summary>
    public bool IsEmpty => Timeline.Count == 0;
}

/// <summary>
/// Turns a session's events and ticks into the beats a story is told from. Terse lines ("15:20 in from
/// the left: Person 4") rather than prose, and the room described once for the whole session: the old
/// input was chapters of finished sentences, each restating the light, the loudest moment and the posture
/// as though they had happened in that ten minutes, which is what made a joined story read as a list of
/// facts. Captions, quotes and sounds are capped and de-duplicated per ten-minute block, so a session
/// that captioned the same desk every twenty seconds still reads as one scene.
/// </summary>
public static class StoryBeats
{
    private static readonly TimeSpan Block = TimeSpan.FromMinutes(10);

    /// <summary>Arrivals or departures this close together are one movement of the room.</summary>
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(2);

    private const int CaptionsPerBlock = 2;
    private const int QuotesPerBlock = 2;
    private const int SoundsPerBlock = 2;
    private const int ObjectsPerBlock = 2;
    private const int CastKept = 6;
    private const int MaxNamed = 3;

    /// <summary>The plan for a session, or one with no beats when nothing tellable happened.</summary>
    public static StoryPlan Plan(IEnumerable<SceneEvent> events, IReadOnlyList<Tick> ticks, TimeZoneInfo zone, IReadOnlyDictionary<string, string> names)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(ticks);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(names);

        var ordered = events.Where(Tellable).OrderBy(e => e.AtUtc).ToList();
        if (ordered.Count == 0) return new StoryPlan(string.Empty, string.Empty, string.Empty, [], [], null);

        // A track is only recognised as a regular by the time it leaves; its exit names its entrance too.
        var regularOf = ordered.Where(e => e is { Kind: SceneEventKind.TrackExit, RegularId: not null, TrackId: not null })
            .GroupBy(e => e.TrackId!).ToDictionary(g => g.Key, g => g.Last().RegularId!);
        ordered = [.. ordered.Select(e => e.RegularId is null && e.TrackId is { } track && regularOf.TryGetValue(track, out var id) ? e with { RegularId = id } : e)];

        var start = ordered[0].AtUtc;
        var last = ordered[^1].AtUtc;
        var seenCaptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenQuotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timeline = new List<string>();

        foreach (var block in ordered.GroupBy(e => (e.AtUtc - start).Ticks / Block.Ticks).OrderBy(g => g.Key).Select(g => g.ToList()))
        {
            // Each line carries the moment it happened, so a block's beats still read in order.
            var lines = new List<(DateTimeOffset At, int Order, string Text)>();
            var order = 0;

            void Add(DateTimeOffset at, string text)
            {
                lines.Add((at, order++, text));
            }

            foreach (var move in Movements(block))
            {
                var (kind, edge) = (move[0].Kind, move[0].Edge);
                var who = Join(Who(move, names));
                Add(move[0].AtUtc, kind == SceneEventKind.TrackEnter
                    ? $"{Clock(move[0].AtUtc, zone)} in{From(edge)}: {who}"
                    : $"{Clock(move[0].AtUtc, zone)} out{To(edge)}: {who}");
            }

            var captions = block.Where(e => e.Kind == SceneEventKind.Caption)
                .Where(e => seenCaptions.Add(Key(e.Text!))).Take(CaptionsPerBlock);
            foreach (var caption in captions) Add(caption.AtUtc, $"{Clock(caption.AtUtc, zone)} saw: {Phrase(caption.Text!)}");

            // A quote with a known speaker first: a name is worth more to a story than an unattributed line.
            var quotes = block.Where(e => e.Kind == SceneEventKind.Speech)
                .OrderBy(e => e.RegularId is null ? 1 : 0)
                .Where(e => seenQuotes.Add(Key(e.Text!))).Take(QuotesPerBlock);
            foreach (var quote in quotes)
            {
                var speaker = quote.RegularId is { } id && names.TryGetValue(id, out var known) ? known : "someone";
                Add(quote.AtUtc, $"{Clock(quote.AtUtc, zone)} said ({speaker}): “{Phrase(quote.Text!)}”");
            }

            var sounds = block.Where(e => e.Kind == SceneEventKind.Sound && !Untold(e.Text!))
                .Where(e => seenSounds.Add(Key(e.Text!))).Take(SoundsPerBlock);
            foreach (var sound in sounds) Add(sound.AtUtc, $"{Clock(sound.AtUtc, zone)} heard: {SoundPhrase(sound.Text!)}");

            var things = block.Where(e => e.Kind == SceneEventKind.TrackEnter && !IsMover(e)).Take(ObjectsPerBlock);
            foreach (var thing in things) Add(thing.AtUtc, $"{Clock(thing.AtUtc, zone)} in view: {Article(thing.Class!)}");

            foreach (var lights in block.Where(e => e.Kind is SceneEventKind.LightsOn or SceneEventKind.LightsOff))
                Add(lights.AtUtc, $"{Clock(lights.AtUtc, zone)} lights {(lights.Kind == SceneEventKind.LightsOn ? "on" : "off")}");

            timeline.AddRange(lines.OrderBy(l => l.At).ThenBy(l => l.Order).Select(l => l.Text));
        }

        return new StoryPlan(
            Clock(start, zone),
            Clock(last, zone),
            Lasted(last - start),
            timeline,
            Cast(ordered, zone, names, last),
            SceneNarrator.Atmosphere(ticks, events, zone, names)?.Trim());
    }

    /// <summary>The plan as the lines a prompt is fenced from, one per line.</summary>
    public static IReadOnlyList<string> Lines(StoryPlan plan, PoWatch.Shared.Models.SessionSummaryDto? summary = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.IsEmpty) return [];
        var lines = new List<string> { $"SESSION {plan.From}–{plan.To} · {plan.Lasted}" };
        if (plan.Cast.Count > 0) lines.AddRange(["CAST", .. plan.Cast]);
        lines.AddRange(["TIMELINE", .. plan.Timeline]);
        if (plan.Room is { Length: > 0 } room) lines.AddRange(["ROOM (the whole session)", room]);
        var notes = SummaryLines(summary);
        if (notes.Count > 0) lines.AddRange(["SCENE & BODY NOTES", .. notes]);
        return lines;
    }

    /// <summary>Concise factual notes extracted from <see cref="PoWatch.Shared.Models.SessionSummaryDto"/> for AI story translation.</summary>
    public static IReadOnlyList<string> SummaryLines(PoWatch.Shared.Models.SessionSummaryDto? summary)
    {
        if (summary is null) return [];
        var notes = new List<string>();
        if (summary.Scene is { } s)
        {
            if (s.InteractionSeconds.Count > 0)
            {
                var acts = s.InteractionSeconds.Where(kv => kv.Value >= 1).OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => $"{kv.Key.ToLowerInvariant()} ({Math.Round(kv.Value):0}s)");
                notes.Add($"Activities: {string.Join(", ", acts)}");
            }
            if (s.VisibleTextOcr.Count > 0) notes.Add($"Visible text (OCR): {string.Join(" | ", s.VisibleTextOcr.Take(6))}");
            if (s.SceneRegions.Count > 0) notes.Add($"Scene details: {string.Join(", ", s.SceneRegions.Take(6))}");
            if (s.ConversationTurns > 0)
            {
                var speakers = s.SpeakerWordShares.Count > 0
                    ? $"; shares: {string.Join(", ", s.SpeakerWordShares.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Key} {kv.Value:0}%"))}"
                    : string.Empty;
                var prosody = string.Join(", ", new[]
                {
                    s.MeanWordsPerMin is { } wpm ? $"{wpm:0} wpm" : null,
                    s.MeanPitchHz is { } hz ? $"{hz:0} Hz" : null,
                }.Where(x => x is not null));
                notes.Add($"Conversation: {s.ConversationTurns} turns, {s.TurnSwitches} switches{speakers}{(prosody.Length > 0 ? $"; prosody: {prosody}" : string.Empty)}");
            }
            if (s.ConcurrentSounds.Count > 0) notes.Add($"Sounds: {string.Join(", ", s.ConcurrentSounds.Take(6))}");
            if (!string.IsNullOrWhiteSpace(s.LightingTone) && s.MeanColorTempKelvin is { } k)
                notes.Add($"Lighting: {s.LightingTone.ToLowerInvariant()} ({k}K)");
            if (s.ApparelColors.Count > 0) notes.Add($"Apparel colors: {string.Join(", ", s.ApparelColors.Take(4))}");
            if (s.SpatialRelations.Count > 0) notes.Add($"3D layout: {string.Join("; ", s.SpatialRelations.Take(4))}");
        }
        if (summary.Faces is { } f)
        {
            var faceParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(f.DominantGazeTarget)) faceParts.Add($"gaze mostly {f.DominantGazeTarget.ToLowerInvariant()}");
            if (f.LongestFocusStreakSec is >= 1) faceParts.Add($"longest focus {f.LongestFocusStreakSec:0}s");
            if (f.TotalGlancesAway > 0) faceParts.Add($"{f.TotalGlancesAway} glances away");
            if (f.MutualGazeShare is > 0) faceParts.Add($"mutual gaze {f.MutualGazeShare:P0}");
            if (f.TopActionUnits.Count > 0) faceParts.Add($"FACS: {string.Join(", ", f.TopActionUnits.Take(4))}");
            if (f.ExpressionTransitions > 0) faceParts.Add($"{f.ExpressionTransitions} expression shifts");
            if (faceParts.Count > 0) notes.Add($"Face & gaze: {string.Join(", ", faceParts)}");
        }
        if (summary.Bodies is { } b)
        {
            var bodyParts = new List<string>();
            if (b.MeanNeckAngleDeg is { } na) bodyParts.Add($"neck {na:0}°");
            if (b.MeanTrunkAngleDeg is { } ta) bodyParts.Add($"trunk lean {ta:0}°");
            if (b.MeanFidgetIndex is { } fi) bodyParts.Add($"fidget {fi:0}");
            if (b.LongestStillStreakSeconds >= 10) bodyParts.Add($"still streak {b.LongestStillStreakSeconds:0}s");
            if (b.InterpersonalDistanceMeters is { } d) bodyParts.Add($"spacing {d:0.0}m");
            if (bodyParts.Count > 0) notes.Add($"Body kinematics: {string.Join(", ", bodyParts)}");
        }
        return notes;
    }

    /// <summary>Who was there, longest stay first: a story needs the person who stayed, not the tenth cup.</summary>
    private static List<string> Cast(List<SceneEvent> ordered, TimeZoneInfo zone, IReadOnlyDictionary<string, string> names, DateTimeOffset last)
    {
        var people = ordered.Where(e => IsMover(e) && e.TrackId is not null)
            .GroupBy(e => e.TrackId!)
            .Select(g => g.ToList())
            .Where(g => g[0].Kind == SceneEventKind.TrackEnter)
            .Select(g =>
            {
                var enter = g[0];
                var exit = g.LastOrDefault(e => e.Kind == SceneEventKind.TrackExit);
                var dwell = exit?.DwellSeconds ?? (exit is null ? null : (exit.AtUtc - enter.AtUtc).TotalSeconds);
                return (Who: Label(enter, names), Enter: enter, Exit: exit, Dwell: dwell);
            })
            .OrderByDescending(p => p.Dwell ?? -1)
            .ThenBy(p => p.Enter.AtUtc)
            .Take(CastKept)
            .ToList();

        var longest = people.Count > 1 && people[0].Dwell is > 60;
        return [.. people.Select((p, index) =>
        {
            var arrival = $"arrived {Clock(p.Enter.AtUtc, zone)}{From(p.Enter.Edge)}";
            var stay = p.Dwell is { } dwell ? $", {Lasted(TimeSpan.FromSeconds(dwell))} in frame" : string.Empty;
            var going = p.Exit is { } exit ? $", left {Clock(exit.AtUtc, zone)}" : $", still there at {Clock(last, zone)}";
            var most = index == 0 && longest ? ", the longest stay" : string.Empty;
            return $"{Capital(p.Who)}: {arrival}{going}{stay}{most}.";
        })];
    }

    /// <summary>Consecutive arrivals (or departures) within a couple of minutes are one movement of the room.</summary>
    private static List<List<SceneEvent>> Movements(List<SceneEvent> block)
    {
        var moves = new List<List<SceneEvent>>();
        foreach (var e in block.Where(e => e.Kind is SceneEventKind.TrackEnter or SceneEventKind.TrackExit && IsMover(e)))
        {
            var current = moves.Count > 0 ? moves[^1] : null;
            if (current is not null && current[0].Kind == e.Kind && current[0].Edge == e.Edge && e.AtUtc - current[^1].AtUtc <= Together)
                current.Add(e);
            else
                moves.Add([e]);
        }
        return moves;
    }

    /// <summary>Who in a movement, each once: a regular by name first ("Person 3"), anyone else as "a dog" after.</summary>
    private static List<string> Who(IEnumerable<SceneEvent> group, IReadOnlyDictionary<string, string> names)
    {
        var who = group
            .GroupBy(e => e.RegularId is { } id && names.TryGetValue(id, out var known) ? known : e.Class!.ToLowerInvariant())
            .Select(g => (Named: names.Values.Contains(g.Key), Text: names.Values.Contains(g.Key)
                ? g.Key
                : g.Count() switch
                {
                    1 => Article(g.Key),
                    2 => $"two {Plural(g.Key)}",
                    _ => $"several {Plural(g.Key)}"
                }))
            // A named person before "a person": "Person 4, Person 11 and a person" is one read, and the
            // short list below keeps the two names.
            .OrderBy(w => w.Named ? 0 : 1)
            .Select(w => w.Text)
            .ToList();
        return who.Count <= MaxNamed ? who : [who[0], who[1], $"{who.Count - 2} others"];
    }

    private static string Label(SceneEvent enter, IReadOnlyDictionary<string, string> names) =>
        enter.RegularId is { } id && names.TryGetValue(id, out var known) ? known : Article(enter.Class!);

    private static bool Tellable(SceneEvent e) => e.Kind switch
    {
        SceneEventKind.TrackEnter or SceneEventKind.TrackExit => !string.IsNullOrWhiteSpace(e.Class),
        SceneEventKind.Caption or SceneEventKind.Speech or SceneEventKind.Sound => !string.IsNullOrWhiteSpace(e.Text),
        SceneEventKind.LightsOn or SceneEventKind.LightsOff => true,
        _ => false
    };

    private static bool IsMover(SceneEvent e) => e.Class is { Length: > 0 } name && EntityClasses.IsPresence(name);

    /// <summary>A caption or a quote as one line: whitespace collapsed, and the words otherwise exactly as given.</summary>
    private static string Phrase(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>Two spellings of the same caption are the same sighting.</summary>
    private static string Key(string text) => Phrase(text).ToLowerInvariant();

    /// <summary>A span as one says it: "1 hour 30 minutes", not "1 hour, 30 minutes" in the middle of a clause.</summary>
    private static string Lasted(TimeSpan span)
    {
        var minutes = (int)Math.Round(span.TotalMinutes);
        if (minutes < 1) return "under a minute";
        if (minutes < 60) return $"{minutes} minutes";
        var hours = minutes / 60;
        var rest = minutes % 60;
        var counted = $"{hours} hour{(hours == 1 ? string.Empty : "s")}";
        return rest == 0 ? counted : $"{counted} {rest} minutes";
    }

    private static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
}
