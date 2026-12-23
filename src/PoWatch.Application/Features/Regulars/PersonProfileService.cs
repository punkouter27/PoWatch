using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Application.Features.Regulars;

/// <summary>
/// Matches faces across sessions by DINOv2 descriptor and accumulates per-person face &amp; body
/// appearance statistics in Azure Table Storage, plus a row per person per local day (<see cref="PersonDay"/>)
/// for trends, presence patterns, activities and company.
/// </summary>
public sealed partial class PersonProfileService(IPersonProfileStore store, IPersonDayStore days, TimeProvider time)
{
    /// <summary>Another person read in the same session within this many seconds counts as in view together.</summary>
    internal const double TogetherSeconds = 30;

    public async Task<IReadOnlyList<PersonProfileDto>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var profiles = await store.ListAsync(userId, cancellationToken);
        return [.. profiles.OrderBy(p => p.Number).Select(ToDto)];
    }

    public async Task<ObservePersonResultDto> ObserveAsync(string userId, ObservePersonRequestDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var unit = PersonProfile.Normalize(request.Descriptor);
        var existing = await store.ListAsync(userId, cancellationToken);

        var best = Match(existing, unit, request.PersonId, request.ExcludePersonIds);

        var isNew = best is null;
        var returning = best is not null && best.LastSessionId != Guid.Empty && best.LastSessionId != request.SessionId;

        var thumb = ValidThumbnail(request.ThumbnailDataUrl);
        var selfId = best?.Id;
        var companions = request.SessionId == Guid.Empty
            ? []
            : existing.Where(p => p.Id != selfId && p.LastSessionId == request.SessionId
                && (now - p.LastSeenUtc).TotalSeconds is >= 0 and <= TogetherSeconds).ToList();
        PersonProfile updated;
        if (best is null)
        {
            var nextNum = existing.Count == 0 ? 1 : existing.Max(p => p.Number) + 1;
            updated = new PersonProfile
            {
                Id = $"p-{Guid.NewGuid():N}",
                UserId = userId,
                Number = nextNum,
                ThumbnailDataUrl = thumb,
                Descriptor = unit,
                DescriptorCount = 1,
                Exemplars = [unit],
                SessionsSeen = 1,
                LastSessionId = request.SessionId,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Stats = Fold(new PersonProfileStats(), request)
            };
        }
        else
        {
            updated = best with
            {
                ThumbnailDataUrl = best.ThumbnailDataUrl ?? thumb,
                Descriptor = PersonProfile.Blend(best.Descriptor, best.DescriptorCount, unit),
                DescriptorCount = best.DescriptorCount + 1,
                Exemplars = PersonProfile.AddExemplars(best.Exemplars, [unit]),
                SessionsSeen = returning ? best.SessionsSeen + 1 : Math.Max(1, best.SessionsSeen),
                LastSessionId = request.SessionId != Guid.Empty ? request.SessionId : best.LastSessionId,
                LastSeenUtc = now,
                Stats = Fold(best.Stats, request)
            };
        }
        if (companions.Count > 0)
            updated = updated with { SeenWith = PersonProfile.AddSeenWith(updated.SeenWith, companions.Select(c => c.Id)) };

        // A new person is only saved with a portrait, so no blank card appears; the client sends the
        // portrait again on its next reading until the person has one.
        if (!isNew || (thumb is not null && existing.Count < PersonProfile.MaxProfiles))
        {
            await store.UpsertAsync(updated, cancellationToken);
            await RecordDayAsync(updated, companions, request, now, cancellationToken);
        }

        return new ObservePersonResultDto
        {
            Person = ToDto(updated),
            IsNew = isNew,
            ReturningFromPreviousSession = returning
        };
    }

    /// <summary>
    /// Adds one reading to the person's local day: the time since their last reading this session (or one
    /// sync interval), in its local hour, with the reading's stats, activity and who else was in view.
    /// </summary>
    private async Task RecordDayAsync(PersonProfile person, IReadOnlyList<PersonProfile> companions, ObservePersonRequestDto r, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var zone = LocalDay.FindZone(r.TimeZoneId) ?? TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var day = await days.GetAsync(person.UserId, person.Id, date, cancellationToken)
            ?? new PersonDay { UserId = person.UserId, PersonId = person.Id, Day = date, FirstSeenUtc = now };

        var gap = (now - day.LastSeenUtc).TotalSeconds;
        var step = r.SessionId != Guid.Empty && day.LastSessionId == r.SessionId && gap is > 0 and <= PersonDay.MaxGapSeconds
            ? gap
            : PersonDay.ReadingSeconds;

        var hours = day.HourSeconds.Length == 24 ? (double[])day.HourSeconds.Clone() : new double[24];
        hours[local.Hour] = Math.Min(3600, hours[local.Hour] + step);

        var activity = day.ActivitySeconds;
        if (Enum.TryParse<BodyActivity>(r.Activity, ignoreCase: false, out var body) && Enum.IsDefined(body))
            activity = PersonDay.AddSeconds(activity, body.ToString(), step);
        if (r.IsTalking == true) activity = PersonDay.AddSeconds(activity, "Talking", step);

        var company = day.Company;
        foreach (var other in companions)
        {
            company = PersonDay.SumCompany(company, new Dictionary<string, CompanyTally>(StringComparer.Ordinal)
            {
                [other.Id] = new CompanyTally { Seconds = step, SmileSum = r.SmileScore ?? 0, SmileCount = r.SmileScore is null ? 0 : 1 }
            });
        }

        var sessions = r.SessionId == Guid.Empty || day.SessionIds.Contains(r.SessionId) || day.SessionIds.Count >= PersonDay.MaxSessionIds
            ? day.SessionIds
            : [.. day.SessionIds, r.SessionId];

        await days.UpsertAsync(day with
        {
            PresentSeconds = Math.Min(86_400, day.PresentSeconds + step),
            HourSeconds = hours,
            LastSeenUtc = now,
            LastSessionId = r.SessionId,
            SessionIds = sessions,
            Stats = Fold(day.Stats, r),
            ActivitySeconds = activity,
            Company = company
        }, cancellationToken);
    }

    /// <summary>Folds the source person's days into the target's, day by day, then drops the source's.</summary>
    private async Task MergeDaysAsync(string userId, string sourceId, string targetId, CancellationToken cancellationToken)
    {
        foreach (var src in await days.ListAsync(userId, sourceId, DateOnly.MinValue, cancellationToken))
        {
            var dst = await days.GetAsync(userId, targetId, src.Day, cancellationToken);
            var merged = dst is null ? src with { PersonId = targetId } : CombineDays(dst, src);
            // Time "together" with yourself is not company.
            var company = new Dictionary<string, CompanyTally>(merged.Company, StringComparer.Ordinal);
            company.Remove(sourceId);
            company.Remove(targetId);
            await days.UpsertAsync(merged with { Company = company }, cancellationToken);
        }
        await days.DeletePersonAsync(userId, sourceId, cancellationToken);
    }

    private static PersonDay CombineDays(PersonDay a, PersonDay b) => a with
    {
        PresentSeconds = Math.Min(86_400, a.PresentSeconds + b.PresentSeconds),
        HourSeconds = [.. Enumerable.Range(0, 24).Select(h => Math.Min(3600, a.HourSeconds.ElementAtOrDefault(h) + b.HourSeconds.ElementAtOrDefault(h)))],
        FirstSeenUtc = a.FirstSeenUtc < b.FirstSeenUtc ? a.FirstSeenUtc : b.FirstSeenUtc,
        LastSeenUtc = a.LastSeenUtc > b.LastSeenUtc ? a.LastSeenUtc : b.LastSeenUtc,
        LastSessionId = a.LastSeenUtc > b.LastSeenUtc ? a.LastSessionId : b.LastSessionId,
        SessionIds = [.. a.SessionIds.Union(b.SessionIds).Take(PersonDay.MaxSessionIds)],
        Stats = Combine(a.Stats, b.Stats),
        ActivitySeconds = PersonDay.SumSeconds(a.ActivitySeconds, b.ActivitySeconds),
        Company = PersonDay.SumCompany(a.Company, b.Company)
    };

    private static bool IsValidPersonId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
        }
        return true;
    }

    private static string? ClipTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= 40 ? trimmed : trimmed[..40];
    }

    private static string? ClipHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length != 7 || trimmed[0] != '#') return null;
        for (var i = 1; i < 7; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i])) return null;
        }
        return trimmed.ToUpperInvariant();
    }

    public async Task<PersonProfileDto?> RenameAsync(string userId, string personId, string? name, CancellationToken cancellationToken)
    {
        if (!IsValidPersonId(personId)) return null;
        if (await store.GetAsync(userId, personId, cancellationToken) is not { } profile) return null;
        var cleaned = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (cleaned is { Length: > 40 }) cleaned = cleaned[..40];
        var updated = profile with { CustomName = cleaned };
        await store.UpsertAsync(updated, cancellationToken);
        return ToDto(updated);
    }

    public async Task<PersonProfileDto?> MergeAsync(string userId, string sourceId, string targetId, CancellationToken cancellationToken)
    {
        if (sourceId == targetId || !IsValidPersonId(sourceId) || !IsValidPersonId(targetId)) return null;
        var source = await store.GetAsync(userId, sourceId, cancellationToken);
        var target = await store.GetAsync(userId, targetId, cancellationToken);
        if (source is null || target is null) return null;

        var merged = target with
        {
            CustomName = target.CustomName ?? source.CustomName,
            ThumbnailDataUrl = target.ThumbnailDataUrl ?? source.ThumbnailDataUrl,
            Descriptor = PersonProfile.Blend(target.Descriptor, target.DescriptorCount, source.Descriptor, source.DescriptorCount),
            DescriptorCount = target.DescriptorCount + source.DescriptorCount,
            // The source's looks are ones the matcher missed: keeping them is what stops the next split.
            Exemplars = PersonProfile.AddExemplars(target.Exemplars, [source.Descriptor, .. source.Exemplars]),
            Confirmations = target.Confirmations + source.Confirmations + 1,
            SessionsSeen = target.SessionsSeen + source.SessionsSeen,
            FirstSeenUtc = target.FirstSeenUtc < source.FirstSeenUtc ? target.FirstSeenUtc : source.FirstSeenUtc,
            LastSeenUtc = target.LastSeenUtc > source.LastSeenUtc ? target.LastSeenUtc : source.LastSeenUtc,
            Stats = Combine(target.Stats, source.Stats),
            SeenWith = [.. PersonProfile.AddSeenWith(target.SeenWith, source.SeenWith).Where(id => id != sourceId && id != targetId)]
        };
        await store.UpsertAsync(merged, cancellationToken);
        await MergeDaysAsync(userId, sourceId, targetId, cancellationToken);
        await store.DeleteAsync(userId, sourceId, cancellationToken);
        return ToDto(merged);
    }

    public async Task<bool> DeleteAsync(string userId, string personId, CancellationToken cancellationToken)
    {
        if (!IsValidPersonId(personId)) return false;
        if (await store.GetAsync(userId, personId, cancellationToken) is null) return false;
        await days.DeletePersonAsync(userId, personId, cancellationToken);
        await store.DeleteAsync(userId, personId, cancellationToken);
        return true;
    }

}
