using PoWatch.Shared.Services;

namespace PoWatch.Unit;

/// <summary>Mood, smile, symmetry, proportions, blinks, face shape and heart rate trend the same way Beauty and Age do.</summary>
public sealed class FaceMetricTrendsTests
{
    private static readonly double[] Thirties = [0, 0, 0, 0.1, 0.7, 0.2, 0, 0, 0];
    private static readonly double[] SureFemale = [0.95, 0.05];

    private static FaceReadout Face(int slot = 1) => new(slot, "Person 1", null, null, 0, null, 0, 1);

    [Fact]
    public void Every_new_metric_gets_a_line_a_session_mean_and_a_range_and_unread_ones_stay_empty()
    {
        var trends = new FaceTrends();
        var happy = Face() with
        {
            Mood = 80,
            SmileScore = 60,
            Symmetry = 0.9,
            Golden = 0.8,
            Thirds = 0.7,
            Fifths = 0.6,
            BlinkRatePerMin = 12,
            FaceRatio = 1.3,
            FaceShape = "Oval",
            HeartRateBpm = 70,
            EmotionMix = [0.8, 0.2, 0, 0, 0, 0, 0],
        };
        var calm = happy with { Mood = 40, SmileScore = 20, HeartRateBpm = 80, FaceShape = "Round", EmotionMix = [0.2, 0.8, 0, 0, 0, 0, 0] };

        trends.Observe([happy], 0);
        trends.Observe([happy], FaceTrends.BinSeconds);
        trends.Observe([calm], FaceTrends.BinSeconds * 2);
        trends.Observe([], FaceTrends.BinSeconds * 3);

        Assert.Equal([80.0, 80.0, 40.0], trends.Mood.History);
        Assert.Equal(200.0 / 3, trends.Mood.Mean!.Value, 6);
        Assert.Equal((40.0, 80.0), trends.Mood.Range);
        Assert.Equal((20.0, 60.0), trends.Smile.Range);
        Assert.Equal(90, trends.Symmetry.Mean!.Value, 6);
        Assert.Equal(70, trends.Proportions.Mean!.Value, 6);
        Assert.Equal(12, trends.BlinkRate.Mean);
        Assert.Equal([1.3, 1.3, 1.3], trends.FaceRatio.History);
        Assert.Equal((70.0, 80.0), trends.HeartRate.Range);
        Assert.Equal(("Oval", 66.7), trends.CommonShape);
        Assert.Equal(("happy", 60.0), trends.EmotionShares[0]);
        Assert.NotEmpty(trends.Mood.Minutes.Points);

        // A metric no face had a reading for keeps no line, mean, shape or emotion mix.
        var sparse = new FaceTrends();
        sparse.Observe([Face() with { SmileScore = 50 }], 0);
        sparse.Observe([], FaceTrends.BinSeconds);

        Assert.Equal([50.0], sparse.Smile.History);
        Assert.Empty(sparse.HeartRate.History);
        Assert.Null(sparse.HeartRate.Mean);
        Assert.Null(sparse.CommonShape);
        Assert.Empty(sparse.EmotionShares);
    }

    [Fact]
    public void Emotion_readings_become_a_smoothed_mix_a_top_emotion_and_a_mood()
    {
        var faces = new FaceReadings();
        faces.OnLandmarks([1], new double[FaceReadings.MeshValues]);

        faces.OnReading(1, Thirties, SureFemale, [1, 0], [0.9, 0.1, 0, 0, 0, 0, 0]);
        var happy = Assert.Single(faces.InView);
        Assert.Equal("happy", happy.Emotion);
        Assert.Equal(0.9, happy.EmotionConfidence);
        Assert.Equal(95, happy.Mood);

        // One sad reading moves the mix only part of the way (EmotionSmoothing), so happy still leads.
        faces.OnReading(1, Thirties, SureFemale, [1, 0], [0, 0, 0, 1, 0, 0, 0]);
        var mixed = faces.InView[0];
        Assert.Equal("happy", mixed.Emotion);
        Assert.InRange(mixed.Mood!.Value, 50, 94);
        Assert.Equal(1.0, mixed.EmotionMix!.Sum(), 2);

        // A wrong-width emotion vector is ignored.
        var bad = new FaceReadings();
        bad.OnLandmarks([1], new double[FaceReadings.MeshValues]);
        bad.OnReading(1, Thirties, SureFemale, [1, 0], [1, 0]);
        Assert.Null(bad.InView[0].Mood);
    }

    [Fact]
    public void Pulse_finds_a_steady_heartbeat_in_skin_colour_but_not_in_noise_or_a_short_window()
    {
        var pulse = new PulseEstimator();
        var random = new Random(7);
        // 15 samples a second for 12 s; the heartbeat (72 bpm) tints green most, red a little, over noise and drift.
        for (var i = 0; i < 180; i++)
        {
            var t = i / 15.0;
            var beat = Math.Sin(2 * Math.PI * 1.2 * t);
            var drift = 2 * t / 12;
            pulse.Add(t, 150 + drift + (0.15 * beat) + Noise(random), 110 + drift + (0.5 * beat) + Noise(random), 90 + drift + Noise(random));
            if (i % 8 == 0) pulse.Estimate();
        }
        pulse.Estimate();

        Assert.NotNull(pulse.Bpm);
        Assert.InRange(pulse.Bpm!.Value, 70, 74);
        Assert.True(pulse.PeakShare >= PulseEstimator.MinPeakShare);

        var shortWindow = new PulseEstimator();
        for (var i = 0; i < 60; i++) shortWindow.Add(i / 15.0, 150, 110 + Math.Sin(2 * Math.PI * 1.2 * i / 15.0), 90);
        shortWindow.Estimate();
        Assert.Null(shortWindow.Bpm);

        var noise = new PulseEstimator();
        var noisy = new Random(3);
        for (var i = 0; i < 180; i++)
        {
            noise.Add(i / 15.0, 150 + (4 * Noise(noisy)), 110 + (4 * Noise(noisy)), 90 + (4 * Noise(noisy)));
            noise.Estimate();
        }
        Assert.Null(noise.Bpm);
    }

    [Fact]
    public void Multi_roi_pulse_reports_spectrum_hrv_respiration_motion_and_low_light_warning()
    {
        var pulse = new PulseEstimator();
        var random = new Random(19);
        // 30 fps for 16 s: clean 96 BPM (1.6 Hz) cardiac signal with slight natural IBI jitter + 15 breaths/min (0.25 Hz) respiration.
        // Right cheek is glare-clipped (glare=0.85, noisy); forehead + left cheek carry clean skin reflectance.
        for (var i = 0; i < 480; i++)
        {
            var t = i / 30.0;
            var phase = (2 * Math.PI * 1.6 * t) + (0.14 * Math.Sin(2 * Math.PI * 0.25 * t));
            var beat = Math.Sin(phase) + (0.25 * Math.Sin(2 * phase));
            var resp = 1.6 * Math.Sin(2 * Math.PI * 0.25 * t);
            var fhR = 165 + (0.3 * beat) + (0.5 * resp) + (0.15 * Noise(random));
            var fhG = 128 + (1.4 * beat) + resp + (0.15 * Noise(random));
            var fhB = 104 + (0.2 * beat) + (0.4 * resp) + (0.15 * Noise(random));
            var lcR = 162 + (0.25 * beat) + (0.4 * resp) + (0.15 * Noise(random));
            var lcG = 124 + (1.25 * beat) + resp + (0.15 * Noise(random));
            var lcB = 100 + (0.2 * beat) + (0.3 * resp) + (0.15 * Noise(random));
            // Corrupted right cheek with specular glare.
            var rcR = 240 + (12 * Noise(random));
            var rcG = 240 + (12 * Noise(random));
            var rcB = 240 + (12 * Noise(random));

            pulse.AddMultiRoi(t, fhR, fhG, fhB, 0.02, lcR, lcG, lcB, 0.04, rcR, rcG, rcB, 0.85, motionScore: 0.02, yawDeg: 4);
            if (i % 6 == 0) pulse.AddShoulderRise(t, 0.42 + (0.015 * Math.Sin(2 * Math.PI * 0.25 * t)));
            if (i % 10 == 0) pulse.Estimate();
        }
        pulse.Estimate();

        var tel = pulse.Telemetry;
        Assert.Equal(PulseLockState.Locked, tel.LockState);
        Assert.NotNull(tel.Bpm);
        Assert.InRange(tel.Bpm!.Value, 92, 100);
        Assert.InRange(tel.PeakHz, 1.50, 1.70);
        Assert.True(tel.SnrDb >= PulseEstimator.MinHrvSnrDb, $"Expected SNR >= 8 dB, got {tel.SnrDb}");
        Assert.Equal(PulseEstimator.SpectrumBins, tel.Spectrum.Count);
        Assert.Equal(PulseEstimator.SpectrumBins, tel.NoiseCurve.Count);
        Assert.NotEmpty(tel.Waveform);
        Assert.NotEmpty(tel.PeakIndices);
        Assert.NotNull(tel.BaselineBpm);
        Assert.True(tel.ForeheadWeight > tel.RightCheekWeight);
        Assert.NotNull(tel.RespirationBpm);
        Assert.InRange(tel.RespirationBpm!.Value, 12, 18);
        Assert.NotNull(tel.HrvRmssdMs);
        Assert.NotNull(tel.MeanIbiMs);
        Assert.InRange(tel.MeanIbiMs!.Value, 580, 680);

        // Ambient lux warning triggers below 40 lux and clears in good light.
        pulse.SetAmbientLux(18);
        Assert.True(pulse.LowLightWarning);
        Assert.True(pulse.Telemetry.LowLightWarning);
        pulse.SetAmbientLux(180);
        Assert.False(pulse.LowLightWarning);

        // High motion flags Motion lock state.
        for (var i = 0; i < 45; i++)
        {
            var t = 16.0 + ((i + 1) / 30.0);
            pulse.AddMultiRoi(t, 160, 125, 100, 0, 160, 125, 100, 0, 160, 125, 100, 0, motionScore: 0.85, yawDeg: 0);
        }
        pulse.Estimate();
        Assert.Equal(PulseLockState.Motion, pulse.Telemetry.LockState);

        // FaceReadings.OnPulseMultiRoi wires telemetry onto FaceReadout.Pulse.
        var faces = new FaceReadings();
        faces.OnLandmarks([1], new double[FaceReadings.MeshValues]);
        var batch = new double[15 * 10];
        for (var k = 0; k < 10; k++)
        {
            var o = k * 15;
            batch[o] = k / 30.0;
            batch[o + 1] = 160; batch[o + 2] = 125; batch[o + 3] = 100;
            batch[o + 5] = 160; batch[o + 6] = 125; batch[o + 7] = 100;
            batch[o + 9] = 160; batch[o + 10] = 125; batch[o + 11] = 100;
        }
        faces.OnPulseMultiRoi([1], [10], batch);
        faces.OnShoulderRise(0.5, 0.42, 1);
        Assert.NotNull(faces.InView[0].Pulse);
    }

    private static double Noise(Random random) => (random.NextDouble() - 0.5) * 0.4;
}
