using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using PoWatch.Application.Contracts;
using PoWatch.Domain.Models;
using PoWatch.Domain.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;
using PoWatch.Application.Features.Recaps;
using PoWatch.Application.Features.Sessions;

namespace PoWatch.Application.Features.Stories;

/// <summary>
/// A session's story: a recap of every ten minutes (a chapter) kept as the session runs, and once it
/// has ended, the chapters joined into one story. Nothing runs on a timer here; each call writes
/// whatever has fallen due since the last, so a missed call is caught up by the next.
/// </summary>
public sealed class StoryService(
    SessionService sessions,
    RecapService recaps,
    IStoryStore store,
    ISensingLog sensingLog,
    IRegularStore regulars,
    IEnumerable<IChatClient> chatClients,
    TimeProvider time,
    ILogger<StoryService> logger)
{
    private static readonly TimeSpan AiTimeout = TimeSpan.FromSeconds(30);
    private const string Empty = TemplateRecap.NothingObserved;

    /// <summary>The session's story so far, after writing any chapter (and, once it has ended, the story) that is due. Null when the session is not the user's.</summary>
    /// <param name="retell">Write the story again even though one is stored: after the telling changed, or to try a different model.</param>
    public async Task<SessionStoryDto?> UpdateAsync(string userId, Guid sessionId, CancellationToken cancellationToken, bool retell = false)
    {
        if (await sessions.GetAsync(userId, sessionId, cancellationToken) is not { } session) return null;

        var chapters = (await store.ListChaptersAsync(userId, sessionId, cancellationToken)).ToDictionary(c => c.Index);
        var due = StoryChapters.Closed(session.StartedUtc, session.EndedUtc, time.GetUtcNow()).Where(c => !chapters.ContainsKey(c.Index)).ToList();
        foreach (var (index, from, to) in due)
        {
            // Only the newest chapter is worth a model call; a backlog (a tab asleep, a session closed
            // as stale) is written from the template, so one call never waits on dozens of replies.
            var recap = await recaps.ForStretchAsync(userId, session, from, to, $"Chapter {index + 1}", useAi: index == due[^1].Index, cancellationToken);
            var chapter = new StoryChapter(sessionId, index, from, to, recap.Summary, recap.Source);
            await store.UpsertChapterAsync(userId, chapter, cancellationToken);
            chapters[index] = chapter;
        }

        var ordered = chapters.Values.OrderBy(c => c.Index).ToList();
        var story = await store.GetStoryAsync(userId, sessionId, cancellationToken);
        if (!session.IsRunning && (story is null || retell))
        {
            story = await CompileAsync(userId, session, ordered, cancellationToken);
            await store.UpsertStoryAsync(userId, story, cancellationToken);
        }

        return new SessionStoryDto
        {
            SessionId = sessionId,
            Chapters = [.. ordered.Select(c => new StoryChapterDto { Index = c.Index, FromUtc = c.FromUtc, ToUtc = c.ToUtc, Text = c.Text, Source = c.Source })],
            Story = story?.Text,
            Source = story?.Source,
            WrittenUtc = story?.WrittenUtc
        };
    }

    /// <summary>Every line the speech model heard in the session, in order; null when the session is not the user's.</summary>
    public async Task<IReadOnlyList<HeardLineDto>?> TranscriptAsync(string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        if (await sessions.GetAsync(userId, sessionId, cancellationToken) is not { } session) return null;
        var zone = session.TimeZone;
        var end = session.EndedUtc ?? time.GetUtcNow();
        var names = (await regulars.ListAsync(userId, cancellationToken)).ToDictionary(r => r.Id, r => r.DisplayName);
        var lines = new List<HeardLineDto>();
        for (var day = LocalDay.Of(session.StartedUtc, zone); day <= LocalDay.Of(end, zone); day = day.AddDays(1))
        {
            lines.AddRange((await sensingLog.GetEventsAsync(userId, day, cancellationToken))
                .Where(e => e.SessionId == sessionId && e.Kind == SceneEventKind.Speech && !string.IsNullOrWhiteSpace(e.Text))
                .Select(e => new HeardLineDto { AtUtc = e.AtUtc, Text = e.Text!.Trim(), Speaker = e.RegularId is { } id ? names.GetValueOrDefault(id) : null }));
        }
        return [.. lines.OrderBy(l => l.AtUtc)];
    }

    private async Task<SessionStory> CompileAsync(string userId, Session session, IReadOnlyList<StoryChapter> chapters, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        // Quiet chapters add nothing to a story; a session that saw nothing at all says so once.
        var told = chapters.Where(c => c.Text != Empty).Select(c => (When: Span(c, session.TimeZone), c.Text)).ToList();
        if (told.Count == 0) return new SessionStory(session.Id, Empty, "template", now);

        // Each chapter already tells its own times; joined, they read in order.
        var joined = string.Join("\n\n", told.Select(c => c.Text));
        if (told.Count == 1 || !chatClients.Any()) return new SessionStory(session.Id, joined, "template", now);

        // The session's own beats, while its rows are still stored: a timeline to tell a story from,
        // rather than chapters of finished sentences that each restated the room's light as though it
        // had happened in that ten minutes. Rows pruned away falls back to the chapters.
        var plan = await PlanAsync(userId, session, cancellationToken);
        var summary = SessionSummaryJson.Parse(session.SummaryJson);
        var facts = plan is { IsEmpty: false } ? RecapPrompt.StoryUser(StoryBeats.Lines(plan, summary)) : RecapPrompt.StoryUser(told);
        try
        {
            var (chat, text) = await chatClients.FirstAnswerAsync("story", AiTimeout, async (model, ct) =>
            {
                var response = await model.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, RecapPrompt.StorySystem), new ChatMessage(ChatRole.User, facts)],
                    new ChatOptions { Temperature = 0.7f, MaxOutputTokens = 900 },
                    ct);
                return (model, response.Text?.Trim());
            }, logger, cancellationToken);

            if (string.IsNullOrWhiteSpace(text)) return new SessionStory(session.Id, joined, "template", now);
            if (!RecapPrompt.KeepsToFacts(text, facts))
            {
                logger.LogWarning("AI story used a number that is not in the session's beats; joining the chapters instead.");
                return new SessionStory(session.Id, joined, "template", now);
            }
            return new SessionStory(session.Id, text, chat.GetService<ChatClientMetadata>()?.ProviderName ?? "ai", now);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AI story failed on every model; joining the chapters instead.");
            return new SessionStory(session.Id, joined, "template", now);
        }
    }

    /// <summary>The session's own ticks and events, as the beats a story is told from; null when none are stored.</summary>
    private async Task<StoryPlan?> PlanAsync(string userId, Session session, CancellationToken cancellationToken)
    {
        var zone = session.TimeZone;
        var end = session.EndedUtc ?? time.GetUtcNow();
        var events = new List<SceneEvent>();
        var ticks = new List<Tick>();
        for (var day = LocalDay.Of(session.StartedUtc, zone); day <= LocalDay.Of(end, zone); day = day.AddDays(1))
        {
            events.AddRange((await sensingLog.GetEventsAsync(userId, day, cancellationToken)).Where(e => e.SessionId == session.Id));
            ticks.AddRange((await sensingLog.GetTicksAsync(userId, day, cancellationToken)).Where(t => t.SessionId == session.Id));
        }
        if (events.Count == 0) return null;
        var names = (await regulars.ListAsync(userId, cancellationToken)).ToDictionary(r => r.Id, r => r.DisplayName);
        return StoryBeats.Plan(events, ticks, zone, names);
    }

    private static string Span(StoryChapter chapter, TimeZoneInfo zone) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{TimeZoneInfo.ConvertTime(chapter.FromUtc, zone):HH:mm}–{TimeZoneInfo.ConvertTime(chapter.ToUtc, zone):HH:mm}");
}
