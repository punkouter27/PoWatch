using Microsoft.Extensions.Time.Testing;
using PoWatch.Application.Features.Regulars;
using PoWatch.Shared.Models;

namespace PoWatch.Unit;

/// <summary>A person's daily history: trends, their own usual, presence, activity, company, and duplicates.</summary>
public sealed class PersonHistoryTests
{
    private const string User = "u1";
    private const string Thumb = "data:image/jpeg;base64,AAAA";
    private static readonly List<float> Ann = [1f, 0f, 0f, 0f];

    // 0.30 from Ann: past the 0.25 match distance (a new card) but within the 0.45 duplicate suggestion.
    private static readonly List<float> AnnInOtherLight = [0.7f, 0.714f, 0f, 0f];
    private static readonly List<float> Bob = [0f, 0f, 1f, 0f];

    private static readonly DateTimeOffset Start = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero); // a Monday

    [Fact]
    public async Task A_persons_days_give_trends_presence_activity_and_a_day_off_their_usual()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Start);
        var (store, days) = (new MemoryPersonStore(), new MemoryPersonDayStore());
        var profiles = new PersonProfileService(store, days, time);
        string? id = null;

        for (var day = 0; day < 5; day++)
        {
            time.SetUtcNow(Start.AddDays(day));
            var session = Guid.NewGuid();
            for (var reading = 0; reading < 5; reading++)
            {
                var result = await profiles.ObserveAsync(User, Reading(Ann, session, smile: day == 4 ? 90 : 40, activity: "Walking", talking: reading < 2), ct);
                id = result.Person.Id;
                time.Advance(TimeSpan.FromSeconds(15));
            }
        }

        var history = await new PersonHistoryService(store, days, time).HistoryAsync(User, id!, 30, TimeZoneInfo.Utc, ct);

        Assert.NotNull(history);
        Assert.Equal(5, history.Days.Count);
        Assert.All(history.Days, d => Assert.Equal(1.2, d.PresentMinutes, 1)); // 15 s, then four 15 s gaps
        Assert.Equal(90, history.Days[^1].Smile);
        var insight = Assert.Single(history.Insights);
        Assert.Equal("smile", insight.Metric);
        Assert.Equal(1, insight.Direction);
        Assert.Equal(40, insight.Usual);

        Assert.Equal(5, history.Presence.DaysSeen);
        Assert.Equal(5, history.Presence.CurrentStreakDays);
        Assert.Equal(9, history.Presence.BusiestHour);
        Assert.Equal(1.25, history.Presence.HourByWeekday[(int)DayOfWeek.Monday][9], 2);
        Assert.False(history.Presence.Overdue);

        Assert.Equal(["Walking", "Talking"], history.Activities.Select(a => a.Label));
        Assert.Equal(1, history.Activities[0].Share);
        Assert.Equal(0.4, history.Activities[1].Share, 2);
    }

    [Fact]
    public async Task People_in_view_together_are_company_and_never_offered_as_duplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Start);
        var (store, days) = (new MemoryPersonStore(), new MemoryPersonDayStore());
        var profiles = new PersonProfileService(store, days, time);
        var history = new PersonHistoryService(store, days, time);

        var ann = (await profiles.ObserveAsync(User, Reading(Ann, Guid.NewGuid(), smile: 30), ct)).Person;
        time.Advance(TimeSpan.FromMinutes(5));
        var lookalike = (await profiles.ObserveAsync(User, Reading(AnnInOtherLight, Guid.NewGuid(), smile: 30), ct)).Person;
        Assert.NotEqual(ann.Id, lookalike.Id);

        var suggestion = Assert.Single(await history.SuggestionsAsync(User, ct));
        Assert.Equal(0.7, suggestion.Similarity, 1);

        // Then both are in the same frame: two people, not one, and each other's company.
        var together = Guid.NewGuid();
        time.Advance(TimeSpan.FromMinutes(5));
        await profiles.ObserveAsync(User, Reading(Ann, together, smile: 80), ct);
        time.Advance(TimeSpan.FromSeconds(5));
        await profiles.ObserveAsync(User, Reading(AnnInOtherLight, together, smile: 50), ct);
        time.Advance(TimeSpan.FromSeconds(10));
        await profiles.ObserveAsync(User, Reading(Ann, together, smile: 80), ct);

        Assert.Empty(await history.SuggestionsAsync(User, ct));
        var annHistory = await history.HistoryAsync(User, ann.Id, 7, TimeZoneInfo.Utc, ct);
        var companion = Assert.Single(annHistory!.Companions);
        Assert.Equal(lookalike.Id, companion.PersonId);
        Assert.Equal(80, companion.SmileTogether);
        Assert.Equal(63, annHistory.SmileOverall); // (30 + 80 + 80) / 3
    }

    [Fact]
    public async Task Merging_folds_the_days_together_and_deleting_a_person_removes_their_days()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Start);
        var (store, days) = (new MemoryPersonStore(), new MemoryPersonDayStore());
        var profiles = new PersonProfileService(store, days, time);

        var ann = (await profiles.ObserveAsync(User, Reading(Ann, Guid.NewGuid(), smile: 20), ct)).Person;
        var bob = (await profiles.ObserveAsync(User, Reading(Bob, Guid.NewGuid(), smile: 60), ct)).Person;
        await profiles.MergeAsync(User, bob.Id, ann.Id, ct);

        var day = Assert.Single(days.All);
        Assert.Equal(ann.Id, day.PersonId);
        Assert.Equal(30, day.PresentSeconds);
        Assert.Equal(2, day.SessionIds.Count);
        Assert.Equal(80, day.Stats.SmileSum);

        await profiles.DeleteAsync(User, ann.Id, ct);
        Assert.Empty(days.All);
    }

    private static ObservePersonRequestDto Reading(List<float> descriptor, Guid session, double smile, string? activity = null, bool talking = false) => new()
    {
        SessionId = session,
        TimeZoneId = "UTC",
        Descriptor = descriptor,
        ThumbnailDataUrl = Thumb,
        SmileScore = smile,
        Activity = activity,
        IsTalking = talking
    };
}
