using PoWatch.Shared.Models;

namespace PoWatch.Shared.Services;

/// <summary>What one face frame says about the person at the desk (<see cref="DeskHabits.OnFace"/>).</summary>
/// <param name="LookingAtScreen">Head and irises toward the screen, eyes open (<see cref="FaceFrameMetrics.LookingAtScreen"/>).</param>
/// <param name="TooClose">The face is closer than a comfortable screen distance (<see cref="FaceFrameMetrics.DistanceBand"/>).</param>
/// <param name="PitchDeg">Head pitch in degrees; positive is looking down.</param>
/// <param name="EyesClosed">Eyes closed this frame (a blink, or drooping lids).</param>
/// <param name="MouthOpen">Lip gap as a share of face height; it moves while talking.</param>
public readonly record struct DeskFrame(bool LookingAtScreen, bool TooClose, double PitchDeg, bool EyesClosed, double MouthOpen);

/// <summary>
/// The desk habits of the person in front of the camera over one session: focus time and the longest
/// focused stretch, time too close to the screen, time with the head down (neck strain), tiredness from
/// yawns and drooping eyelids, and talking time with calls. Fed by the face landmarks (~2 frames a second),
/// the face blendshapes (jaw open) and the microphone's voiced share each second. Everything is a running
/// total in memory for this session only; nothing is stored or sent (like BodyReadings, ADR 0003).
/// Times are seconds on any steadily increasing clock. One instance per session: not thread-safe.
/// </summary>
public sealed class DeskHabits
{
    /// <summary>A gap longer than this between two frames (a hidden tab, nobody in view) is not counted as time.</summary>
    public const double MaxStepSeconds = 2;

    /// <summary>Looking away for less than this does not end a focused stretch (a glance at the keyboard).</summary>
    public const double FocusGraceSeconds = 10;

    /// <summary>Head pitched down this far or more reads as head down.</summary>
    public const double HeadDownDegrees = 18;

    /// <summary>Too close or head down for this long, without a break, raises the nudge.</summary>
    public const double TooCloseNudgeSeconds = 30;
    public const double HeadDownNudgeSeconds = 120;

    /// <summary>Jaw open this wide (blendshape, 0–1) for <see cref="YawnSeconds"/> is a yawn.</summary>
    public const double YawnJawOpen = 0.5;
    public const double YawnSeconds = 1.5;

    /// <summary>Tiredness looks back this far: yawns in the last 15 minutes, eyelids in the last 5.</summary>
    public const double YawnWindowSeconds = 900;
    public const double EyesWindowSeconds = 300;

    /// <summary>Eyes closed for this share of the last five minutes (PERCLOS) reads as tired; awake is a few percent.</summary>
    public const double TiredEyesClosedShare = 0.15;
    public const int TiredYawns = 2;

    /// <summary>A second whose microphone was voiced for at least this share counts as speech.</summary>
    public const double VoicedSecondShare = 0.3;

    /// <summary>Speech while your mouth moved within this long counts as you talking.</summary>
    public const double MouthRecentSeconds = 1.5;

    /// <summary>A call: in the last <see cref="CallWindowSeconds"/>, at least this much of you and of others talking.</summary>
    public const double CallWindowSeconds = 180;
    public const double CallMinEachSeconds = 20;

    private double? _lastFaceAt;
    private double? _lastSoundAt;
    private double _focusRunStart = double.NaN;
    private double _lastFocusAt = double.NaN;
    private double _tooCloseSince = double.NaN;
    private double _headDownSince = double.NaN;
    private double _jawOpenSince = double.NaN;
    private bool _yawnCounted;
    private double _lastMouthMoveAt = double.NegativeInfinity;
    private readonly Queue<double> _mouth = new();
    private readonly Queue<(double At, bool Closed)> _eyes = new();
    private readonly Queue<double> _yawnTimes = new();
    private readonly Queue<(double At, bool You)> _speech = new();
    private bool _inCall;

    /// <summary>Seconds a face was in front of the camera.</summary>
    public double PresentSeconds { get; private set; }

    /// <summary>Seconds of those looking at the screen.</summary>
    public double FocusSeconds { get; private set; }

    /// <summary>The longest focused stretch, glances shorter than <see cref="FocusGraceSeconds"/> included.</summary>
    public double LongestFocusSeconds { get; private set; }

    /// <summary>How long the current focused stretch has run; zero when not focused.</summary>
    public double FocusNowSeconds { get; private set; }

    public double TooCloseSeconds { get; private set; }

    /// <summary>How long the face has been too close without a break; zero when it is not.</summary>
    public double TooCloseNowSeconds { get; private set; }

    public double HeadDownSeconds { get; private set; }
    public double HeadDownNowSeconds { get; private set; }

    public int Yawns { get; private set; }

    /// <summary>Yawns in the last <see cref="YawnWindowSeconds"/>.</summary>
    public int RecentYawns => _yawnTimes.Count;

    /// <summary>Share of face frames in the last five minutes with the eyes closed; null before a minute of frames.</summary>
    public double? EyesClosedShare => _eyes.Count < 60 ? null : (double)_eyes.Count(e => e.Closed) / _eyes.Count;

    /// <summary>Recent yawns or drooping eyelids say the person is tired.</summary>
    public bool Tired => RecentYawns >= TiredYawns || EyesClosedShare >= TiredEyesClosedShare;

    /// <summary>When the person last became tired this session (seconds on the caller's clock); null if not tired now.</summary>
    public double? TiredSince { get; private set; }

    /// <summary>Seconds the microphone heard speech while this person's mouth moved, and while it did not.</summary>
    public double TalkingSeconds { get; private set; }
    public double OthersTalkingSeconds { get; private set; }

    /// <summary>A conversation is going on: both this person and others have talked in the last three minutes.</summary>
    public bool InCall => _inCall;

    /// <summary>Conversations started this session, and seconds spent in them.</summary>
    public int Calls { get; private set; }
    public double CallSeconds { get; private set; }

    /// <summary>Focus and talking shares per minute, for the session timeline.</summary>
    public MinuteSeries FocusMinutes { get; } = new();
    public MinuteSeries TalkingMinutes { get; } = new();

    /// <summary>Whether any face has been read this session.</summary>
    public bool HasFace => PresentSeconds > 0;

    /// <summary>
    /// Compact numeric snapshot for opted-in Journal history; null when no face has been read yet.
    /// Captures only mechanical focus, distance, head-pitch and talking durations.
    /// </summary>
    public DeskSummaryDto? ToSummary() => !HasFace
        ? null
        : new DeskSummaryDto
        {
            PresentSeconds = Math.Round(PresentSeconds, 1),
            FocusSeconds = Math.Round(FocusSeconds, 1),
            LongestFocusSeconds = Math.Round(LongestFocusSeconds, 1),
            TooCloseSeconds = Math.Round(TooCloseSeconds, 1),
            HeadDownSeconds = Math.Round(HeadDownSeconds, 1),
            TalkingSeconds = Math.Round(TalkingSeconds, 1),
            OthersTalkingSeconds = Math.Round(OthersTalkingSeconds, 1),
            Calls = Calls,
            CallSeconds = Math.Round(CallSeconds, 1),
            FocusMinutes = [.. FocusMinutes.Points.Select(v => Math.Round(v, 3))]
        };

    /// <summary>One face frame of the person at the desk, at <paramref name="seconds"/>.</summary>
    public void OnFace(double seconds, DeskFrame frame)
    {
        var dt = Step(ref _lastFaceAt, seconds);

        // Mouth movement: the lip gap swings while talking (FaceReadings' rule, over the last six frames).
        _mouth.Enqueue(frame.MouthOpen);
        if (_mouth.Count > 6) _mouth.Dequeue();
        if (_mouth.Count >= 3 && _mouth.Average() > 0.035 && _mouth.Max() - _mouth.Min() > 0.025) _lastMouthMoveAt = seconds;

        _eyes.Enqueue((seconds, frame.EyesClosed));
        while (_eyes.Count > 0 && seconds - _eyes.Peek().At > EyesWindowSeconds) _eyes.Dequeue();
        UpdateTired(seconds);

        if (dt is not { } step)
        {
            // A fresh start after a gap: runs that needed the person here do not carry over.
            _tooCloseSince = _headDownSince = double.NaN;
            TooCloseNowSeconds = HeadDownNowSeconds = 0;
            if (seconds - _lastFocusAt > FocusGraceSeconds) EndFocusRun();
            if (frame.LookingAtScreen) StartOrKeepFocus(seconds);
            return;
        }

        PresentSeconds += step;
        if (frame.LookingAtScreen)
        {
            FocusSeconds += step;
            StartOrKeepFocus(seconds);
        }
        else if (seconds - _lastFocusAt > FocusGraceSeconds)
        {
            EndFocusRun();
        }
        FocusNowSeconds = double.IsNaN(_focusRunStart) ? 0 : _lastFocusAt - _focusRunStart;
        LongestFocusSeconds = Math.Max(LongestFocusSeconds, FocusNowSeconds);
        FocusMinutes.Add(frame.LookingAtScreen ? 1 : 0, seconds);

        if (frame.TooClose)
        {
            TooCloseSeconds += step;
            if (double.IsNaN(_tooCloseSince)) _tooCloseSince = seconds - step;
            TooCloseNowSeconds = seconds - _tooCloseSince;
        }
        else
        {
            _tooCloseSince = double.NaN;
            TooCloseNowSeconds = 0;
        }

        if (frame.PitchDeg >= HeadDownDegrees)
        {
            HeadDownSeconds += step;
            if (double.IsNaN(_headDownSince)) _headDownSince = seconds - step;
            HeadDownNowSeconds = seconds - _headDownSince;
        }
        else
        {
            _headDownSince = double.NaN;
            HeadDownNowSeconds = 0;
        }
    }

    /// <summary>The face's jaw-open blendshape (0–1) at <paramref name="seconds"/>: a long, wide one is a yawn.</summary>
    public void OnJaw(double seconds, double jawOpen)
    {
        if (jawOpen >= YawnJawOpen)
        {
            if (double.IsNaN(_jawOpenSince)) _jawOpenSince = seconds;
            if (!_yawnCounted && seconds - _jawOpenSince >= YawnSeconds)
            {
                _yawnCounted = true;
                Yawns++;
                _yawnTimes.Enqueue(seconds);
            }
        }
        else
        {
            _jawOpenSince = double.NaN;
            _yawnCounted = false;
        }
        UpdateTired(seconds);
    }

    /// <summary>One second of microphone: the share of it that sounded like a voice (0–1).</summary>
    public void OnSound(double seconds, double voicedShare)
    {
        var dt = Step(ref _lastSoundAt, seconds) ?? 1;
        var you = false;
        if (voicedShare >= VoicedSecondShare)
        {
            you = seconds - _lastMouthMoveAt <= MouthRecentSeconds;
            if (you) TalkingSeconds += dt;
            else OthersTalkingSeconds += dt;
            _speech.Enqueue((seconds, you));
        }
        TalkingMinutes.Add(voicedShare >= VoicedSecondShare && you ? 1 : 0, seconds);

        while (_speech.Count > 0 && seconds - _speech.Peek().At > CallWindowSeconds) _speech.Dequeue();
        var mine = _speech.Count(s => s.You);
        var theirs = _speech.Count - mine;
        var inCall = mine >= CallMinEachSeconds && theirs >= CallMinEachSeconds;
        if (inCall && !_inCall) Calls++;
        // The call keeps going while anyone still talks; it ends once the window has gone quiet.
        _inCall = inCall || (_inCall && _speech.Count > 0);
        if (_inCall) CallSeconds += dt;
    }

    private void StartOrKeepFocus(double seconds)
    {
        if (double.IsNaN(_focusRunStart)) _focusRunStart = seconds;
        _lastFocusAt = seconds;
    }

    private void EndFocusRun()
    {
        _focusRunStart = double.NaN;
        FocusNowSeconds = 0;
    }

    private void UpdateTired(double seconds)
    {
        while (_yawnTimes.Count > 0 && seconds - _yawnTimes.Peek() > YawnWindowSeconds) _yawnTimes.Dequeue();
        if (!Tired) TiredSince = null;
        else TiredSince ??= seconds;
    }

    /// <summary>Seconds since the last call on this clock, or null when that gap is too long to count.</summary>
    private static double? Step(ref double? last, double seconds)
    {
        var previous = last;
        last = seconds;
        if (previous is not { } before) return null;
        var dt = seconds - before;
        return dt is > 0 and <= MaxStepSeconds ? dt : null;
    }
}
