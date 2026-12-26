using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using PoWatch.Application.Contracts;
using PoWatch.Application.Features.Stats;
using PoWatch.Application.Features.Stories;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;
using System.Text.Json;

namespace PoWatch.Application.Features.Recaps;

/// <summary>
/// Writes recaps for a session or a day. The template recap is always built; when an AI chat client
/// is configured it rewrites the headline, summary paragraph and highlights according to the chosen style.
/// </summary>
public sealed class RecapService(
    StatsQueryService stats,
    ISessionRepository sessions,
    ISensingLog sensingLog,
    ISnapshotStore snapshots,
    IPersonProfileStore people,
    IPersonDayStore personDays,
    IEnumerable<IChatClient> chatClients,
    ILogger<RecapService> logger)
{
    private static readonly TimeSpan AiTimeout = TimeSpan.FromSeconds(20);

    public async Task<RecapDto?> ForSessionAsync(string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        if (await sessions.GetAsync(userId, sessionId, cancellationToken) is not { } session) return null;
        var window = await stats.ResolveAsync(userId, StatsRange.Session, session.TimeZoneId, sessionId, cancellationToken);
        if (window is null) return null;

        var start = TimeZoneInfo.ConvertTime(session.StartedUtc, window.Zone);
        var summary = SessionSummaryJson.Parse(session.SummaryJson);
        var facts = await GatherAsync(userId, window,
            $"Session {SessionDto.Tag(sessionId)}",
            $"{start:ddd d MMM, HH:mm} · {TemplateRecap.Duration(session.Duration(DateTimeOffset.UtcNow))}",
            await MomentsAsync(userId, session, cancellationToken),
            cancellationToken, sessionId, daySummary: summary);
        var recap = await WriteAsync(facts, cancellationToken);
        return summary is null ? recap : recap with { SessionSummary = summary };
    }

    /// <summary>A recap of part of a session, [<paramref name="fromUtc"/>, <paramref name="toUtc"/>): one story chapter.</summary>
    public async Task<RecapDto> ForStretchAsync(string userId, Session session, DateTimeOffset fromUtc, DateTimeOffset toUtc, string title, bool useAi, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var zone = session.TimeZone;
        var windowTo = toUtc == session.EndedUtc ? toUtc.AddMinutes(1) : toUtc;
        var window = new StatsWindow(StatsRange.Session,
            RollupBuckets.StartUtc(RollupGrain.Minute, fromUtc, zone),
            RollupBuckets.StartUtc(RollupGrain.Minute, windowTo, zone),
            RollupGrain.Minute, zone);

        var from = TimeZoneInfo.ConvertTime(fromUtc, zone);
        var to = TimeZoneInfo.ConvertTime(toUtc, zone);
        var moments = (await MomentsAsync(userId, session, cancellationToken)).Where(m => m.AtUtc >= fromUtc && m.AtUtc < toUtc).ToList();
        var facts = await GatherAsync(userId, window, title, $"{from:HH:mm}–{to:HH:mm}", moments, cancellationToken, session.Id);
        return useAi ? await WriteAsync(facts, cancellationToken) : TemplateRecap.Build(facts);
    }

    /// <param name="useAi">False returns the template recap without asking the model.</param>
    /// <param name="style">Recap lens: story | coach | concise | nature.</param>
    public async Task<RecapDto?> ForDayAsync(string userId, DateOnly day, string? timeZoneId, CancellationToken cancellationToken, bool useAi = true, string style = RecapStyles.Story)
    {
        var window = await stats.ResolveAsync(userId, StatsRange.Day, timeZoneId, null, cancellationToken, day);
        if (window is null) return null;

        var dayEvents = (await sensingLog.GetEventsAsync(userId, day, cancellationToken))
            .Where(e => e.Kind == SceneEventKind.Notable && e.AtUtc >= window.FromUtc && e.AtUtc < window.ToUtc)
            .OrderByDescending(e => e.Score ?? 0)
            .ThenBy(e => e.AtUtc)
            .Take(12)
            .ToList();
        var moments = await SignMomentsAsync(userId, dayEvents, cancellationToken);
        var space = await stats.SpaceAsync(userId, window, cancellationToken);
        var named = await NamedPeopleOnDayAsync(userId, day, window, cancellationToken);
        var daySummary = await AggregateDaySummaryAsync(userId, window, cancellationToken);

        var facts = await GatherAsync(userId, window,
            day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture),
            $"Daily recap · {window.Zone.Id}",
            moments,
            cancellationToken,
            space: space,
            daySummary: daySummary,
            namedPeople: named,
            style: RecapStyles.Normalize(style));
        var recap = useAi ? await WriteAsync(facts, cancellationToken) : TemplateRecap.Build(facts);
        return daySummary is null ? recap : recap with { SessionSummary = daySummary };
    }

    public async Task<IReadOnlyList<MomentDto>> MomentsAsync(string userId, Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var zone = session.TimeZone;
        var end = session.EndedUtc ?? DateTimeOffset.UtcNow;
        var notable = new List<SceneEvent>();
        for (var day = LocalDay.Of(session.StartedUtc, zone); day <= LocalDay.Of(end, zone); day = day.AddDays(1))
            notable.AddRange((await sensingLog.GetEventsAsync(userId, day, cancellationToken)).Where(e => e.SessionId == session.Id && e.Kind == SceneEventKind.Notable));

        var top = notable.OrderByDescending(e => e.Score ?? 0).ThenBy(e => e.AtUtc).Take(12).ToList();
        return await SignMomentsAsync(userId, top, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> NamedPeopleOnDayAsync(string userId, DateOnly day, StatsWindow window, CancellationToken ct)
    {
        var profiles = await people.ListAsync(userId, ct);
        var named = profiles.Where(p => !string.IsNullOrWhiteSpace(p.CustomName)).ToList();
        if (named.Count == 0) return [];

        var seen = new List<string>();
        foreach (var profile in named)
        {
            var pd = await personDays.GetAsync(userId, profile.Id, day, ct);
            if (pd is not null || (profile.LastSeenUtc >= window.FromUtc && profile.LastSeenUtc < window.ToUtc))
                seen.Add(profile.CustomName!.Trim());
        }
        return seen.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<SessionSummaryDto?> AggregateDaySummaryAsync(string userId, StatsWindow window, CancellationToken ct)
    {
        var list = (await sessions.ListAsync(userId, 100, ct))
            .Where(s => s.StartedUtc < window.ToUtc && (s.EndedUtc ?? DateTimeOffset.UtcNow) >= window.FromUtc)
            .ToList();
        var summaries = list.Select(s => SessionSummaryJson.Parse(s.SummaryJson)).OfType<SessionSummaryDto>().ToList();
        if (summaries.Count == 0) return null;

        var desks = summaries.Select(s => s.Desk).OfType<DeskSummaryDto>().ToList();
        DeskSummaryDto? deskAgg = desks.Count == 0 ? null : new DeskSummaryDto
        {
            PresentSeconds = desks.Sum(d => d.PresentSeconds),
            FocusSeconds = desks.Sum(d => d.FocusSeconds),
            LongestFocusSeconds = desks.Max(d => d.LongestFocusSeconds),
            TooCloseSeconds = desks.Sum(d => d.TooCloseSeconds),
            HeadDownSeconds = desks.Sum(d => d.HeadDownSeconds),
            TalkingSeconds = desks.Sum(d => d.TalkingSeconds),
            OthersTalkingSeconds = desks.Sum(d => d.OthersTalkingSeconds),
            Calls = desks.Sum(d => d.Calls),
            CallSeconds = desks.Sum(d => d.CallSeconds),
        };

        var bodies = summaries.Select(s => s.Bodies).OfType<BodySummaryDto>().ToList();
        var scoredBodies = bodies.Where(b => b.PostureScore is not null && b.ObservedSeconds > 0).ToList();
        static double? Avg(IEnumerable<double?> vals, int digits = 1)
        {
            var list = vals.OfType<double>().ToList();
            return list.Count == 0 ? null : Math.Round(list.Average(), digits);
        }
        BodySummaryDto? bodyAgg = bodies.Count == 0 ? null : new BodySummaryDto
        {
            ObservedSeconds = bodies.Sum(b => b.ObservedSeconds),
            PostureScore = scoredBodies.Count == 0 ? null
                : Math.Round(scoredBodies.Sum(b => b.PostureScore!.Value * b.ObservedSeconds) / scoredBodies.Sum(b => b.ObservedSeconds), 0),
            MeanNeckAngleDeg = Avg(bodies.Select(b => b.MeanNeckAngleDeg)),
            MeanTrunkAngleDeg = Avg(bodies.Select(b => b.MeanTrunkAngleDeg)),
            MeanFidgetIndex = Avg(bodies.Select(b => b.MeanFidgetIndex), 0),
            LongestStillStreakSeconds = bodies.Max(b => b.LongestStillStreakSeconds),
            InterpersonalDistanceMeters = Avg(bodies.Select(b => b.InterpersonalDistanceMeters), 2),
        };

        var faces = summaries.Select(s => s.Faces).OfType<FaceSummaryDto>().ToList();
        var emotions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var gazeShares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var auCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in faces)
        {
            foreach (var (k, v) in f.EmotionShares)
                emotions[k] = emotions.GetValueOrDefault(k) + v;
            foreach (var (k, v) in f.GazeTargetShares)
                gazeShares[k] = gazeShares.GetValueOrDefault(k) + v;
            foreach (var au in f.TopActionUnits)
                auCounts[au] = auCounts.GetValueOrDefault(au) + 1;
        }
        var mergedGaze = gazeShares.Count == 0 ? [] : gazeShares.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value / faces.Count, 1));
        FaceSummaryDto? faceAgg = faces.Count == 0 ? null : new FaceSummaryDto
        {
            MeanAge = faces.Select(f => f.MeanAge).OfType<double>().ToList() is { Count: > 0 } ages ? Math.Round(ages.Average(), 1) : null,
            MeanBeauty = faces.Select(f => f.MeanBeauty).OfType<double>().ToList() is { Count: > 0 } bs ? Math.Round(bs.Average(), 1) : null,
            EmotionShares = emotions.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value / faces.Count, 1)),
            Mood = faces.Select(f => f.Mood?.Mean).OfType<double>().ToList() is { Count: > 0 } moods
                ? new MetricSummaryDto { Mean = Math.Round(moods.Average(), 0) }
                : null,
            DominantGazeTarget = mergedGaze.Count > 0 ? mergedGaze.First().Key : faces.Select(f => f.DominantGazeTarget).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
            GazeTargetShares = mergedGaze,
            LongestFocusStreakSec = faces.Select(f => f.LongestFocusStreakSec).OfType<double>().DefaultIfEmpty().Max() is var lf && lf > 0 ? Math.Round(lf, 1) : null,
            TotalGlancesAway = faces.Sum(f => f.TotalGlancesAway),
            MutualGazeShare = Avg(faces.Select(f => f.MutualGazeShare), 2),
            TopActionUnits = [.. auCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(5).Select(kv => kv.Key)],
            ExpressionTransitions = faces.Sum(f => f.ExpressionTransitions),
            MeanExpressionVelocity = Avg(faces.Select(f => f.MeanExpressionVelocity)),
        };

        var scenes = summaries.Select(s => s.Scene).OfType<SceneSummaryDto>().ToList();
        SceneSummaryDto? sceneAgg = null;
        if (scenes.Count > 0)
        {
            var interactions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var speakerShares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var sc in scenes)
            {
                foreach (var (k, v) in sc.InteractionSeconds)
                    interactions[k] = interactions.GetValueOrDefault(k) + v;
                foreach (var (k, v) in sc.SpeakerWordShares)
                    speakerShares[k] = speakerShares.GetValueOrDefault(k) + v;
            }
            var avgKelvin = scenes.Select(s => s.MeanColorTempKelvin).OfType<int>().ToList() is { Count: > 0 } ks
                ? (int)Math.Round(ks.Average())
                : (int?)null;
            sceneAgg = new SceneSummaryDto
            {
                VisibleTextOcr = [.. scenes.SelectMany(s => s.VisibleTextOcr).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)],
                SceneRegions = [.. scenes.SelectMany(s => s.SceneRegions).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)],
                InteractionSeconds = interactions.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 1)),
                ConversationTurns = scenes.Sum(s => s.ConversationTurns),
                TurnSwitches = scenes.Sum(s => s.TurnSwitches),
                SpeakerWordShares = speakerShares.Count == 0 ? [] : speakerShares.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value / scenes.Count, 1)),
                MeanWordsPerMin = Avg(scenes.Select(s => s.MeanWordsPerMin), 0),
                MeanPitchHz = Avg(scenes.Select(s => s.MeanPitchHz), 0),
                ConcurrentSounds = [.. scenes.SelectMany(s => s.ConcurrentSounds).Distinct(StringComparer.OrdinalIgnoreCase).Take(15)],
                MeanColorTempKelvin = avgKelvin,
                LightingTone = avgKelvin is { } kelvin ? (kelvin < 3800 ? "Warm" : kelvin > 5600 ? "Cool" : "Neutral") : scenes.Select(s => s.LightingTone).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                ApparelColors = [.. scenes.SelectMany(s => s.ApparelColors).Distinct(StringComparer.OrdinalIgnoreCase).Take(8)],
                SpatialRelations = [.. scenes.SelectMany(s => s.SpatialRelations).Distinct(StringComparer.OrdinalIgnoreCase).Take(8)],
            };
        }

        return new SessionSummaryDto { Desk = deskAgg, Bodies = bodyAgg, Faces = faceAgg, Scene = sceneAgg };
    }

    private async Task<IReadOnlyList<MomentDto>> SignMomentsAsync(string userId, IReadOnlyList<SceneEvent> notable, CancellationToken cancellationToken) =>
        await Task.WhenAll(notable.Select(async moment =>
        {
            var url = moment.ImagePath is { } path ? await snapshots.CreateReadUrlAsync(userId, path, cancellationToken) : null;
            return new MomentDto { AtUtc = moment.AtUtc, Text = moment.Text ?? string.Empty, Score = moment.Score ?? 0, ImageUrl = url?.ToString() };
        }));

    private async Task<RecapFacts> GatherAsync(
        string userId,
        StatsWindow window,
        string title,
        string subtitle,
        IReadOnlyList<MomentDto> moments,
        CancellationToken ct,
        Guid? sessionId = null,
        SpaceStatsDto? space = null,
        SessionSummaryDto? daySummary = null,
        IReadOnlyList<string>? namedPeople = null,
        string style = RecapStyles.Story)
    {
        var (presence, objects, environment, patterns, raw) = await stats.RecapBundleAsync(userId, window, window.Range == StatsRange.Day, ct);
        var events = raw?.Events.Where(e => sessionId is null || e.SessionId == sessionId).ToList();
        var ticks = raw?.Ticks.Where(t => sessionId is null || t.SessionId == sessionId).ToList();
        return new RecapFacts(title, subtitle, window.FromUtc, window.ToUtc, window.Zone, presence, objects, environment, patterns, moments, events, ticks, space, daySummary, namedPeople, style);
    }

    private async Task<RecapDto> WriteAsync(RecapFacts facts, CancellationToken cancellationToken)
    {
        var recap = TemplateRecap.Build(facts);
        if (!chatClients.Any() || facts.Presence.SecondsObserved <= 0) return recap;

        var prompt = RecapPrompt.User(recap);
        var systemPrompt = RecapPrompt.SystemFor(facts.Style);
        try
        {
            var (chat, rewrite) = await chatClients.FirstAnswerAsync("recap", AiTimeout, async (model, ct) =>
            {
                var response = await model.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, systemPrompt), new ChatMessage(ChatRole.User, prompt)],
                    new ChatOptions { Temperature = facts.Style == RecapStyles.Nature ? 0.7f : 0.4f, MaxOutputTokens = 420, ResponseFormat = ChatResponseFormat.ForJsonSchema<RecapRewrite>(AiReplyJson.Default.Options) },
                    ct);
                return (model, string.IsNullOrWhiteSpace(response.Text) ? null : JsonSerializer.Deserialize(response.Text, AiReplyJson.Default.RecapRewrite));
            }, logger, cancellationToken);

            if (rewrite is null || string.IsNullOrWhiteSpace(rewrite.Summary)) return recap;
            var checkText = $"{rewrite.Headline} {rewrite.Summary} {string.Join(' ', rewrite.Highlights)}";
            if (!RecapPrompt.KeepsToFacts(checkText, prompt))
            {
                logger.LogWarning("AI recap used a number that is not in the facts; using the template recap.");
                return recap;
            }

            return RecapPrompt.Rewritten(recap, rewrite, chat.GetService<ChatClientMetadata>()?.ProviderName ?? "ai");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AI recap failed on every model; using the template recap.");
            return recap;
        }
    }
}
