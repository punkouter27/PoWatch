using PoWatch.Domain.Models;

namespace PoWatch.Application.Features.Stories;

/// <summary>
/// The words <see cref="SceneNarrator"/> tells a story in: sounds as a person would name them, light and
/// colour, counts and stays, edges of the frame, and the small grammar of articles, plurals and lists.
/// </summary>
internal static class NarrationWords
{
    internal static string Light(double luminance) => luminance switch
    {
        < 0.15 => "dark",
        < 0.35 => "dim",
        < 0.65 => "softly lit",
        _ => "bright"
    };

    /// <summary>", in warm orange light": the hue the dominant colours share most, or nothing when they are grey.</summary>
    internal static string Colour(IReadOnlyList<int> dominant)
    {
        var hues = dominant.Select(Hue).Where(h => h is not null).GroupBy(h => h).OrderByDescending(g => g.Count()).FirstOrDefault();
        return hues is null || hues.Count() < dominant.Count / 3 ? string.Empty : $", in {hues.Key} tones";
    }

    private static string? Hue(int rgb)
    {
        double r = (rgb >> 16 & 0xFF) / 255.0, g = (rgb >> 8 & 0xFF) / 255.0, b = (rgb & 0xFF) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        if (max - min < 0.12 || max < 0.12) return null;
        var hue = max == r ? 60 * (((g - b) / (max - min)) % 6) : max == g ? 60 * (((b - r) / (max - min)) + 2) : 60 * (((r - g) / (max - min)) + 4);
        if (hue < 0) hue += 360;
        return hue switch
        {
            < 20 or >= 330 => "warm red",
            < 45 => "warm orange",
            < 70 => "yellow",
            < 160 => "green",
            < 200 => "teal",
            < 260 => "blue",
            _ => "purple"
        };
    }

    internal static string Count(int n) => n switch
    {
        2 => "two",
        3 => "three",
        4 => "four",
        5 => "five",
        6 => "six",
        7 => "seven",
        8 => "eight",
        9 => "nine",
        10 => "ten",
        _ => "more than ten"
    };

    internal static string Stay(double seconds) => seconds switch
    {
        < 150 => "a couple of minutes",
        < 3600 => $"about {Math.Round(seconds / 60)} minutes",
        < 7200 => "over an hour",
        _ => $"about {Math.Round(seconds / 3600)} hours"
    };

    // Generic tones say nothing, and body/micro-noise sounds read as medical or noisy clutter.
    private static readonly string[] NoiseTokens =
    [
        "heart", "breath", "stomach", "gurgle", "throat", "cough", "sneeze",
        "sniff", "snort", "burp", "hiccup", "groan", "grunt", "sigh",
        "gasp", "yawn", "chewing", "mastication", "swallowing",
        "static", "white noise", "hiss", "buzz"
    ];

    internal static bool Untold(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return true;
        if (label.Equals("Sound effect", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Sine wave", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Hum", StringComparison.OrdinalIgnoreCase)) return true;
        return NoiseTokens.Any(t => label.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    // AudioSet's labels as a person would say them; anything else is its own label in lower case.
    private static readonly Dictionary<string, string> SoundPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dog"] = "a dog barking",
        ["Bark"] = "a dog barking",
        ["Bow-wow"] = "a dog barking",
        ["Yip"] = "a dog barking",
        ["Growling"] = "growling",
        ["Cat"] = "a cat",
        ["Meow"] = "a cat meowing",
        ["Purr"] = "purring",
        ["Music"] = "music",
        ["Singing"] = "singing",
        ["Whistling"] = "whistling",
        ["Laughter"] = "laughter",
        ["Giggle"] = "giggling",
        ["Crying, sobbing"] = "crying",
        ["Baby cry, infant cry"] = "a baby crying",
        ["Door"] = "a door",
        ["Knock"] = "knocking",
        ["Doorbell"] = "the doorbell",
        ["Slam"] = "a door slamming",
        ["Footsteps"] = "footsteps",
        ["Walk, footsteps"] = "footsteps",
        ["Clapping"] = "clapping",
        ["Applause"] = "applause",
        ["Telephone"] = "a phone",
        ["Ringtone"] = "a phone ringing",
        ["Telephone bell ringing"] = "a phone ringing",
        ["Alarm"] = "an alarm",
        ["Smoke detector, smoke alarm"] = "a smoke alarm",
        ["Siren"] = "a siren",
        ["Television"] = "the TV",
        ["Radio"] = "the radio",
        ["Typing"] = "typing",
        ["Computer keyboard"] = "typing",
        ["Vacuum cleaner"] = "a vacuum cleaner",
        ["Water"] = "running water",
        ["Water tap, faucet"] = "a running tap",
        ["Dishes, pots, and pans"] = "dishes clattering",
        ["Cutlery, silverware"] = "cutlery",
        ["Microwave oven"] = "the microwave",
        ["Vehicle"] = "traffic",
        ["Car"] = "a car",
        ["Bird"] = "birds",
        ["Rain"] = "rain",
        ["Thunder"] = "thunder",
    };

    internal static string SoundPhrase(string label) => SoundPhrases.TryGetValue(label.Trim(), out var phrase) ? phrase : label.Trim().ToLowerInvariant();

    internal static string Opener(int beat) => (beat % 3) switch { 1 => "Later, at", 2 => "Around", _ => "Then at" };

    internal static string From(FrameEdge edge) => edge switch
    {
        FrameEdge.Left => " from the left",
        FrameEdge.Right => " from the right",
        FrameEdge.Top => " from the far side",
        FrameEdge.Bottom => " from the near side",
        _ => string.Empty
    };

    internal static string To(FrameEdge edge) => edge switch
    {
        FrameEdge.Left => " to the left",
        FrameEdge.Right => " to the right",
        FrameEdge.Top => " by the far side",
        FrameEdge.Bottom => " by the near side",
        _ => string.Empty
    };

    internal static string Article(string noun) => $"{("aeiou".Contains(char.ToLowerInvariant(noun[0]), StringComparison.Ordinal) ? "an" : "a")} {noun}";

    internal static string Plural(string noun) => noun.ToLowerInvariant() switch
    {
        "person" => "people",
        "sheep" => "sheep",
        _ when noun.EndsWith('s') => noun,
        _ => $"{noun}s"
    };

    internal static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}"
    };

    internal static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    internal static string Sentence(string caption)
    {
        var text = Capital(caption.Trim());
        return text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') ? text : text + ".";
    }

    private static readonly HashSet<string> FillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "mmm", "mhm", "uh", "um", "umm", "hmm", "hm", "ah", "oh", "eh", "er", "yeah", "yep", "ok", "okay",
        "the", "and", "you", "bye"
    };

    private static readonly string[] WhisperHallucinations =
    [
        "subtitles by", "thank you for watching", "thanks for watching", "please subscribe", "subscribe",
        "amara.org", "[music]", "(music)", "(applause)", "[applause]", "[laughter]", "(laughter)",
        "[silence]", "(silence)", "[blank_audio]", "transcribed by"
    ];

    /// <summary>Skips 1-word fillers, repeated-word loops, and common Whisper silence hallucinations.</summary>
    internal static bool IsFillerSpeech(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (WhisperHallucinations.Any(h => trimmed.Contains(h, StringComparison.OrdinalIgnoreCase))) return true;
        var letters = new string([.. trimmed.Where(c => char.IsLetter(c) || char.IsWhiteSpace(c))]).Trim();
        if (letters.Length < 4) return true;
        var words = letters.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 1 && FillerWords.Contains(words[0])) return true;
        if (words.Length >= 2 && words.All(w => w.Equals(words[0], StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    /// <summary>True when two captions share at least 65% of their content words (3+ letters).</summary>
    internal static bool AreNearDuplicateCaptions(string a, string b)
    {
        var setA = ContentWords(a);
        var setB = ContentWords(b);
        if (setA.Count == 0 || setB.Count == 0)
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        var overlap = setA.Count(setB.Contains);
        var union = setA.Count + setB.Count - overlap;
        return union > 0 && (double)overlap / union >= 0.65;
    }

    private static HashSet<string> ContentWords(string text)
    {
        var cleaned = new string([.. text.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')]);
        return [.. cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3)];
    }

    /// <summary>
    /// Builds a unified ID → display name dictionary from clothing-based <see cref="Regular"/> records
    /// and face-matched <see cref="PersonProfile"/> records, collapsing anonymous "Person N" regulars
    /// to a named profile when unambiguous.
    /// </summary>
    internal static Dictionary<string, string> MergePersonNames(
        IEnumerable<Regular> regulars,
        IEnumerable<PersonProfile>? profiles = null)
    {
        var names = regulars.DistinctBy(r => r.Id).ToDictionary(r => r.Id, r => r.DisplayName, StringComparer.Ordinal);
        if (profiles is null) return names;

        var namedProfiles = profiles
            .Where(p => !string.IsNullOrWhiteSpace(p.CustomName))
            .ToList();
        foreach (var profile in namedProfiles)
            names[profile.Id] = profile.CustomName!.Trim();

        if (namedProfiles.Count == 1)
        {
            var realName = namedProfiles[0].CustomName!.Trim();
            foreach (var key in names.Keys.ToList())
            {
                if (IsAnonymousPerson(names[key]))
                    names[key] = realName;
            }
        }

        return names;
    }

    private static bool IsAnonymousPerson(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var span = name.AsSpan().Trim();
        if (!span.StartsWith("Person ", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = span[7..].TrimStart('#');
        return rest.Length > 0 && rest.ToArray().All(char.IsDigit);
    }
}
