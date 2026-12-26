using PoWatch.Shared.Services;

namespace PoWatch.Unit;

public sealed class FaceReadingsTests
{
    /// <summary>A MediaPipe mesh holding <see cref="FaceGeometryTests.Face"/>'s 68 points at their mesh vertices.</summary>
    private static double[] Mesh(double[]? ibug = null)
    {
        ibug ??= FaceGeometryTests.Face();
        var mesh = new double[FaceReadings.MeshValues];
        for (var i = 0; i < MediaPipeFace.Ibug68.Length; i++)
        {
            mesh[MediaPipeFace.Ibug68[i] * 2] = ibug[i * 2];
            mesh[(MediaPipeFace.Ibug68[i] * 2) + 1] = ibug[(i * 2) + 1];
        }
        return mesh;
    }

    private static double[] Meshes(int count) => [.. Enumerable.Repeat(0, count).SelectMany(_ => Mesh())];

    private static readonly double[] Thirties = [0, 0, 0, 0.1, 0.7, 0.2, 0, 0, 0];
    private static readonly double[] SureFemale = [0.95, 0.05];
    private static readonly double[] Unsure = [0.6, 0.4];

    [Fact]
    public void MediaPipe_iBUG68_mapping_and_scoring_match()
    {
        Assert.Equal(FaceGeometry.Points, MediaPipeFace.Ibug68.Length);
        Assert.Equal(MediaPipeFace.Ibug68.Length, MediaPipeFace.Ibug68.Distinct().Count());
        // 468–477 are the irises, which no iBUG point is.
        Assert.All(MediaPipeFace.Ibug68, v => Assert.InRange(v, 0, 467));

        int[] midline = [152, 168, 197, 5, 4, 2, 0, 17, 13, 14];
        foreach (var ibug in new[] { 8, 27, 28, 29, 30, 33, 51, 57, 62, 66 })
            Assert.Contains(MediaPipeFace.Ibug68[ibug], midline);

        Assert.Equal(33, MediaPipeFace.Ibug68[36]);
        Assert.Equal(133, MediaPipeFace.Ibug68[39]);
        Assert.Equal(362, MediaPipeFace.Ibug68[42]);
        Assert.Equal(263, MediaPipeFace.Ibug68[45]);
        Assert.Equal(61, MediaPipeFace.Ibug68[48]);
        Assert.Equal(291, MediaPipeFace.Ibug68[54]);

        var direct = FaceGeometry.Read(FaceGeometryTests.Face())!.Value;
        var viaMesh = FaceGeometry.Read(MediaPipeFace.ToIbug68(Mesh())!)!.Value;
        Assert.Equal(direct, viaMesh);
        Assert.Null(MediaPipeFace.ToIbug68(new double[FaceReadings.MeshValues - 1]));
    }

    [Fact]
    public void A_face_in_view_gets_a_beauty_score_before_any_reading()
    {
        var faces = new FaceReadings();

        faces.OnLandmarks([1], Mesh());

        var face = Assert.Single(faces.InView);
        Assert.Equal(1, face.Slot);
        Assert.Equal(FaceGeometry.Read(FaceGeometryTests.Face())!.Value.Beauty, face.Beauty);
        Assert.Null(face.Label);
        Assert.Null(face.AgeBand);
        Assert.False(faces.HasRead);

        // Full 478-point 3D mesh + 20-value appearance + 17-value blendshapes + 19-value CLIP style + 2-face social.
        var full = FullMesh(centerX: 0.35);
        var second = FullMesh(centerX: 0.65, yawShift: -0.04);
        var firstTurned = FullMesh(centerX: 0.35, yawShift: 0.04);
        var depths = new double[MediaPipeFace.MeshPoints];
        depths[234] = 0.05; depths[454] = 0.05; depths[1] = -0.05; depths[168] = -0.01; depths[9] = -0.02; depths[50] = -0.01; depths[280] = -0.01; depths[152] = -0.02;

        var rich = new FaceReadings();
        rich.OnLandmarks([1, 2], [.. firstTurned, .. second]);
        rich.OnDepths([1], depths);
        rich.OnLandmarks([1], full);
        var f = Assert.Single(rich.InView);
        Assert.NotNull(f.CenterX);
        Assert.InRange(f.CenterX!.Value, 0.25, 0.45);
        Assert.NotNull(f.Features);
        Assert.InRange(f.Features!.CanthalTiltDeg, -20, 20);
        Assert.NotEmpty(f.Features.EyeSpacingLabel);
        Assert.NotEmpty(f.Features.BrowArchLabel);
        Assert.Equal("1 : 1.5", FaceFeatures.FormatLipRatio(2.0 / 3.0));
        Assert.NotEmpty(f.Features.NoseWidthLabel);
        Assert.NotEmpty(f.Features.JawLabel);
        Assert.NotEmpty(f.Features.CheekboneHeightLabel);
        Assert.InRange(f.Features.EyeSymmetry, 0, 1);
        Assert.NotNull(f.Features.FacialDepthScore);
        Assert.NotNull(f.Social);
        Assert.Equal("Facing each other", f.Social!.FacingLabel);

        // #2 Pallett New Golden Ratio, #4 Duchenne landmark score, #5 Portrait pose, #6 Studio framing, #8 Landmark expressiveness fallback.
        Assert.NotNull(f.PallettScore);
        Assert.InRange(f.PallettScore!.Value, 0, 100);
        Assert.NotNull(f.DuchenneScore);
        Assert.InRange(f.DuchenneScore!.Value, 0, 100);
        Assert.NotNull(f.PortraitPoseScore);
        Assert.InRange(f.PortraitPoseScore!.Value, 0, 100);
        Assert.NotEmpty(f.PortraitPoseLabel!);
        Assert.NotNull(f.FramingScore);
        Assert.InRange(f.FramingScore!.Value, 0, 100);
        Assert.NotEmpty(f.FramingLabel!);
        var landmarkOnly = new FaceReadings();
        for (var k = 0; k < 5; k++) landmarkOnly.OnLandmarks([1], FullMesh(centerX: 0.48, yawShift: k % 2 == 0 ? 0.0 : 0.02));
        Assert.NotNull(landmarkOnly.InView[0].Expressions?.ExpressivenessScore);
        Assert.NotEmpty(landmarkOnly.InView[0].Expressions!.ExpressivenessLabel!);

        // Appearance pixel sample (iris, hair, skin undertone, lighting EV, glare, heuristics).
        double[] app = [60, 110, 180, 0.45, 70, 50, 35, 0.2, 0.5, 210, 175, 145, -0.75, 0.08, 0.1, 0.1, 0.65, 0.1, 0.1, 0.1];
        rich.OnAppearance([1], app);
        Assert.Equal("Blue", rich.InView[0].Appearance!.EyeColorLabel);
        Assert.Equal("#3C6EB4", rich.InView[0].Appearance!.EyeColorHex);
        Assert.Equal("Warm", rich.InView[0].Appearance!.UndertoneLabel);
        Assert.Equal("Left-lit", rich.InView[0].Appearance!.LightingLabel);
        Assert.Equal("Glasses", rich.InView[0].Appearance!.EyewearLabel);

        // Extended blendshapes (Duchenne smile, expressiveness, smirk/wink/brow/lip/cheek counters).
        double[] bs1 = [0.65, 0.1, 0.05, 0.1, 0.1, 1, 0.40, 0.70, 0.20, 0.80, 0.10, 0.60, 0.10, 0.10, 0.65, 0.55, 0.25];
        double[] bs2 = [0.05, 0.1, 0.05, 0.1, 0.1, 1, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05];
        double[] bs3 = [0.55, 0.1, 0.05, 0.1, 0.1, 2, 0.10, 0.55, 0.55, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.20];
        rich.OnBlendshapes([1], bs1);
        rich.OnBlendshapes([1], bs2);
        rich.OnBlendshapes([1], bs3);
        var ex = rich.InView[0].Expressions!;
        Assert.Equal("Polite", ex.SmileType);
        Assert.Equal(0.5, ex.DuchenneSmileShare);
        Assert.NotNull(ex.ExpressivenessScore);
        Assert.Equal(1, ex.SmirkCount);
        Assert.Equal(1, ex.WinkCount);
        Assert.Equal(1, ex.BrowRaiseCount);
        Assert.Equal(1, ex.LipPurseCount);
        Assert.Equal(1, ex.CheekPuffCount);

        // Optional CLIP 19-value style vector overrides heuristic style labels.
        double[] style =
        [
            0.05, 0.10, 0.85,             // Eyewear: Sunglasses
            0.05, 0.05, 0.05, 0.05, 0.80, // FacialHair: Beard
            0.05, 0.05, 0.05, 0.05, 0.80, // Headwear: Headphones
            0.05, 0.05, 0.85, 0.05,       // HairLength: Long
            0.10, 0.90                    // Fringe: Bangs
        ];
        rich.OnReading(1, Thirties, SureFemale, [1, 0], style: style);
        var styled = rich.InView[0].Appearance!;
        Assert.True(styled.StyleModelReady);
        Assert.Equal("Sunglasses", styled.EyewearLabel);
        Assert.Equal("Beard", styled.FacialHairLabel);
        Assert.Equal("Headphones", styled.HeadwearLabel);
        Assert.Equal("Long", styled.HairLengthLabel);
        Assert.Equal("Bangs", styled.FringeLabel);
    }

    private static double[] FullMesh(double centerX = 0.5, double yawShift = 0)
    {
        var mesh = Mesh();
        void Set(int pt, double x, double y) { mesh[pt * 2] = x; mesh[(pt * 2) + 1] = y; }
        // Shift whole iBUG mesh horizontally around centerX.
        var dx = centerX - 0.5;
        for (var i = 0; i < MediaPipeFace.MeshPoints; i++)
        {
            if (mesh[i * 2] != 0 || mesh[(i * 2) + 1] != 0) mesh[i * 2] += dx;
        }
        Set(10, centerX, 0.24);
        Set(9, centerX, 0.34);
        Set(54, centerX - 0.12, 0.28);
        Set(284, centerX + 0.12, 0.28);
        Set(1, centerX + yawShift, 0.59);
        Set(159, centerX - 0.085, 0.44); Set(145, centerX - 0.085, 0.46);
        Set(386, centerX + 0.085, 0.44); Set(374, centerX + 0.085, 0.46);
        Set(468, centerX - 0.085, 0.45); Set(473, centerX + 0.085, 0.45);
        Set(70, centerX - 0.13, 0.36); Set(300, centerX + 0.13, 0.36);
        Set(46, centerX - 0.13, 0.38); Set(53, centerX - 0.11, 0.37); Set(52, centerX - 0.09, 0.365); Set(65, centerX - 0.07, 0.37); Set(55, centerX - 0.05, 0.38);
        Set(276, centerX + 0.13, 0.38); Set(283, centerX + 0.11, 0.37); Set(282, centerX + 0.09, 0.365); Set(295, centerX + 0.07, 0.37); Set(285, centerX + 0.05, 0.38);
        Set(98, centerX - 0.025, 0.57); Set(327, centerX + 0.025, 0.57);
        Set(49, centerX - 0.028, 0.55); Set(279, centerX + 0.028, 0.55);
        Set(129, centerX - 0.026, 0.56); Set(358, centerX + 0.026, 0.56);
        return mesh;
    }

    [Fact]
    public void Beauty_moves_toward_a_new_frame_rather_than_jumping()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1], Mesh());
        var first = faces.InView[0].Beauty!.Value;
        var wide = FaceGeometry.Read(FaceGeometryTests.Face(mouthWidth: 0.0972))!.Value.Beauty;

        faces.OnLandmarks([1], Mesh(FaceGeometryTests.Face(mouthWidth: 0.0972)));

        var shown = faces.InView[0].Beauty!.Value;
        Assert.InRange(shown, wide, first);
        Assert.Equal(first + (FaceReadings.BeautySmoothing * (wide - first)), shown, 1);
    }

    [Fact]
    public void A_face_that_leaves_view_is_dropped()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1, 2], Meshes(2));

        faces.OnLandmarks([2], Mesh());

        Assert.Equal(2, Assert.Single(faces.InView).Slot);
        Assert.False(faces.OnReading(1, Thirties, SureFemale, [1, 0]));
    }

    [Fact]
    public void Reading_aggregates_age_presentation_and_ignores_invalid_widths()
    {
        // First reading sets label, age band, presentation.
        var faces = new FaceReadings();
        faces.OnLandmarks([1], Mesh());
        Assert.True(faces.OnReading(1, Thirties, SureFemale, [1, 0]));
        var face = Assert.Single(faces.InView);
        Assert.Equal("Person 1", face.Label);
        Assert.Equal("30–39", face.AgeBand);
        Assert.Equal(0.7, face.AgeConfidence);
        Assert.Equal("female", face.Presentation);
        Assert.Equal(1, face.Readings);
        Assert.True(faces.HasRead);

        // Averaged over readings: 20–29 averages 0.5 against 30–39's 0.4.
        faces.OnReading(1, [0, 0, 0, 0.9, 0.1, 0, 0, 0, 0], SureFemale, [1, 0]);
        Assert.Equal("20–29", faces.InView[0].AgeBand);
        Assert.Equal(0.5, faces.InView[0].AgeConfidence);

        // Unsure presentation is left unnamed.
        var unsure = new FaceReadings();
        unsure.OnLandmarks([1], Mesh());
        unsure.OnReading(1, Thirties, Unsure, [1, 0]);
        Assert.Null(unsure.InView[0].Presentation);
        Assert.Equal(0.6, unsure.InView[0].PresentationConfidence);

        // Wrong-width probability vectors are ignored.
        var bad = new FaceReadings();
        bad.OnLandmarks([1], Mesh());
        bad.OnReading(1, [1, 0], [0.5, 0.25, 0.25], [1, 0]);
        Assert.Null(bad.InView[0].AgeBand);
        Assert.Equal(0, bad.InView[0].PresentationConfidence);
    }

    [Fact]
    public void A_followed_face_keeps_its_label_as_it_turns()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1], Mesh());
        faces.OnReading(1, Thirties, SureFemale, [1, 0]);

        // 0.4 away: too far to be recognised on its own, but the slot says who this is.
        faces.OnReading(1, Thirties, SureFemale, [0.6f, 0.8f]);

        Assert.Equal("Person 1", faces.InView[0].Label);
        Assert.Equal(2, faces.InView[0].Readings);
        Assert.Equal(1, faces.Labelled);
    }

    [Fact]
    public void Someone_else_in_the_same_spot_starts_the_slot_over()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1], Mesh());
        faces.OnReading(1, Thirties, SureFemale, [1, 0]);

        // Past SwapDistance from Person 1: a new person, and none of Person 1's readings carry over.
        faces.OnReading(1, [0, 0, 0, 0, 0, 0, 0.8, 0.2, 0], [0.1, 0.9], [0, 1]);

        var face = faces.InView[0];
        Assert.Equal("Person 2", face.Label);
        Assert.Equal("50–59", face.AgeBand);
        Assert.Equal("male", face.Presentation);
        Assert.Equal(1, face.Readings);
    }

    [Fact]
    public void Two_faces_in_view_never_share_a_label()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1, 2], Meshes(2));

        faces.OnReading(1, Thirties, SureFemale, [1, 0]);
        faces.OnReading(2, Thirties, SureFemale, [1, 0]);

        Assert.Equal(["Person 1", "Person 2"], faces.InView.Select(f => f.Label));
    }

    [Fact]
    public void Someone_who_comes_back_gets_their_label_back()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1], Mesh());
        faces.OnReading(1, Thirties, SureFemale, [1, 0]);
        faces.OnLandmarks([], []);

        faces.OnLandmarks([7], Mesh());
        faces.OnReading(7, Thirties, SureFemale, [1, 0.05f]);

        Assert.Equal("Person 1", faces.InView[0].Label);
        Assert.Equal(1, faces.Labelled);
    }

    [Fact]
    public void Labeler_threshold_and_learn_rules()
    {
        var tight = new FaceLabeler(0.1);
        tight.Observe([1, 0]);
        Assert.Equal("Person 2", tight.Observe([0.71f, 0.71f])!.Value.Label);
        Assert.Equal(0.1, tight.Threshold);

        var labeler = new FaceLabeler();
        labeler.Observe([1, 0]);
        Assert.True(labeler.Learn("Person 1", [0, 1]));
        Assert.False(labeler.Learn("Person 9", [0, 1]));
        Assert.False(labeler.Learn("Person 1", [0, 0]));
    }
}
