
namespace PoWatch.Shared.Services;

/// <summary>One synthetic moment: what the pixel layer, the detector and (sometimes) the VLM would report.</summary>
public sealed record SyntheticFrame(PixelSample Pixels, IReadOnlyList<Detection> Detections, string? Caption);

/// <summary>What the microphone would report at that moment: loudness in [0, 1], and now and then words or a sound.</summary>
public sealed record SyntheticSound(double Level, string? Speech, string? Sound);

/// <summary>
/// A scripted room for demo mode and tests, so the whole pipeline runs with no camera, GPU or
/// model: a recurring person crosses the frame, a dog occasionally trots through, a cat naps on the
/// sofa, a mug sits on the table and the light drifts slowly. Seeded, so every run tells the same story.
/// </summary>
public sealed class SyntheticScene(int seed = 7)
{
    private const int Columns = 16;
    private const int Rows = 9;
    private const double WalkPeriodSeconds = 20;
    private const double WalkSeconds = 12;
    private const double CompanionPeriodSeconds = 35;
    private const double CompanionStartSeconds = 4;
    private const double CompanionEndSeconds = 18;
    private const double CatPeriodSeconds = 90;
    private const double CatSeconds = 30;
    private const double DogPeriodSeconds = 60;
    private const double DogSeconds = 18;
    private const double MinPersonGap = 0.22;

    private static readonly string[] Captions =
    [
        "A person walks across the room.",
        "Someone carries a mug past the window.",
        "A dog trots through the room.",
        "A cat naps on the sofa.",
        "The room is quiet and empty.",
        "A person glances at the camera while walking by.",
        "Two people cross paths in the room.",
    ];

    // What the walker says on every other crossing, in turn.
    private static readonly string[] Lines =
    [
        "Has anyone seen my keys?",
        "I'll be back in a minute.",
        "Come on, let's go for a walk.",
        "It's getting dark in here.",
    ];

    // Fixed looks, so the walker who crosses every 20 s comes back as the same regular.
    private static readonly float[] WalkerLook = Look(52, 56, 21);
    private static readonly float[] CompanionLook = Look(14, 28, 52);
    private static readonly float[] CatLook = Look(21, 42, 42);
    private static readonly float[] DogLook = Look(18, 36, 46);
    private static readonly float[] MugLook = Look(63, 63, 42);

    private readonly Random _random = new(seed);
    // Its own stream, so hearing the room never changes what the camera sees.
    private readonly Random _noise = new(seed + 1);
    private DateTimeOffset? _startUtc;
    private int _lastSpeechCrossing = -1;
    private int _lastDogCycle = -1;

    public SyntheticFrame Next(DateTimeOffset atUtc, bool withCaption = false)
    {
        _startUtc ??= atUtc;
        var t = Math.Max(0, (atUtc - _startUtc.Value).TotalSeconds);
        var detections = new List<Detection>();

        var walkPhase = t % WalkPeriodSeconds;
        var walkCrossing = (int)(t / WalkPeriodSeconds);
        var walking = walkPhase < WalkSeconds;
        double? walkerX0 = null;
        if (walking)
        {
            var u = walkPhase / WalkSeconds;
            var eased = u * u * (3 - (2 * u));
            var x0 = walkCrossing % 2 == 0
                ? Math.Clamp(0.02 + (eased * 0.80), 0, 0.86)
                : Math.Clamp(0.82 - (eased * 0.80), 0, 0.86);
            walkerX0 = x0;
            detections.Add(new Detection("person", Jitter(0.9), x0, 0.28, x0 + 0.14, 0.92, WalkerLook, Posture.Standing));
        }

        // Second deterministic person enters from the opposite side and maintains conversational spacing.
        var compPhase = t % CompanionPeriodSeconds;
        var companionHere = compPhase >= CompanionStartSeconds && compPhase < CompanionEndSeconds;
        if (companionHere)
        {
            var cu = (compPhase - CompanionStartSeconds) / (CompanionEndSeconds - CompanionStartSeconds);
            var easedC = 0.5 - (0.5 * Math.Cos(Math.PI * Math.Clamp(cu * 1.15, 0, 1)));
            var cx0 = Math.Clamp(0.80 - (easedC * 0.50), 0.02, 0.86);
            if (walkerX0 is { } wx0 && Math.Abs(cx0 - wx0) < MinPersonGap)
            {
                // Steer gently to maintain >= MinPersonGap separation without clipping boxes.
                var right = wx0 + MinPersonGap;
                var left = wx0 - MinPersonGap;
                cx0 = right <= 0.86 ? right : Math.Max(0.02, left);
            }
            if (walkerX0 is null || Math.Abs(cx0 - walkerX0.Value) >= 0.16)
            {
                detections.Add(new Detection("person", Jitter(0.88), cx0, 0.30, cx0 + 0.14, 0.92, CompanionLook, cu > 0.35 && cu < 0.75 ? Posture.Standing : Posture.Sitting));
            }
        }

        var catHere = t % CatPeriodSeconds < CatSeconds;
        if (catHere) detections.Add(new Detection("cat", Jitter(0.85), 0.56, 0.62, 0.70, 0.84, CatLook));
        var dogPhase = t % DogPeriodSeconds;
        var dogHere = dogPhase < DogSeconds;
        if (dogHere)
        {
            var du = dogPhase / DogSeconds;
            var dx0 = Math.Clamp(0.82 - (du * 0.75), 0.02, 0.82);
            // Arc around the sofa cat [0.56..0.70, 0.62..0.84] and mug [0.72..0.76, 0.52..0.58] so boxes do not clip.
            var avoidLift = dx0 is > 0.40 and < 0.80 ? Math.Sin(Math.Clamp((dx0 - 0.40) / 0.40, 0, 1) * Math.PI) * 0.30 : 0;
            var dy0 = Math.Clamp(0.55 - avoidLift, 0.18, 0.55);
            detections.Add(new Detection("dog", Jitter(0.86), dx0, dy0, dx0 + 0.16, dy0 + 0.24, DogLook));
        }
        detections.Add(new Detection("cup", Jitter(0.8), 0.72, 0.52, 0.76, 0.58, MugLook));

        var grid = new float[Columns * Rows];
        foreach (var d in detections.Where(d => d.Label != "cup"))
            Paint(grid, d, d.Label == "person" ? 0.5f : 0.08f);
        for (var i = 0; i < grid.Length; i++) grid[i] = Math.Min(1f, grid[i] + (float)(_random.NextDouble() * 0.01));

        var motion = grid.Average(v => (double)v);
        var luminance = 0.55 + (0.05 * Math.Sin(t / 300));
        int[] palette = walking || companionHere ? [0x3A4A5C, 0xC8A27A, 0xB03A2E, 0x7F8C8D] : [0x3A4A5C, 0xC8A27A, 0x7F8C8D];

        var peopleCount = detections.Count(d => d.Label == "person");
        string? caption = null;
        if (withCaption)
        {
            if (peopleCount >= 2) caption = Captions[6];
            else if (walking) caption = walkPhase > 5 && walkPhase < 8 ? Captions[5] : Captions[_random.Next(0, 2)];
            else if (companionHere) caption = Captions[1];
            else if (dogHere) caption = Captions[2];
            else if (catHere) caption = Captions[3];
            else caption = Captions[4];
        }

        return new SyntheticFrame(new PixelSample(atUtc, motion, luminance, grid, palette), detections, caption);
    }

    /// <summary>
    /// The room's sound at <paramref name="atUtc"/>: a quiet hum, louder while someone walks through, a
    /// line said once per even crossing (edge-triggered so throttled timers never drop it) and a bark
    /// once per dog arrival.
    /// </summary>
    public SyntheticSound Hear(DateTimeOffset atUtc)
    {
        _startUtc ??= atUtc;
        var t = Math.Max(0, (atUtc - _startUtc.Value).TotalSeconds);
        var walkPhase = t % WalkPeriodSeconds;
        var crossing = (int)(t / WalkPeriodSeconds);
        var dogPhase = t % DogPeriodSeconds;
        var dogCycle = (int)(t / DogPeriodSeconds);
        var level = 0.08 + (walkPhase < WalkSeconds ? 0.2 : 0) + (_noise.NextDouble() * 0.03);

        string? speech = null;
        if (crossing % 2 == 0 && walkPhase >= 8 && crossing != _lastSpeechCrossing)
        {
            _lastSpeechCrossing = crossing;
            speech = Lines[crossing / 2 % Lines.Length];
        }

        string? sound = null;
        if (dogPhase >= 1 && dogCycle != _lastDogCycle)
        {
            _lastDogCycle = dogCycle;
            sound = "Dog";
        }

        return new SyntheticSound(Math.Min(1, level + (speech is null ? 0 : 0.3) + (sound is null ? 0 : 0.45)), speech, sound);
    }

    private static float[] Look(params int[] bins)
    {
        var histogram = new float[64];
        foreach (var bin in bins) histogram[bin] += 1f / bins.Length;
        return histogram;
    }

    private double Jitter(double score) => Math.Clamp(score + ((_random.NextDouble() - 0.5) * 0.1), 0, 1);

    private static void Paint(float[] grid, Detection box, float value)
    {
        var c0 = Math.Clamp((int)(box.X0 * Columns), 0, Columns - 1);
        var c1 = Math.Clamp((int)(box.X1 * Columns), 0, Columns - 1);
        var r0 = Math.Clamp((int)(box.Y0 * Rows), 0, Rows - 1);
        var r1 = Math.Clamp((int)(box.Y1 * Rows), 0, Rows - 1);
        for (var r = r0; r <= r1; r++)
            for (var c = c0; c <= c1; c++)
                grid[(r * Columns) + c] = Math.Max(grid[(r * Columns) + c], value);
    }
}
