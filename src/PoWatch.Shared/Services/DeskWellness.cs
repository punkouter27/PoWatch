using System.Globalization;
using PoWatch.Shared.Models;

namespace PoWatch.Shared.Services;

/// <summary>
/// Shared plain-English ergonomics, workspace lighting comfort, alertness/energy scoring, FACS
/// translation, and keyframe deduplication helpers used across Live and Journal.
/// All metrics are strictly mechanical/environmental telemetry — never medical diagnoses (ADR 0004).
/// </summary>
public static class DeskWellness
{
    /// <summary>Static furniture and everyday desk clutter suppressed from "First X" highlights and default noise.</summary>
    public static readonly HashSet<string> TrivialObjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "chair", "couch", "sofa", "bed", "dining table", "table", "desk",
        "bottle", "cup", "mug", "bowl", "wine glass",
        "tv", "monitor", "laptop", "keyboard", "mouse", "remote", "cell phone",
        "book", "clock", "vase", "potted plant", "sink", "refrigerator", "oven", "microwave", "toaster",
        "backpack", "handbag", "suitcase", "pillow", "curtain", "lamp",
    };

    /// <summary>Background mechanical audio labels hidden from the default Live feed unless expanded.</summary>
    public static readonly HashSet<string> BackgroundNoiseSounds = new(StringComparer.OrdinalIgnoreCase)
    {
        "squeak", "creak", "hum", "humming", "buzz", "static", "white noise",
        "air conditioning", "fan", "mechanical fan", "tick", "tick-tock", "tap", "click",
        "rustle", "rustling", "typing", "computer keyboard", "mouse", "chair",
    };

    public static bool IsTrivialObject(string? label) =>
        !string.IsNullOrWhiteSpace(label) && TrivialObjects.Contains(label.Trim());

    public static bool IsBackgroundNoise(string? label) =>
        !string.IsNullOrWhiteSpace(label) && BackgroundNoiseSounds.Contains(label.Trim());

    /// <summary>Translates raw FACS Action Unit strings (e.g. "AU1+2 Brow raise", "AU4 Brow furrow") into plain English.</summary>
    public static List<string> HumanizeActionUnits(IEnumerable<string>? actionUnits, int max = 4)
    {
        if (actionUnits is null) return [];
        var result = new List<string>();
        foreach (var raw in actionUnits)
        {
            var friendly = HumanizeActionUnit(raw);
            if (!string.IsNullOrEmpty(friendly) && !result.Contains(friendly, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(friendly);
                if (result.Count >= max) break;
            }
        }
        return result;
    }

    public static string HumanizeActionUnit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.Contains("AU1+2", StringComparison.OrdinalIgnoreCase) || s.Contains("Brow raise", StringComparison.OrdinalIgnoreCase))
            return "attentive";
        if (s.Contains("AU4", StringComparison.OrdinalIgnoreCase) || s.Contains("Brow furrow", StringComparison.OrdinalIgnoreCase) || s.Contains("Brow lower", StringComparison.OrdinalIgnoreCase))
            return "concentrating";
        if (s.Contains("AU6+12", StringComparison.OrdinalIgnoreCase) || s.Contains("AU12", StringComparison.OrdinalIgnoreCase) || s.Contains("Smile", StringComparison.OrdinalIgnoreCase) || s.Contains("Lip corner pull", StringComparison.OrdinalIgnoreCase))
            return "smiling";
        if (s.Contains("AU6", StringComparison.OrdinalIgnoreCase) || s.Contains("Cheek rais", StringComparison.OrdinalIgnoreCase))
            return "warm expression";
        if (s.Contains("AU24", StringComparison.OrdinalIgnoreCase) || s.Contains("Lip press", StringComparison.OrdinalIgnoreCase))
            return "focused";
        if (s.Contains("AU25", StringComparison.OrdinalIgnoreCase) || s.Contains("AU26", StringComparison.OrdinalIgnoreCase) || s.Contains("Jaw open", StringComparison.OrdinalIgnoreCase) || s.Contains("Lips part", StringComparison.OrdinalIgnoreCase))
            return "speaking";
        if (s.Contains("AU5", StringComparison.OrdinalIgnoreCase) || s.Contains("Upper lid", StringComparison.OrdinalIgnoreCase))
            return "wide-eyed";
        if (s.Contains("AU7", StringComparison.OrdinalIgnoreCase) || s.Contains("Lid tight", StringComparison.OrdinalIgnoreCase) || s.Contains("Squint", StringComparison.OrdinalIgnoreCase))
            return "squinting";
        if (s.Contains("AU9", StringComparison.OrdinalIgnoreCase) || s.Contains("Nose wrinkl", StringComparison.OrdinalIgnoreCase))
            return "skeptical";
        if (s.Contains("AU14", StringComparison.OrdinalIgnoreCase) || s.Contains("Dimpl", StringComparison.OrdinalIgnoreCase))
            return "slight smile";
        if (s.Contains("AU15", StringComparison.OrdinalIgnoreCase) || s.Contains("Lip corner depress", StringComparison.OrdinalIgnoreCase))
            return "serious";
        if (s.Contains("AU17", StringComparison.OrdinalIgnoreCase) || s.Contains("Chin rais", StringComparison.OrdinalIgnoreCase))
            return "thoughtful";
        if (s.Contains("AU18", StringComparison.OrdinalIgnoreCase) || s.Contains("Pucker", StringComparison.OrdinalIgnoreCase))
            return "pensive";
        if (s.Contains("AU20", StringComparison.OrdinalIgnoreCase) || s.Contains("Lip stretch", StringComparison.OrdinalIgnoreCase))
            return "tense";
        if (s.Contains("AU43", StringComparison.OrdinalIgnoreCase) || s.Contains("AU45", StringComparison.OrdinalIgnoreCase) || s.Contains("Eyes closed", StringComparison.OrdinalIgnoreCase))
            return "resting eyes";
        // Strip leading "AU123 " codes if an unknown AU string appears.
        var space = s.IndexOf(' ');
        if (s.StartsWith("AU", StringComparison.OrdinalIgnoreCase) && space > 2 && space < s.Length - 1)
            return s[(space + 1)..].Trim().ToLowerInvariant();
        return s.ToLowerInvariant();
    }

    /// <summary>Practical lighting comfort summary derived from Kelvin colour temperature, brightness, and local hour.</summary>
    public sealed record LightingComfortInfo(string Pill, string Advice, string Tone);

    public static LightingComfortInfo? LightingComfort(int? kelvin, double? luminance, int localHour)
    {
        if (kelvin is null && luminance is null) return null;

        if (luminance is < 0.16)
        {
            var label = kelvin is { } dk ? $"{dk}K · Dim" : "Dim lighting";
            return new(label, "Low light — add a desk lamp to ease eye strain", "warn");
        }
        if (luminance is > 0.88)
        {
            var label = kelvin is { } bk ? $"{bk}K · Very bright" : "Very bright";
            return new(label, "Strong glare — soften direct light behind screen", "warn");
        }

        if (kelvin is { } k)
        {
            var evening = localHour >= 20 || localHour < 6;
            if (k < 3800)
                return new($"{k}K Warm", evening ? "Easy on eyes for evening" : "Cozy warm tone", "good");
            if (k <= 5500)
                return new($"{k}K Daylight", evening ? "Bright for evening — warmer lamp helps wind down" : "Good for focus", evening ? "warn" : "good");
            return new($"{k}K Cool", evening ? "High blue light for evening — consider warmer light" : "Crisp daytime light", evening ? "warn" : "neutral");
        }

        return new("Balanced light", "Comfortable workspace brightness", "good");
    }

    /// <summary>Blink-rate comfort zone (normal resting blink rate at a desk is ~12–18/min; &lt;10/min flags screen dry-eye strain).</summary>
    public sealed record BlinkZoneInfo(string Label, string Tone, string Tip);

    public static BlinkZoneInfo? BlinkZone(double? blinksPerMin) => blinksPerMin switch
    {
        null => null,
        < 10 => new("Low · dry-eye zone", "warn", "Below 10/min — look 20 ft away for 20s and blink"),
        <= 20 => new("Healthy (12–18)", "good", "Comfortable screen blink cadence"),
        _ => new("Frequent", "neutral", "Higher blink rate — eyes may be tired or dry"),
    };

    /// <summary>
    /// Composite 0–100 Alertness / Energy score combining eyelid closure (PERCLOS), recent yawns,
    /// blink cadence, forward neck bend, posture uprightness, fidget level, and heart-rate steadiness.
    /// Returns null when no face or body readings exist yet.
    /// </summary>
    public static int? ComputeAlertnessScore(
        double? eyesClosedShare,
        int recentYawns,
        double? blinkRatePerMin,
        double? neckAngleDeg,
        double? postureScore,
        double? fidgetIndex,
        double? heartRateBpm)
    {
        var hasSignal = eyesClosedShare.HasValue || recentYawns > 0 || blinkRatePerMin.HasValue
            || neckAngleDeg.HasValue || postureScore.HasValue || fidgetIndex.HasValue || heartRateBpm.HasValue;
        if (!hasSignal) return null;

        double score = 88.0;

        // Heavy eyelids / PERCLOS (0.04 normal; 0.15+ drowsy).
        if (eyesClosedShare is { } perclos)
            score -= Math.Clamp((perclos - 0.04) * 240.0, 0, 36);

        // Recent yawns in the last 15 min.
        if (recentYawns > 0)
            score -= Math.Min(28, recentYawns * 11);

        // Blink rate outside comfortable 10–22/min band.
        if (blinkRatePerMin is { } bpm)
        {
            if (bpm < 8) score -= 8;
            else if (bpm > 26) score -= Math.Min(12, (bpm - 26) * 0.8);
        }

        // Forward neck droop (>20° adds fatigue load).
        if (neckAngleDeg is { } neck && neck > 18)
            score -= Math.Min(14, (neck - 18) * 0.7);

        // Posture uprightness boosts/damps alertness modestly.
        if (postureScore is { } up)
            score += Math.Clamp((up - 75.0) * 0.2, -14, 8);

        // High restlessness/fidgeting trims calm focus energy slightly.
        if (fidgetIndex is { } fi && fi > 65)
            score -= Math.Min(8, (fi - 65) * 0.22);

        // Slight lift for active engaged heart rate (60–90 BPM normal desk band).
        if (heartRateBpm is { } hr)
        {
            if (hr is >= 58 and <= 92) score += 3;
            else if (hr > 105) score -= 5;
        }

        return (int)Math.Clamp(Math.Round(score), 10, 100);
    }

    public static string AlertnessLabel(int score) => score switch
    {
        >= 80 => "Sharp",
        >= 65 => "Steady",
        >= 45 => "Dipping",
        _ => "Low energy",
    };

    /// <summary>Ambient microphone loudness in plain English (Quiet / Normal / Loud), calibrated against room floor when available (#18).</summary>
    public static (string Label, string Tone) NoiseLevel(double soundLevel, double? noiseFloor = null)
    {
        var floor = noiseFloor ?? 0.04;
        var relative = Math.Max(0, soundLevel - (floor * 0.7));
        return relative switch
        {
            < 0.12 => ("Quiet", "good"),
            < 0.34 => ("Normal", "neutral"),
            _ => ("Loud", "warn"),
        };
    }

    /// <summary>
    /// Deduplicates Journal keyframes so near-identical timestamps (e.g. two 10:32 snapshots) and
    /// trivial "First chair" moments are suppressed, returning diverse moments ordered by time or score.
    /// </summary>
    public static List<MomentDto> DeduplicateMoments(IEnumerable<MomentDto> moments, int maxCount = 6, int minGapMinutes = 3)
    {
        var candidates = moments
            .Where(m => !IsTrivialMomentText(m.Text))
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.AtUtc)
            .ToList();

        var kept = new List<MomentDto>(maxCount);
        foreach (var candidate in candidates)
        {
            if (kept.Count >= maxCount) break;
            var tooClose = kept.Any(k => Math.Abs((k.AtUtc - candidate.AtUtc).TotalMinutes) < minGapMinutes);
            var sameText = kept.Any(k => string.Equals(k.Text.Trim(), candidate.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            if (tooClose || sameText) continue;
            kept.Add(candidate);
        }

        // If strict spacing filtered everything out (e.g. a very short 2-minute session), keep at least the single best moment.
        if (kept.Count == 0 && candidates.Count > 0)
            kept.Add(candidates[0]);

        return [.. kept.OrderByDescending(m => m.AtUtc)];
    }

    public static bool IsTrivialMomentText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.StartsWith("First ", StringComparison.OrdinalIgnoreCase) && t.EndsWith(" of the session", StringComparison.OrdinalIgnoreCase))
        {
            var inner = t["First ".Length..^" of the session".Length].Trim();
            if (IsTrivialObject(inner)) return true;
        }
        return false;
    }

    /// <summary>Short readable caption for a keyframe thumbnail.</summary>
    public static string ShortCaption(string? text, int maxLen = 42)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Highlight";
        var cleaned = text.Trim();
        return cleaned.Length <= maxLen ? cleaned : cleaned[..(maxLen - 1)].TrimEnd() + "…";
    }

    /// <summary>Formats a signed percentage-point or relative delta with explicit units.</summary>
    public static string FormatSignedPercent(double deltaPct, string unit) =>
        Math.Abs(deltaPct) < 1
            ? $"On par with {unit}"
            : string.Create(CultureInfo.InvariantCulture, $"{(deltaPct > 0 ? "+" : "−")}{Math.Abs(deltaPct):0}% {unit}");
}
