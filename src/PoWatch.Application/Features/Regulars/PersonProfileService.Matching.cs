using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Application.Features.Regulars;

public sealed partial class PersonProfileService
{
    /// <summary>
    /// The person a reading belongs to: the one this face slot already matched this session if still close
    /// (<see cref="PersonProfile.StickyMatchDistance"/>), else the nearest within that person's own threshold,
    /// looser for settled people. People in <paramref name="excludeIds"/> (matched by another face in view)
    /// are skipped: two faces in one frame are two people. Null means someone new.
    /// </summary>
    internal static PersonProfile? Match(IReadOnlyList<PersonProfile> existing, IReadOnlyList<float> unit, string? hintId, IReadOnlyCollection<string>? excludeIds = null)
    {
        if (excludeIds is { Count: > 0 })
            existing = [.. existing.Where(p => !excludeIds.Contains(p.Id))];

        if (!string.IsNullOrEmpty(hintId)
            && existing.FirstOrDefault(p => p.Id == hintId) is { } hinted
            && hinted.DistanceTo(unit) <= PersonProfile.StickyMatchDistance)
            return hinted;

        PersonProfile? best = null;
        var bestMargin = double.MaxValue;
        foreach (var candidate in existing)
        {
            var d = candidate.DistanceTo(unit);
            if (d > candidate.MatchThreshold) continue;
            // Nearest by raw distance; a settled person's looser threshold only lets them in, it never outranks a closer face.
            if (d < bestMargin)
            {
                bestMargin = d;
                best = candidate;
            }
        }
        return best;
    }

    /// <summary>
    /// How many readings the beauty sum holds. Beauty is averaged over the readings that had a beauty score,
    /// not over every face reading (one with only an age would pull the mean down). Profiles saved before
    /// BeautyCount existed fall back to FaceSamples, the closest count they kept.
    /// </summary>
    internal static int BeautyReadings(PersonProfileStats s) => s.BeautyCount > 0 ? s.BeautyCount : s.BeautySum > 0 ? s.FaceSamples : 0;

    private static string? ValidThumbnail(string? dataUrl) =>
        dataUrl is { Length: > 0 and <= 24_576 } && dataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
            ? dataUrl
            : null;

}
