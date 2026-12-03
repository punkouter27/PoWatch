namespace PoWatch.Shared.Services;

/// <summary>"Tell me when a <see cref="Class"/> appears between these local hours." A window may wrap midnight (22 → 6).</summary>
/// <param name="Class">A detector label, or <see cref="Any"/>.</param>
public sealed record WatchRule(string Class, int FromHour, int ToHour)
{
    public const string Any = "*";

    public bool Matches(string label, DateTimeOffset localNow)
    {
        if (Class != Any && !string.Equals(Class, label, StringComparison.OrdinalIgnoreCase)) return false;
        var hour = localNow.Hour;
        return FromHour == ToHour
            || (FromHour < ToHour ? hour >= FromHour && hour < ToHour : hour >= FromHour || hour < ToHour);
    }

    public override string ToString() =>
        $"{(Class == Any ? "anything" : Class)} · {(FromHour == ToHour ? "any time" : $"{FromHour:00}:00–{ToHour:00}:00")}";
}
