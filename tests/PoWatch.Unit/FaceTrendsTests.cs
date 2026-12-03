using PoWatch.Shared.Services;

namespace PoWatch.Unit;

public sealed class FaceTrendsTests
{
    private static FaceReadout Face(double? beauty, double? years) =>
        new(1, "Person 1", beauty, null, 0, null, 0, 1, years);

    private static FaceReadout FaceWith(int slot, string? presentation) =>
        Face(null, null) with { Slot = slot, Presentation = presentation, PresentationConfidence = 0.95 };

    [Fact]
    public void Stretches_aggregate_means_skip_empty_and_cap_history_length()
    {
        var trends = new FaceTrends();
        trends.Observe([Face(50, 30)], 0);
        trends.Observe([Face(60, 40)], 2);
        Assert.Empty(trends.BeautyHistory);

        trends.Observe([Face(80, 20)], FaceTrends.BinSeconds);

        Assert.Equal([55.0], trends.BeautyHistory);
        Assert.Equal([35.0], trends.AgeHistory);
        Assert.Equal([1.0], trends.FacesHistory);

        var two = new FaceTrends();
        two.Observe([Face(40, 20), Face(60, 50) with { Slot = 2 }], 0);
        two.Observe([], FaceTrends.BinSeconds);

        Assert.Equal([50.0], two.BeautyHistory);
        Assert.Equal([35.0], two.AgeHistory);
        Assert.Equal([2.0], two.FacesHistory);

        var empty = new FaceTrends();
        empty.Observe([], 0);
        empty.Observe([], FaceTrends.BinSeconds);
        Assert.Empty(empty.BeautyHistory);
        Assert.Empty(empty.AgeHistory);
        Assert.Equal([0.0], empty.FacesHistory);
        Assert.Null(empty.SessionBeauty);

        empty.Observe([Face(40, null)], FaceTrends.BinSeconds * 2);
        empty.Observe([Face(70, null)], FaceTrends.BinSeconds * 3);
        empty.Observe([], FaceTrends.BinSeconds * 4);
        Assert.Equal(55, empty.SessionBeauty);
        Assert.Equal((40.0, 70.0), empty.BeautyRange);
        Assert.Null(empty.SessionAge);
        Assert.Null(empty.AgeRange);

        var capped = new FaceTrends();
        for (var i = 0; i <= FaceTrends.HistoryLength + 5; i++) capped.Observe([Face(i, 30)], i * FaceTrends.BinSeconds);
        Assert.Equal(FaceTrends.HistoryLength, capped.BeautyHistory.Count);
        Assert.Equal(FaceTrends.HistoryLength + 4, capped.BeautyHistory[^1]);
    }

    [Fact]
    public void Expected_age_and_sex_split_weight_scored_faces()
    {
        var readings = new FaceReadings();
        readings.OnLandmarks([1], new double[FaceReadings.MeshValues]);
        readings.OnReading(1, [0, 0, 0, 0, 0.5, 0.5, 0, 0, 0], [0.5, 0.5], [1f, 0f]);
        Assert.Equal(39.5, readings.InView[0].AgeYears);

        var trends = new FaceTrends();
        trends.Observe([FaceWith(1, "male"), FaceWith(2, "male"), FaceWith(3, "female")], 0);
        trends.Observe([FaceWith(1, null)], FaceTrends.BinSeconds);
        trends.Observe([], FaceTrends.BinSeconds * 2);

        Assert.Equal([66.7], trends.MaleHistory);
        Assert.Equal([33.3], trends.FemaleHistory);
        Assert.Equal((66.7, 33.3), trends.SessionSexSplit);
        Assert.True(FaceWith(1, "male").Male);
        Assert.False(FaceWith(1, "female").Male);
        Assert.Null(FaceWith(1, null).Male);
    }
}
