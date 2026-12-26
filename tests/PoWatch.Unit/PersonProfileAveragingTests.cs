using PoWatch.Application.Features.Regulars;
using PoWatch.Domain.Models;
using PoWatch.Shared.Models;

namespace PoWatch.Unit;

/// <summary>A person's Beauty and Age on the People page are the mean of every reading saved for them.</summary>
public sealed class PersonProfileAveragingTests
{
    private const string User = "u1";
    private static readonly List<float> Me = [1f, 0f, 0f, 0f];
    private static readonly List<float> Other = [0f, 1f, 0f, 0f];
    private const string Thumb = "data:image/jpeg;base64,AAAA";

    [Fact]
    public async Task Beauty_and_age_are_the_mean_of_every_reading()
    {
        var service = new PersonProfileService(new MemoryPersonStore(), new MemoryPersonDayStore(), TimeProvider.System);
        await service.ObserveAsync(User, Reading(Me, beauty: 40, age: 30), TestContext.Current.CancellationToken);
        await service.ObserveAsync(User, Reading(Me, beauty: 50, age: 40), TestContext.Current.CancellationToken);
        await service.ObserveAsync(User, Reading(Me, beauty: 60, age: 50), TestContext.Current.CancellationToken);

        var person = Assert.Single(await service.ListAsync(User, TestContext.Current.CancellationToken));
        Assert.Equal(50, person.Stats.BeautyMean);
        Assert.Equal(40, person.Stats.AgeMean);
        Assert.Equal(40, person.Stats.BeautyLow);
        Assert.Equal(60, person.Stats.BeautyHigh);
    }

    [Fact]
    public async Task A_reading_without_a_value_does_not_pull_its_mean_down()
    {
        var service = new PersonProfileService(new MemoryPersonStore(), new MemoryPersonDayStore(), TimeProvider.System);
        await service.ObserveAsync(User, new ObservePersonRequestDto
        {
            SessionId = Guid.NewGuid(),
            Descriptor = Me,
            ThumbnailDataUrl = Thumb,
            Beauty = 60,
            AgeYears = 30,
            Mood = 80,
            Emotion = "happy",
            HeartRateBpm = 70,
            Golden = 0.9,
            Thirds = 0.7
        }, TestContext.Current.CancellationToken);
        await service.ObserveAsync(User, new ObservePersonRequestDto
        {
            SessionId = Guid.NewGuid(),
            Descriptor = Me,
            AgeYears = 50,
            Mood = 40,
            Emotion = "neutral"
        }, TestContext.Current.CancellationToken);

        var person = Assert.Single(await service.ListAsync(User, TestContext.Current.CancellationToken));
        Assert.Equal(60, person.Stats.BeautyMean);
        Assert.Equal(40, person.Stats.AgeMean);
        Assert.Equal(60, person.Stats.MoodMean);
        Assert.Equal("neutral", person.Stats.Emotion);
        Assert.Equal(70, person.Stats.HeartRateMean);
        Assert.Equal(0.8, person.Stats.ProportionsMean);
    }

    [Fact]
    public async Task Merging_keeps_the_mean_over_both_peoples_readings()
    {
        var service = new PersonProfileService(new MemoryPersonStore(), new MemoryPersonDayStore(), TimeProvider.System);
        var a = (await service.ObserveAsync(User, Reading(Me, beauty: 30, age: 20), TestContext.Current.CancellationToken)).Person;
        var b = (await service.ObserveAsync(User, Reading(Other, beauty: 60, age: 50), TestContext.Current.CancellationToken)).Person;
        await service.ObserveAsync(User, Reading(Other, beauty: 90, age: 50), TestContext.Current.CancellationToken);

        var merged = await service.MergeAsync(User, a.Id, b.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(merged);
        Assert.Equal(60, merged.Stats.BeautyMean);   // (30 + 60 + 90) / 3
        Assert.Equal(40, merged.Stats.AgeMean);      // (20 + 50 + 50) / 3
    }

    [Fact]
    public async Task Face_shape_and_emotion_are_the_most_common_reading_not_the_last()
    {
        var service = new PersonProfileService(new MemoryPersonStore(), new MemoryPersonDayStore(), TimeProvider.System);
        foreach (var (shape, emotion) in new[] { ("Oval", "happy"), ("Oval", "happy"), ("Round", "neutral") })
            await service.ObserveAsync(User, new ObservePersonRequestDto
            {
                SessionId = Guid.NewGuid(),
                Descriptor = Me,
                ThumbnailDataUrl = Thumb,
                FaceShape = shape,
                Emotion = emotion
            }, TestContext.Current.CancellationToken);

        var person = Assert.Single(await service.ListAsync(User, TestContext.Current.CancellationToken));
        Assert.Equal("Oval", person.Stats.FaceShape);
        Assert.Equal("happy", person.Stats.Emotion);

        // Persisted geometry, colour/style, and expression traits fold & vote across observations and merges.
        await service.ObserveAsync(User, new ObservePersonRequestDto
        {
            SessionId = Guid.NewGuid(),
            Descriptor = Me,
            CanthalTiltDeg = 3.2,
            CanthalTiltLabel = "Positive",
            EyeColor = "Blue",
            EyeColorHex = "#3C6EB4",
            HairColor = "Brown",
            HairColorHex = "#4A3525",
            Eyewear = "Glasses",
            EyewearShare = 0.8,
            FacialHair = "Beard",
            Undertone = "Warm",
            SkinHex = "#D2AF91",
            DuchenneSmileShare = 0.75,
            ExpressivenessScore = 62,
            PreferredSide = "Center",
            PallettScore = 84.5,
            PortraitPoseScore = 88,
            FramingScore = 91
        }, TestContext.Current.CancellationToken);
        var updated = Assert.Single(await service.ListAsync(User, TestContext.Current.CancellationToken));
        Assert.Equal(3.2, updated.Stats.CanthalTiltMean);
        Assert.Equal("Positive", updated.Stats.CanthalTiltLabel);
        Assert.Equal("Blue", updated.Stats.EyeColor);
        Assert.Equal("#3C6EB4", updated.Stats.EyeColorHex);
        Assert.Equal("Glasses", updated.Stats.Eyewear);
        Assert.Equal(0.8, updated.Stats.EyewearShare);
        Assert.Equal("Beard", updated.Stats.FacialHair);
        Assert.Equal("Warm", updated.Stats.Undertone);
        Assert.Equal(0.75, updated.Stats.DuchenneSmileShare);
        Assert.Equal(62, updated.Stats.ExpressivenessMean);
        Assert.Equal("Center", updated.Stats.PreferredSide);
        Assert.Equal(84.5, updated.Stats.PallettMean);
        Assert.Equal(88, updated.Stats.PortraitPoseMean);
        Assert.Equal(91, updated.Stats.FramingMean);
    }

    [Fact]
    public async Task A_new_face_without_a_portrait_is_not_saved_as_a_blank_card()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new MemoryPersonStore();
        var service = new PersonProfileService(store, new MemoryPersonDayStore(), TimeProvider.System);
        await service.ObserveAsync(User, new ObservePersonRequestDto { SessionId = Guid.NewGuid(), Descriptor = Me }, ct);

        Assert.Empty(await service.ListAsync(User, ct));

        // Older profiles already saved without a portrait still appear on /people (with the #N placeholder).
        await store.UpsertAsync(new PersonProfile { Id = "p-legacy", UserId = User, Number = 1, Descriptor = [.. Me] }, ct);
        var listed = Assert.Single(await service.ListAsync(User, ct));
        Assert.Equal("p-legacy", listed.Id);
    }

    [Fact]
    public async Task Confirming_a_person_by_merging_teaches_the_matcher_their_other_look()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new PersonProfileService(new MemoryPersonStore(), new MemoryPersonDayStore(), TimeProvider.System);
        var me = (await service.ObserveAsync(User, Reading(Me, beauty: 50, age: 30), ct)).Person;
        await service.RenameAsync(User, me.Id, "matt", ct);
        // A look far from the first one (different light): the camera splits it off as someone new.
        List<float> otherLight = [0.6f, 0.8f, 0f, 0f];
        var split = (await service.ObserveAsync(User, Reading(otherLight, beauty: 50, age: 30), ct)).Person;
        Assert.NotEqual(me.Id, split.Id);

        await service.MergeAsync(User, split.Id, me.Id, ct);

        // Seen in that light again, it is matt: nothing new to tag.
        var again = await service.ObserveAsync(User, Reading([0.62f, 0.78f, 0f, 0f], beauty: 50, age: 30), ct);
        Assert.False(again.IsNew);
        Assert.Equal("matt", again.Person.DisplayName);

        // A second face in the same frame, near enough to pass for matt, while matt's face is in view:
        // one person can't be two faces, so it is someone else, even when it names matt as its hint.
        var beside = Reading([0.99f, 0.14f, 0f, 0f], beauty: 50, age: 30);
        var other = await service.ObserveAsync(User, new ObservePersonRequestDto
        {
            SessionId = beside.SessionId,
            Descriptor = beside.Descriptor,
            ThumbnailDataUrl = Thumb,
            PersonId = me.Id,
            ExcludePersonIds = [me.Id]
        }, ct);
        Assert.NotEqual(me.Id, other.Person.Id);
    }

    [Fact]
    public void A_profile_saved_before_BeautyCount_existed_still_averages_by_its_face_samples()
    {
        var legacy = new PersonProfile
        {
            Id = "p-old",
            UserId = User,
            Number = 1,
            Descriptor = [1f, 0f, 0f, 0f],
            Stats = new PersonProfileStats { FaceSamples = 4, BeautySum = 200 }
        };
        Assert.Equal(50, PersonProfileService.ToDto(legacy).Stats.BeautyMean);
    }

    private static ObservePersonRequestDto Reading(List<float> descriptor, double? beauty, double? age) => new()
    {
        SessionId = Guid.NewGuid(),
        Descriptor = descriptor,
        ThumbnailDataUrl = Thumb,
        Beauty = beauty,
        AgeYears = age
    };
}
