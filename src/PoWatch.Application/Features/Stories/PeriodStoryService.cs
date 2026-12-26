using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
/// The story of a whole week (Monday to Sunday) or calendar month: each day told first — by its
/// sessions' stories where they were written, else from the day's scene events — then the days told
/// together as one story. Nothing is stored; the chat client's response cache answers an unchanged
/// period again for free.
/// </summary>
public sealed class PeriodStoryService(
    SessionService sessions,
    IStoryStore stories,
    ISensingLog sensingLog,
    IRegularStore regulars,
    IPersonProfileStore people,
    IEnumerable<IChatClient> chatClients,
    ILogger<PeriodStoryService> logger)
{
    private static readonly TimeSpan AiTimeout = TimeSpan.FromSeconds(45);

    /// <summary>A day's part of the prompt is cut here, so a month stays a reasonable prompt.</summary>
    private const int MaxDayText = 700;

    public async Task<PeriodStoryDto> TellAsync(string userId, bool month, DateOnly anyDay, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var from = month ? new DateOnly(anyDay.Year, anyDay.Month, 1) : LocalDay.WeekStart(anyDay);
        var to = month ? from.AddMonths(1).AddDays(-1) : from.AddDays(6);

        var names = NarrationWords.MergePersonNames(
            await regulars.ListAsync(userId, cancellationToken),
            await people.ListAsync(userId, cancellationToken));
        var inPeriod = await sessions.ListBetweenAsync(userId, LocalDay.Window(from, zone).StartUtc, LocalDay.Window(to, zone).EndUtc, cancellationToken);
        var closed = inPeriod.Where(s => !s.IsRunning).ToList();
        var storyResults = await Task.WhenAll(closed.Select(async s => (Session: s, Story: await stories.GetStoryAsync(userId, s.Id, cancellationToken))));
        var told = new Dictionary<DateOnly, List<string>>();
        foreach (var (session, story) in storyResults)
        {
            if (story is null || story.Text == TemplateRecap.NothingObserved) continue;
            var day = LocalDay.Of(session.StartedUtc, zone);
            if (day < from || day > to) continue;
            (told.TryGetValue(day, out var list) ? list : told[day] = []).Add(story.Text);
        }

        var missingDays = new List<DateOnly>();
        for (var day = from; day <= to; day = day.AddDays(1))
            if (!told.ContainsKey(day)) missingDays.Add(day);
        var eventResults = await Task.WhenAll(missingDays.Select(async d => (Day: d, Events: await sensingLog.GetEventsAsync(userId, d, cancellationToken))));
        var eventsByDay = eventResults.ToDictionary(x => x.Day, x => x.Events);

        var days = new List<DayStoryDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var text = told.TryGetValue(day, out var list)
                ? string.Join(' ', list)
                : SceneNarrator.Tell(eventsByDay[day], zone, names);
            if (!string.IsNullOrWhiteSpace(text)) days.Add(new DayStoryDto { Date = day, Text = text.Replace("\n\n", " ", StringComparison.Ordinal) });
        }

        var (storyText, source) = days.Count == 0
            ? ($"Nothing was observed this {(month ? "month" : "week")}.", "template")
            : await CompileAsync(month, days, cancellationToken);
        return new PeriodStoryDto
        {
            Kind = month ? "month" : "week",
            From = from,
            To = to,
            Story = storyText,
            Source = source,
            Days = [.. days.OrderByDescending(d => d.Date)]
        };
    }

    private async Task<(string Text, string Source)> CompileAsync(bool month, List<DayStoryDto> days, CancellationToken cancellationToken)
    {
        // Without a model: each day's opening, in order.
        var template = string.Join("\n\n", days.Select(d => $"{Label(d.Date)}: {Opening(d.Text)}"));
        // One day is its own story, whole; several without a model are each day's opening.
        if (days.Count == 1) return (days[0].Text, "template");
        if (!chatClients.Any()) return (template, "template");

        var facts = RecapPrompt.StoryUser(days.Select(d => (Label(d.Date), Cut(d.Text))));
        try
        {
            var (chat, text) = await chatClients.FirstAnswerAsync(month ? "month story" : "week story", AiTimeout, async (model, ct) =>
            {
                var response = await model.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, RecapPrompt.PeriodSystem(month ? "month" : "week")), new ChatMessage(ChatRole.User, facts)],
                    new ChatOptions { Temperature = 0.5f, MaxOutputTokens = 900 },
                    ct);
                return (model, response.Text?.Trim());
            }, logger, cancellationToken);

            if (string.IsNullOrWhiteSpace(text)) return (template, "template");
            if (!RecapPrompt.KeepsToFacts(text, facts))
            {
                var unexpected = RecapPrompt.UnexpectedNumbers(text, facts);
                logger.LogWarning("AI period story introduced unexpected numbers ({Numbers}); attempting one guided repair.", string.Join(", ", unexpected));
                var repaired = await TryRepairAsync(chat, RecapPrompt.PeriodSystem(month ? "month" : "week"), text, unexpected, facts, cancellationToken);
                if (repaired is null) return (template, "template");
                text = repaired;
            }
            return (text, chat.GetService<ChatClientMetadata>()?.ProviderName ?? "ai");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AI period story failed on every model; telling each day's opening instead.");
            return (template, "template");
        }
    }

    /// <summary>Spoken audio briefing for a week or month story, cached in user media storage.</summary>
    public async Task<BriefingDto> BriefingAsync(
        string userId,
        bool month,
        DateOnly anyDay,
        TimeZoneInfo zone,
        string style,
        string length,
        ISpeechSynthesizer speech,
        IUserMediaStore media,
        CancellationToken cancellationToken)
    {
        var story = await TellAsync(userId, month, anyDay, zone, cancellationToken);
        var title = month
            ? story.From.ToString("MMMM yyyy", CultureInfo.InvariantCulture)
            : $"the week of {story.From.ToString("ddd d MMM", CultureInfo.InvariantCulture)}";
        var fakeRecap = new RecapDto { Title = title, Summary = story.Story };
        var text = TemplateRecap.SpokenBriefing(fakeRecap, story.Story, length);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{RecapStyles.Normalize(style)}|{RecapLengths.Normalize(length)}|{text}")))[..16];
        var name = string.Create(CultureInfo.InvariantCulture, $"period-{(month ? "month" : "week")}-{anyDay:yyyyMMdd}-{hash}.mp3");
        var audio = await media.GetAsync(userId, name, cancellationToken);
        if (audio is null && (audio = await speech.SpeakAsync(text, cancellationToken, style)) is not null)
            await media.SaveAsync(userId, name, audio, cancellationToken);
        return new BriefingDto(text, audio is null ? null : $"data:audio/mpeg;base64,{Convert.ToBase64String(audio)}");
    }

    private async Task<string?> TryRepairAsync(IChatClient model, string systemPrompt, string draft, IReadOnlyList<double> unexpected, string facts, CancellationToken ct)
    {
        try
        {
            var response = await model.GetResponseAsync(
                [new ChatMessage(ChatRole.System, systemPrompt), new ChatMessage(ChatRole.User, RecapPrompt.RepairPrompt(draft, unexpected, facts))],
                new ChatOptions { Temperature = 0.2f, MaxOutputTokens = 900 },
                ct);
            var fixedText = response.Text?.Trim();
            return !string.IsNullOrWhiteSpace(fixedText) && RecapPrompt.KeepsToFacts(fixedText, facts) ? fixedText : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Period story self-repair failed; falling back to template.");
            return null;
        }
    }

    private static string Label(DateOnly day) => day.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    /// <summary>The first two sentences: enough to say how a day began.</summary>
    private static string Opening(string text)
    {
        var end = -1;
        for (var i = 0; i < 2; i++)
        {
            var next = text.IndexOf(". ", end + 1, StringComparison.Ordinal);
            if (next < 0) return text;
            end = next + 1;
        }
        return text[..end];
    }

    private static string Cut(string text) => text.Length <= MaxDayText ? text : text[..MaxDayText] + "…";
}
