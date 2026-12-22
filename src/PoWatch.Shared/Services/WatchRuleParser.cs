using System.Globalization;
using System.Text.RegularExpressions;

namespace PoWatch.Shared.Services;

/// <summary>
/// Turns a plain sentence into <see cref="WatchRule"/>s without a model: a thing the detector knows and,
/// optionally, hours of the day. Anything it is not sure of returns null, and the server's model is asked.
/// </summary>
public static partial class WatchRuleParser
{
    private static readonly Dictionary<string, string> Synonyms = new(StringComparer.Ordinal)
    {
        ["people"] = "person",
        ["someone"] = "person",
        ["somebody"] = "person",
        ["anyone"] = "person",
        ["anybody"] = "person",
        ["visitor"] = "person",
        ["visitors"] = "person",
        ["guest"] = "person",
        ["persons"] = "person",
        ["puppy"] = "dog",
        ["puppies"] = "dog",
        ["dogs"] = "dog",
        ["cats"] = "cat",
        ["kitten"] = "cat",
        ["kittens"] = "cat",
        ["kitty"] = "cat",
        ["birds"] = "bird",
        ["cars"] = "car",
        ["bike"] = "bicycle",
        ["bikes"] = "bicycle",
        ["anything"] = WatchRule.Any,
        ["something"] = WatchRule.Any,
        ["phone"] = "cell phone",
        ["sofa"] = "couch",
        ["television"] = "tv",
    };

    // Words a rule cannot express: exceptions, days of the week, counts and lengths of time.
    [GeneratedRegex(@"\b(not|no|except|unless|without|never|weekends?|weekdays?|monday|tuesday|wednesday|thursday|friday|saturday|sunday|tomorrow|today|tonight|longer|shorter|more than|less than|minutes?|hours?|leaves?|leaving|left)\b|n't")]
    private static partial Regex Unsupported();

    private const string Clock = @"(noon|midday|midnight|\d{1,2}(?::\d\d)?(?:\s*[ap]\.?m\.?)?)";

    [GeneratedRegex(@"\b(?:between|from)\s+" + Clock + @"\s+(?:and|to|until|till|-)\s*" + Clock)]
    private static partial Regex Range();

    [GeneratedRegex(@"\b" + Clock + @"\s*(?:-|to)\s*" + Clock)]
    private static partial Regex BareRange();

    [GeneratedRegex(@"\b(?:after|since)\s+" + Clock)]
    private static partial Regex After();

    [GeneratedRegex(@"\b(?:before|until|till)\s+" + Clock)]
    private static partial Regex Before();

    private static readonly (string Pattern, int From, int To)[] Parts =
    [
        (@"\b(?:at night|overnight|during the night|nighttime|night time)\b", 22, 6),
        (@"\b(?:in the |this )?mornings?\b", 5, 12),
        (@"\b(?:in the |this )?afternoons?\b", 12, 17),
        (@"\b(?:in the |this )?evenings?\b", 17, 22),
        (@"\bat lunch(?: ?time)?\b", 12, 14),
        (@"\b(?:any ?time|always|all day|ever)\b", 0, 0),
    ];

    /// <summary>The rules <paramref name="text"/> asks for, or null when it cannot be read with certainty.</summary>
    public static IReadOnlyList<WatchRule>? Parse(string? text)
    {
        var sentence = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (sentence.Length is 0 or > 200 || Unsupported().IsMatch(sentence)) return null;

        (int From, int To)? window = null;
        var range = Range().Match(sentence);
        if (!range.Success) range = BareRange().Match(sentence);
        if (range.Success)
        {
            if ((window = Window(range.Groups[1].Value, range.Groups[2].Value)) is null) return null;
            sentence = sentence.Remove(range.Index, range.Length);
        }
        else if (After().Match(sentence) is { Success: true } after)
        {
            if (Hour(after.Groups[1].Value) is not { } from) return null;
            // 0 to 0 would mean any time; "after midnight" is the small hours.
            window = (from, from == 0 ? 6 : 0);
            sentence = sentence.Remove(after.Index, after.Length);
        }
        else if (Before().Match(sentence) is { Success: true } before)
        {
            // "Before midnight" does not say when to start, so the model is asked.
            if (Hour(before.Groups[1].Value) is not { } to || to == 0) return null;
            window = (0, to);
            sentence = sentence.Remove(before.Index, before.Length);
        }

        foreach (var (pattern, from, to) in Parts)
        {
            var match = Regex.Match(sentence, pattern);
            if (!match.Success) continue;
            // Two different times of day in one sentence is one too many to guess at.
            if (window is not null) return null;
            window = (from, to);
            sentence = sentence.Remove(match.Index, match.Length);
        }

        // Numbers left over are a time or a count this reader did not understand.
        if (sentence.Any(char.IsDigit)) return null;

        var things = Things(sentence);
        if (things.Count is 0 or > 4) return null;
        var (start, end) = window ?? (0, 0);
        return [.. things.Select(thing => new WatchRule(thing, start, end))];
    }

    private static List<string> Things(string sentence)
    {
        var found = new List<string>();
        var rest = sentence;
        // Longest labels first, so "hot dog" is not also a dog.
        foreach (var label in DetectorLabels.Coco.OrderByDescending(l => l.Length))
        {
            var pattern = $@"\b{Regex.Escape(label)}s?\b";
            if (!Regex.IsMatch(rest, pattern)) continue;
            found.Add(label);
            rest = Regex.Replace(rest, pattern, " ");
        }
        foreach (Match word in Regex.Matches(rest, "[a-z]+"))
            if (Synonyms.TryGetValue(word.Value, out var label)) found.Add(label);

        var things = found.Distinct(StringComparer.Ordinal).ToList();
        return things.Contains(WatchRule.Any) ? [WatchRule.Any] : things;
    }

    private static (int From, int To)? Window(string first, string second)
    {
        if (Hour(first) is not { } from || Hour(second) is not { } to) return null;
        var firstSuffix = first.Contains('m', StringComparison.Ordinal);
        var secondPm = second.Contains('p', StringComparison.Ordinal);
        // "6 and 8pm" means both in the evening; "11 and 2pm" starts in the morning.
        if (!firstSuffix && secondPm && from < 12 && from + 12 <= to) from += 12;
        // "9 to 5" is the working day.
        else if (!firstSuffix && !second.Contains('m', StringComparison.Ordinal) && to is > 0 && to < from && from < 12) to += 12;
        return from == to ? null : (from, to);
    }

    private static int? Hour(string clock)
    {
        if (clock is "noon" or "midday") return 12;
        if (clock == "midnight") return 0;
        var digits = new string([.. clock.TakeWhile(char.IsDigit)]);
        if (!int.TryParse(digits, CultureInfo.InvariantCulture, out var hour)) return null;
        var pm = clock.Contains('p', StringComparison.Ordinal);
        var am = clock.Contains('a', StringComparison.Ordinal);
        if (am || pm)
        {
            if (hour is < 1 or > 12) return null;
            hour %= 12;
            if (pm) hour += 12;
        }
        return hour is >= 0 and <= 24 ? hour % 24 : null;
    }
}
