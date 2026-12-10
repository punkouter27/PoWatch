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
public sealed class PersonProfileService(IPersonProfileStore store, IPersonDayStore days, TimeProvider time)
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

    private static PersonProfileStats Combine(PersonProfileStats a, PersonProfileStats b) => new()
    {
        FaceSamples = a.FaceSamples + b.FaceSamples,
        BeautySum = a.BeautySum + b.BeautySum,
        BeautyCount = BeautyReadings(a) + BeautyReadings(b),
        BeautyLow = a.BeautyLow is { } al && b.BeautyLow is { } bl ? Math.Min(al, bl) : a.BeautyLow ?? b.BeautyLow,
        BeautyHigh = a.BeautyHigh is { } ah && b.BeautyHigh is { } bh ? Math.Max(ah, bh) : a.BeautyHigh ?? b.BeautyHigh,
        SymmetrySum = a.SymmetrySum + b.SymmetrySum,
        SymmetryCount = a.SymmetryCount + b.SymmetryCount,
        GoldenSum = a.GoldenSum + b.GoldenSum,
        GoldenCount = a.GoldenCount + b.GoldenCount,
        ThirdsSum = a.ThirdsSum + b.ThirdsSum,
        ThirdsCount = a.ThirdsCount + b.ThirdsCount,
        FifthsSum = a.FifthsSum + b.FifthsSum,
        FifthsCount = a.FifthsCount + b.FifthsCount,
        AgeSum = a.AgeSum + b.AgeSum,
        AgeCount = a.AgeCount + b.AgeCount,
        AgeBand = a.AgeBand ?? b.AgeBand,
        Presentation = a.Presentation ?? b.Presentation,
        FaceShape = a.FaceShape ?? b.FaceShape,
        FaceShapeVotes = PersonProfile.Votes(a.FaceShapeVotes, b.FaceShapeVotes),
        EmotionVotes = PersonProfile.Votes(a.EmotionVotes, b.EmotionVotes),
        AgeBandVotes = PersonProfile.Votes(a.AgeBandVotes, b.AgeBandVotes),
        PresentationVotes = PersonProfile.Votes(a.PresentationVotes, b.PresentationVotes),
        DistanceBandVotes = PersonProfile.Votes(a.DistanceBandVotes, b.DistanceBandVotes),
        AttentionSum = a.AttentionSum + b.AttentionSum,
        AttentionCount = a.AttentionCount + b.AttentionCount,
        SmileSum = a.SmileSum + b.SmileSum,
        SmileCount = a.SmileCount + b.SmileCount,
        ConcentrationSum = a.ConcentrationSum + b.ConcentrationSum,
        ConcentrationCount = a.ConcentrationCount + b.ConcentrationCount,
        BlinkRateSum = a.BlinkRateSum + b.BlinkRateSum,
        BlinkRateCount = a.BlinkRateCount + b.BlinkRateCount,
        FatigueSum = a.FatigueSum + b.FatigueSum,
        FatigueCount = a.FatigueCount + b.FatigueCount,
        TalkingSum = a.TalkingSum + b.TalkingSum,
        TalkingCount = a.TalkingCount + b.TalkingCount,
        DistanceBand = a.DistanceBand ?? b.DistanceBand,
        MoodSum = a.MoodSum + b.MoodSum,
        MoodCount = a.MoodCount + b.MoodCount,
        Emotion = a.Emotion ?? b.Emotion,
        HeartRateSum = a.HeartRateSum + b.HeartRateSum,
        HeartRateCount = a.HeartRateCount + b.HeartRateCount,
        BodySamples = a.BodySamples + b.BodySamples,
        UprightSum = a.UprightSum + b.UprightSum,
        UprightCount = a.UprightCount + b.UprightCount,
        EnergySum = a.EnergySum + b.EnergySum,
        EnergyCount = a.EnergyCount + b.EnergyCount,
        OpenPostureSum = a.OpenPostureSum + b.OpenPostureSum,
        OpenPostureCount = a.OpenPostureCount + b.OpenPostureCount,
        ArmBalanceSum = a.ArmBalanceSum + b.ArmBalanceSum,
        ArmBalanceCount = a.ArmBalanceCount + b.ArmBalanceCount,
        LegBalanceSum = a.LegBalanceSum + b.LegBalanceSum,
        LegBalanceCount = a.LegBalanceCount + b.LegBalanceCount,
        ShoulderTiltSum = a.ShoulderTiltSum + b.ShoulderTiltSum,
        ShoulderTiltCount = a.ShoulderTiltCount + b.ShoulderTiltCount,
        CanthalTiltSum = a.CanthalTiltSum + b.CanthalTiltSum,
        CanthalTiltCount = a.CanthalTiltCount + b.CanthalTiltCount,
        LipRatioSum = a.LipRatioSum + b.LipRatioSum,
        LipRatioCount = a.LipRatioCount + b.LipRatioCount,
        NasalIndexSum = a.NasalIndexSum + b.NasalIndexSum,
        NasalIndexCount = a.NasalIndexCount + b.NasalIndexCount,
        JawTaperSum = a.JawTaperSum + b.JawTaperSum,
        JawTaperCount = a.JawTaperCount + b.JawTaperCount,
        JawAngleSum = a.JawAngleSum + b.JawAngleSum,
        JawAngleCount = a.JawAngleCount + b.JawAngleCount,
        FwhrSum = a.FwhrSum + b.FwhrSum,
        FwhrCount = a.FwhrCount + b.FwhrCount,
        FacialDepthSum = a.FacialDepthSum + b.FacialDepthSum,
        FacialDepthCount = a.FacialDepthCount + b.FacialDepthCount,
        EyeSymmetrySum = a.EyeSymmetrySum + b.EyeSymmetrySum,
        EyeSymmetryCount = a.EyeSymmetryCount + b.EyeSymmetryCount,
        BrowSymmetrySum = a.BrowSymmetrySum + b.BrowSymmetrySum,
        BrowSymmetryCount = a.BrowSymmetryCount + b.BrowSymmetryCount,
        MouthSymmetrySum = a.MouthSymmetrySum + b.MouthSymmetrySum,
        MouthSymmetryCount = a.MouthSymmetryCount + b.MouthSymmetryCount,
        JawSymmetrySum = a.JawSymmetrySum + b.JawSymmetrySum,
        JawSymmetryCount = a.JawSymmetryCount + b.JawSymmetryCount,
        EyewearShareSum = a.EyewearShareSum + b.EyewearShareSum,
        EyewearShareCount = a.EyewearShareCount + b.EyewearShareCount,
        DuchenneSmileSum = a.DuchenneSmileSum + b.DuchenneSmileSum,
        DuchenneSmileCount = a.DuchenneSmileCount + b.DuchenneSmileCount,
        ExpressivenessSum = a.ExpressivenessSum + b.ExpressivenessSum,
        ExpressivenessCount = a.ExpressivenessCount + b.ExpressivenessCount,
        EyeColorHex = a.EyeColorHex ?? b.EyeColorHex,
        HairColorHex = a.HairColorHex ?? b.HairColorHex,
        SkinHex = a.SkinHex ?? b.SkinHex,
        CanthalTiltVotes = PersonProfile.Votes(a.CanthalTiltVotes, b.CanthalTiltVotes),
        EyeSpacingVotes = PersonProfile.Votes(a.EyeSpacingVotes, b.EyeSpacingVotes),
        EyeShapeVotes = PersonProfile.Votes(a.EyeShapeVotes, b.EyeShapeVotes),
        BrowArchVotes = PersonProfile.Votes(a.BrowArchVotes, b.BrowArchVotes),
        LipFullnessVotes = PersonProfile.Votes(a.LipFullnessVotes, b.LipFullnessVotes),
        CupidsBowVotes = PersonProfile.Votes(a.CupidsBowVotes, b.CupidsBowVotes),
        NoseWidthVotes = PersonProfile.Votes(a.NoseWidthVotes, b.NoseWidthVotes),
        NoseBridgeVotes = PersonProfile.Votes(a.NoseBridgeVotes, b.NoseBridgeVotes),
        JawLabelVotes = PersonProfile.Votes(a.JawLabelVotes, b.JawLabelVotes),
        ChinShapeVotes = PersonProfile.Votes(a.ChinShapeVotes, b.ChinShapeVotes),
        CheekboneHeightVotes = PersonProfile.Votes(a.CheekboneHeightVotes, b.CheekboneHeightVotes),
        EyeColorVotes = PersonProfile.Votes(a.EyeColorVotes, b.EyeColorVotes),
        HairColorVotes = PersonProfile.Votes(a.HairColorVotes, b.HairColorVotes),
        HairLengthVotes = PersonProfile.Votes(a.HairLengthVotes, b.HairLengthVotes),
        FringeVotes = PersonProfile.Votes(a.FringeVotes, b.FringeVotes),
        FacialHairVotes = PersonProfile.Votes(a.FacialHairVotes, b.FacialHairVotes),
        EyewearVotes = PersonProfile.Votes(a.EyewearVotes, b.EyewearVotes),
        HeadwearVotes = PersonProfile.Votes(a.HeadwearVotes, b.HeadwearVotes),
        UndertoneVotes = PersonProfile.Votes(a.UndertoneVotes, b.UndertoneVotes),
        PreferredSideVotes = PersonProfile.Votes(a.PreferredSideVotes, b.PreferredSideVotes)
    };

    private static PersonProfileStats Fold(PersonProfileStats s, ObservePersonRequestDto r)
    {
        var hasFace = r.Beauty is not null || r.AgeYears is not null || r.Symmetry is not null || r.Mood is not null;
        var hasBody = r.UprightScore is not null || r.MeanEnergy is not null || r.OpenPostureShare is not null
            || r.ArmBalance is not null || r.LegBalance is not null || r.ShoulderTilt is not null;

        return s with
        {
            FaceSamples = s.FaceSamples + (hasFace ? 1 : 0),
            BeautySum = s.BeautySum + (r.Beauty ?? 0),
            BeautyCount = BeautyReadings(s) + (r.Beauty is not null ? 1 : 0),
            BeautyLow = r.Beauty is { } bl ? (s.BeautyLow is { } curLow ? Math.Min(curLow, bl) : bl) : s.BeautyLow,
            BeautyHigh = r.Beauty is { } bh ? (s.BeautyHigh is { } curHigh ? Math.Max(curHigh, bh) : bh) : s.BeautyHigh,
            SymmetrySum = s.SymmetrySum + (r.Symmetry ?? 0),
            SymmetryCount = s.SymmetryCount + (r.Symmetry is not null ? 1 : 0),
            GoldenSum = s.GoldenSum + (r.Golden ?? 0),
            GoldenCount = s.GoldenCount + (r.Golden is not null ? 1 : 0),
            ThirdsSum = s.ThirdsSum + (r.Thirds ?? 0),
            ThirdsCount = s.ThirdsCount + (r.Thirds is not null ? 1 : 0),
            FifthsSum = s.FifthsSum + (r.Fifths ?? 0),
            FifthsCount = s.FifthsCount + (r.Fifths is not null ? 1 : 0),
            AgeSum = s.AgeSum + (r.AgeYears ?? 0),
            AgeCount = s.AgeCount + (r.AgeYears is not null ? 1 : 0),
            AgeBand = ClipTag(r.AgeBand) ?? s.AgeBand,
            Presentation = ClipTag(r.Presentation) ?? s.Presentation,
            FaceShape = ClipTag(r.FaceShape) ?? s.FaceShape,
            FaceShapeVotes = PersonProfile.Vote(s.FaceShapeVotes, ClipTag(r.FaceShape)),
            EmotionVotes = PersonProfile.Vote(s.EmotionVotes, ClipTag(r.Emotion)),
            AgeBandVotes = PersonProfile.Vote(s.AgeBandVotes, ClipTag(r.AgeBand)),
            PresentationVotes = PersonProfile.Vote(s.PresentationVotes, ClipTag(r.Presentation)),
            DistanceBandVotes = PersonProfile.Vote(s.DistanceBandVotes, ClipTag(r.DistanceBand)),
            AttentionSum = s.AttentionSum + (r.AttentionShare ?? 0),
            AttentionCount = s.AttentionCount + (r.AttentionShare is not null ? 1 : 0),
            SmileSum = s.SmileSum + (r.SmileScore ?? 0),
            SmileCount = s.SmileCount + (r.SmileScore is not null ? 1 : 0),
            ConcentrationSum = s.ConcentrationSum + (r.ConcentrationScore ?? 0),
            ConcentrationCount = s.ConcentrationCount + (r.ConcentrationScore is not null ? 1 : 0),
            BlinkRateSum = s.BlinkRateSum + (r.BlinkRatePerMin ?? 0),
            BlinkRateCount = s.BlinkRateCount + (r.BlinkRatePerMin is not null ? 1 : 0),
            FatigueSum = s.FatigueSum + (r.FatigueShare ?? 0),
            FatigueCount = s.FatigueCount + (r.FatigueShare is not null ? 1 : 0),
            TalkingSum = s.TalkingSum + (r.TalkingShare ?? 0),
            TalkingCount = s.TalkingCount + (r.TalkingShare is not null ? 1 : 0),
            DistanceBand = ClipTag(r.DistanceBand) ?? s.DistanceBand,
            MoodSum = s.MoodSum + (r.Mood ?? 0),
            MoodCount = s.MoodCount + (r.Mood is not null ? 1 : 0),
            Emotion = ClipTag(r.Emotion) ?? s.Emotion,
            HeartRateSum = s.HeartRateSum + (r.HeartRateBpm ?? 0),
            HeartRateCount = s.HeartRateCount + (r.HeartRateBpm is not null ? 1 : 0),
            BodySamples = s.BodySamples + (hasBody ? 1 : 0),
            UprightSum = s.UprightSum + (r.UprightScore ?? 0),
            UprightCount = s.UprightCount + (r.UprightScore is not null ? 1 : 0),
            EnergySum = s.EnergySum + (r.MeanEnergy ?? 0),
            EnergyCount = s.EnergyCount + (r.MeanEnergy is not null ? 1 : 0),
            OpenPostureSum = s.OpenPostureSum + (r.OpenPostureShare ?? 0),
            OpenPostureCount = s.OpenPostureCount + (r.OpenPostureShare is not null ? 1 : 0),
            ArmBalanceSum = s.ArmBalanceSum + (r.ArmBalance ?? 0),
            ArmBalanceCount = s.ArmBalanceCount + (r.ArmBalance is not null ? 1 : 0),
            LegBalanceSum = s.LegBalanceSum + (r.LegBalance ?? 0),
            LegBalanceCount = s.LegBalanceCount + (r.LegBalance is not null ? 1 : 0),
            ShoulderTiltSum = s.ShoulderTiltSum + (r.ShoulderTilt ?? 0),
            ShoulderTiltCount = s.ShoulderTiltCount + (r.ShoulderTilt is not null ? 1 : 0),
            CanthalTiltSum = s.CanthalTiltSum + (r.CanthalTiltDeg ?? 0),
            CanthalTiltCount = s.CanthalTiltCount + (r.CanthalTiltDeg is not null ? 1 : 0),
            LipRatioSum = s.LipRatioSum + (r.LipRatio ?? 0),
            LipRatioCount = s.LipRatioCount + (r.LipRatio is not null ? 1 : 0),
            NasalIndexSum = s.NasalIndexSum + (r.NasalIndex ?? 0),
            NasalIndexCount = s.NasalIndexCount + (r.NasalIndex is not null ? 1 : 0),
            JawTaperSum = s.JawTaperSum + (r.JawTaper ?? 0),
            JawTaperCount = s.JawTaperCount + (r.JawTaper is not null ? 1 : 0),
            JawAngleSum = s.JawAngleSum + (r.JawAngleDeg ?? 0),
            JawAngleCount = s.JawAngleCount + (r.JawAngleDeg is not null ? 1 : 0),
            FwhrSum = s.FwhrSum + (r.Fwhr ?? 0),
            FwhrCount = s.FwhrCount + (r.Fwhr is not null ? 1 : 0),
            FacialDepthSum = s.FacialDepthSum + (r.FacialDepthScore ?? 0),
            FacialDepthCount = s.FacialDepthCount + (r.FacialDepthScore is not null ? 1 : 0),
            EyeSymmetrySum = s.EyeSymmetrySum + (r.EyeSymmetry ?? 0),
            EyeSymmetryCount = s.EyeSymmetryCount + (r.EyeSymmetry is not null ? 1 : 0),
            BrowSymmetrySum = s.BrowSymmetrySum + (r.BrowSymmetry ?? 0),
            BrowSymmetryCount = s.BrowSymmetryCount + (r.BrowSymmetry is not null ? 1 : 0),
            MouthSymmetrySum = s.MouthSymmetrySum + (r.MouthSymmetry ?? 0),
            MouthSymmetryCount = s.MouthSymmetryCount + (r.MouthSymmetry is not null ? 1 : 0),
            JawSymmetrySum = s.JawSymmetrySum + (r.JawSymmetry ?? 0),
            JawSymmetryCount = s.JawSymmetryCount + (r.JawSymmetry is not null ? 1 : 0),
            EyewearShareSum = s.EyewearShareSum + (r.EyewearShare ?? 0),
            EyewearShareCount = s.EyewearShareCount + (r.EyewearShare is not null ? 1 : 0),
            DuchenneSmileSum = s.DuchenneSmileSum + (r.DuchenneSmileShare ?? 0),
            DuchenneSmileCount = s.DuchenneSmileCount + (r.DuchenneSmileShare is not null ? 1 : 0),
            ExpressivenessSum = s.ExpressivenessSum + (r.ExpressivenessScore ?? 0),
            ExpressivenessCount = s.ExpressivenessCount + (r.ExpressivenessScore is not null ? 1 : 0),
            EyeColorHex = ClipHex(r.EyeColorHex) ?? s.EyeColorHex,
            HairColorHex = ClipHex(r.HairColorHex) ?? s.HairColorHex,
            SkinHex = ClipHex(r.SkinHex) ?? s.SkinHex,
            CanthalTiltVotes = PersonProfile.Vote(s.CanthalTiltVotes, ClipTag(r.CanthalTiltLabel)),
            EyeSpacingVotes = PersonProfile.Vote(s.EyeSpacingVotes, ClipTag(r.EyeSpacing)),
            EyeShapeVotes = PersonProfile.Vote(s.EyeShapeVotes, ClipTag(r.EyeShape)),
            BrowArchVotes = PersonProfile.Vote(s.BrowArchVotes, ClipTag(r.BrowArch)),
            LipFullnessVotes = PersonProfile.Vote(s.LipFullnessVotes, ClipTag(r.LipFullness)),
            CupidsBowVotes = PersonProfile.Vote(s.CupidsBowVotes, ClipTag(r.CupidsBow)),
            NoseWidthVotes = PersonProfile.Vote(s.NoseWidthVotes, ClipTag(r.NoseWidth)),
            NoseBridgeVotes = PersonProfile.Vote(s.NoseBridgeVotes, ClipTag(r.NoseBridge)),
            JawLabelVotes = PersonProfile.Vote(s.JawLabelVotes, ClipTag(r.JawLabel)),
            ChinShapeVotes = PersonProfile.Vote(s.ChinShapeVotes, ClipTag(r.ChinShape)),
            CheekboneHeightVotes = PersonProfile.Vote(s.CheekboneHeightVotes, ClipTag(r.CheekboneHeight)),
            EyeColorVotes = PersonProfile.Vote(s.EyeColorVotes, ClipTag(r.EyeColor)),
            HairColorVotes = PersonProfile.Vote(s.HairColorVotes, ClipTag(r.HairColor)),
            HairLengthVotes = PersonProfile.Vote(s.HairLengthVotes, ClipTag(r.HairLength)),
            FringeVotes = PersonProfile.Vote(s.FringeVotes, ClipTag(r.Fringe)),
            FacialHairVotes = PersonProfile.Vote(s.FacialHairVotes, ClipTag(r.FacialHair)),
            EyewearVotes = PersonProfile.Vote(s.EyewearVotes, ClipTag(r.Eyewear)),
            HeadwearVotes = PersonProfile.Vote(s.HeadwearVotes, ClipTag(r.Headwear)),
            UndertoneVotes = PersonProfile.Vote(s.UndertoneVotes, ClipTag(r.Undertone)),
            PreferredSideVotes = PersonProfile.Vote(s.PreferredSideVotes, ClipTag(r.PreferredSide)),
        };
    }

    /// <summary>Mean of whichever of the φ, thirds and fifths means exist, 0–1.</summary>
    private static double? Proportions(PersonProfileStats s)
    {
        var parts = new List<double>(3);
        if (s.GoldenCount > 0) parts.Add(s.GoldenSum / s.GoldenCount);
        if (s.ThirdsCount > 0) parts.Add(s.ThirdsSum / s.ThirdsCount);
        if (s.FifthsCount > 0) parts.Add(s.FifthsSum / s.FifthsCount);
        return parts.Count == 0 ? null : Math.Round(parts.Average(), 3);
    }

    public static PersonProfileDto ToDto(PersonProfile p)
    {
        var s = p.Stats;
        return new PersonProfileDto
        {
            Id = p.Id,
            Number = p.Number,
            CustomName = p.CustomName,
            DisplayName = p.DisplayName,
            ThumbnailDataUrl = p.ThumbnailDataUrl,
            SessionsSeen = p.SessionsSeen,
            FirstSeenUtc = p.FirstSeenUtc,
            LastSeenUtc = p.LastSeenUtc,
            Stats = new PersonAppearanceStatsDto
            {
                BeautyMean = BeautyReadings(s) is > 0 and var n ? Math.Round(s.BeautySum / n, 1) : null,
                BeautyLow = s.BeautyLow is { } bl ? Math.Round(bl, 1) : null,
                BeautyHigh = s.BeautyHigh is { } bh ? Math.Round(bh, 1) : null,
                SymmetryMean = s.SymmetryCount > 0 ? Math.Round(s.SymmetrySum / s.SymmetryCount, 3) : null,
                GoldenMean = s.GoldenCount > 0 ? Math.Round(s.GoldenSum / s.GoldenCount, 3) : null,
                ThirdsMean = s.ThirdsCount > 0 ? Math.Round(s.ThirdsSum / s.ThirdsCount, 3) : null,
                FifthsMean = s.FifthsCount > 0 ? Math.Round(s.FifthsSum / s.FifthsCount, 3) : null,
                AgeMean = s.AgeCount > 0 ? Math.Round(s.AgeSum / s.AgeCount, 1) : null,
                AgeBand = PersonProfile.MostCommon(s.AgeBandVotes, s.AgeBand),
                Presentation = PersonProfile.MostCommon(s.PresentationVotes, s.Presentation),
                FaceShape = PersonProfile.MostCommon(s.FaceShapeVotes, s.FaceShape),
                AttentionShare = s.AttentionCount > 0 ? Math.Round(s.AttentionSum / s.AttentionCount, 2) : null,
                SmileMean = s.SmileCount > 0 ? Math.Round(s.SmileSum / s.SmileCount, 0) : null,
                ConcentrationMean = s.ConcentrationCount > 0 ? Math.Round(s.ConcentrationSum / s.ConcentrationCount, 0) : null,
                BlinkRateMean = s.BlinkRateCount > 0 ? Math.Round(s.BlinkRateSum / s.BlinkRateCount, 1) : null,
                FatigueShare = s.FatigueCount > 0 ? Math.Round(s.FatigueSum / s.FatigueCount, 3) : null,
                TalkingShare = s.TalkingCount > 0 ? Math.Round(s.TalkingSum / s.TalkingCount, 2) : null,
                DistanceBand = PersonProfile.MostCommon(s.DistanceBandVotes, s.DistanceBand),
                MoodMean = s.MoodCount > 0 ? Math.Round(s.MoodSum / s.MoodCount, 0) : null,
                Emotion = PersonProfile.MostCommon(s.EmotionVotes, s.Emotion),
                HeartRateMean = s.HeartRateCount > 0 ? Math.Round(s.HeartRateSum / s.HeartRateCount, 0) : null,
                ProportionsMean = Proportions(s),
                FaceSamples = s.FaceSamples,
                UprightScore = s.UprightCount > 0 ? Math.Round(s.UprightSum / s.UprightCount, 1) : null,
                MeanEnergy = s.EnergyCount > 0 ? Math.Round(s.EnergySum / s.EnergyCount, 3) : null,
                OpenPostureShare = s.OpenPostureCount > 0 ? Math.Round(s.OpenPostureSum / s.OpenPostureCount, 3) : null,
                ArmBalance = s.ArmBalanceCount > 0 ? Math.Round(s.ArmBalanceSum / s.ArmBalanceCount, 3) : null,
                LegBalance = s.LegBalanceCount > 0 ? Math.Round(s.LegBalanceSum / s.LegBalanceCount, 3) : null,
                ShoulderTilt = s.ShoulderTiltCount > 0 ? Math.Round(s.ShoulderTiltSum / s.ShoulderTiltCount, 1) : null,
                BodySamples = s.BodySamples,
                CanthalTiltMean = s.CanthalTiltCount > 0 ? Math.Round(s.CanthalTiltSum / s.CanthalTiltCount, 1) : null,
                CanthalTiltLabel = PersonProfile.MostCommon(s.CanthalTiltVotes, null),
                EyeSpacing = PersonProfile.MostCommon(s.EyeSpacingVotes, null),
                EyeShape = PersonProfile.MostCommon(s.EyeShapeVotes, null),
                BrowArch = PersonProfile.MostCommon(s.BrowArchVotes, null),
                LipRatioMean = s.LipRatioCount > 0 ? Math.Round(s.LipRatioSum / s.LipRatioCount, 2) : null,
                LipFullness = PersonProfile.MostCommon(s.LipFullnessVotes, null),
                CupidsBow = PersonProfile.MostCommon(s.CupidsBowVotes, null),
                NasalIndexMean = s.NasalIndexCount > 0 ? Math.Round(s.NasalIndexSum / s.NasalIndexCount, 2) : null,
                NoseWidth = PersonProfile.MostCommon(s.NoseWidthVotes, null),
                NoseBridge = PersonProfile.MostCommon(s.NoseBridgeVotes, null),
                JawTaperMean = s.JawTaperCount > 0 ? Math.Round(s.JawTaperSum / s.JawTaperCount, 2) : null,
                JawAngleMean = s.JawAngleCount > 0 ? Math.Round(s.JawAngleSum / s.JawAngleCount, 0) : null,
                JawLabel = PersonProfile.MostCommon(s.JawLabelVotes, null),
                ChinShape = PersonProfile.MostCommon(s.ChinShapeVotes, null),
                FwhrMean = s.FwhrCount > 0 ? Math.Round(s.FwhrSum / s.FwhrCount, 2) : null,
                CheekboneHeight = PersonProfile.MostCommon(s.CheekboneHeightVotes, null),
                FacialDepthMean = s.FacialDepthCount > 0 ? Math.Round(s.FacialDepthSum / s.FacialDepthCount, 0) : null,
                EyeSymmetryMean = s.EyeSymmetryCount > 0 ? Math.Round(s.EyeSymmetrySum / s.EyeSymmetryCount, 3) : null,
                BrowSymmetryMean = s.BrowSymmetryCount > 0 ? Math.Round(s.BrowSymmetrySum / s.BrowSymmetryCount, 3) : null,
                MouthSymmetryMean = s.MouthSymmetryCount > 0 ? Math.Round(s.MouthSymmetrySum / s.MouthSymmetryCount, 3) : null,
                JawSymmetryMean = s.JawSymmetryCount > 0 ? Math.Round(s.JawSymmetrySum / s.JawSymmetryCount, 3) : null,
                EyeColor = PersonProfile.MostCommon(s.EyeColorVotes, null),
                EyeColorHex = s.EyeColorHex,
                HairColor = PersonProfile.MostCommon(s.HairColorVotes, null),
                HairColorHex = s.HairColorHex,
                HairLength = PersonProfile.MostCommon(s.HairLengthVotes, null),
                Fringe = PersonProfile.MostCommon(s.FringeVotes, null),
                FacialHair = PersonProfile.MostCommon(s.FacialHairVotes, null),
                Eyewear = PersonProfile.MostCommon(s.EyewearVotes, null),
                EyewearShare = s.EyewearShareCount > 0 ? Math.Round(s.EyewearShareSum / s.EyewearShareCount, 2) : null,
                Headwear = PersonProfile.MostCommon(s.HeadwearVotes, null),
                Undertone = PersonProfile.MostCommon(s.UndertoneVotes, null),
                SkinHex = s.SkinHex,
                DuchenneSmileShare = s.DuchenneSmileCount > 0 ? Math.Round(s.DuchenneSmileSum / s.DuchenneSmileCount, 2) : null,
                ExpressivenessMean = s.ExpressivenessCount > 0 ? Math.Round(s.ExpressivenessSum / s.ExpressivenessCount, 0) : null,
                PreferredSide = PersonProfile.MostCommon(s.PreferredSideVotes, null)
            }
        };
    }
}
