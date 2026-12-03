namespace PoWatch.Shared.Autonomy;

/// <summary>Discrete call &amp; turn-taking state decoded by the Viterbi beam search (Item 12).</summary>
public enum CallTurnState
{
    Quiet = 0,
    SelfSpeaking = 1,
    RemoteSpeaking = 2,
    CrossTalk = 3,
}

/// <summary>Scalar acoustic-visual observation fed at 1 Hz (never stores raw audio or speech text).</summary>
public readonly record struct CallTurnObservation(
    double NowSeconds,
    double? MicVoicedShare,
    double MouthVelocity,
    double HeadNodEnergy,
    bool LookingAtScreen);

/// <summary>Decoded call &amp; turn-taking snapshot.</summary>
public readonly record struct CallTurnSnapshot(
    CallTurnState State,
    bool InCall,
    int SpeakerTurns,
    double SelfSeconds,
    double RemoteSeconds,
    double CrossTalkSeconds,
    bool VisualOnlyFallback);

/// <summary>
/// Item 12: Beam-Search Acoustic-Visual Call &amp; Turn-Taking Predictor (45 us cap).
/// Runs a width-4 Viterbi decoder over {Quiet, SelfSpeaking, RemoteSpeaking, CrossTalk} fusing
/// mic voicing share, mouth aperture velocity, head-nod micro-motion, and screen gaze, with a
/// deterministic mouth-only fallback when microphone permission is off.
/// </summary>
public sealed class CallTurnViterbiPredictor
{
    public const string ModuleId = "12.CallTurnViterbiPredictor";
    public const double BudgetCapUs = 45.0;
    private const int StateCount = 4;

    // Log transition probabilities biased toward smooth persistence so brief pauses do not flip speaker state.
    private static readonly double[,] LogTransition =
    {
        // To: Quiet, Self, Remote, CrossTalk
        { -0.25, -1.80, -1.80, -3.20 }, // From Quiet
        { -1.40, -0.30, -1.60, -1.70 }, // From SelfSpeaking
        { -1.40, -1.60, -0.30, -1.70 }, // From RemoteSpeaking
        { -2.20, -1.10, -1.10, -0.60 }, // From CrossTalk
    };

    private readonly double[] _logBeam = [0.0, -2.0, -2.0, -3.0];
    private readonly Queue<(double AtSec, CallTurnState State)> _recentWindow = new();
    private CallTurnState _state = CallTurnState.Quiet;
    private CallTurnState _lastSpeaker = CallTurnState.Quiet;
    private double _lastStepSec = double.NaN;
    private int _turns;
    private double _selfSec;
    private double _remoteSec;
    private double _crossTalkSec;

    public CallTurnState State => _state;

    public CallTurnSnapshot Step(in CallTurnObservation obs)
    {
        var dt = double.IsNaN(_lastStepSec) ? 1.0 : Math.Clamp(obs.NowSeconds - _lastStepSec, 0.0, 2.0);
        _lastStepSec = obs.NowSeconds;

        var visualOnly = obs.MicVoicedShare is null;
        var mouthMoving = Math.Clamp(obs.MouthVelocity, 0.0, 1.0);
        var nod = Math.Clamp(obs.HeadNodEnergy, 0.0, 1.0);
        var gaze = obs.LookingAtScreen ? 1.0 : 0.0;

        var emission = new double[StateCount];
        if (visualOnly)
        {
            // Deterministic mouth-only fallback when mic is off: cannot detect remote-only speaking.
            emission[(int)CallTurnState.Quiet] = Math.Log(Math.Clamp(1.0 - mouthMoving, 0.05, 0.99));
            emission[(int)CallTurnState.SelfSpeaking] = Math.Log(Math.Clamp(0.10 + (0.85 * mouthMoving), 0.05, 0.99));
            emission[(int)CallTurnState.RemoteSpeaking] = -6.0;
            emission[(int)CallTurnState.CrossTalk] = -6.0;
        }
        else
        {
            var voiced = Math.Clamp(obs.MicVoicedShare!.Value, 0.0, 1.0);
            var pQuiet = Math.Clamp((1.0 - voiced) * (1.0 - (0.5 * mouthMoving)), 0.03, 0.98);
            var pSelf = Math.Clamp(voiced * (0.25 + (0.75 * mouthMoving)), 0.03, 0.98);
            var pRemote = Math.Clamp(voiced * (1.0 - mouthMoving) * (0.45 + (0.30 * gaze) + (0.25 * nod)), 0.03, 0.98);
            var pCross = Math.Clamp(voiced * mouthMoving * (0.35 + (0.35 * nod)), 0.02, 0.95);

            emission[(int)CallTurnState.Quiet] = Math.Log(pQuiet);
            emission[(int)CallTurnState.SelfSpeaking] = Math.Log(pSelf);
            emission[(int)CallTurnState.RemoteSpeaking] = Math.Log(pRemote);
            emission[(int)CallTurnState.CrossTalk] = Math.Log(pCross);
        }

        // Width-4 Viterbi dynamic step with log-space max-normalization to prevent underflow.
        var nextBeam = new double[StateCount];
        var bestLog = double.NegativeInfinity;
        var bestState = 0;

        for (var to = 0; to < StateCount; to++)
        {
            var bestPrev = double.NegativeInfinity;
            for (var from = 0; from < StateCount; from++)
            {
                var score = _logBeam[from] + LogTransition[from, to] + emission[to];
                if (score > bestPrev) bestPrev = score;
            }

            nextBeam[to] = bestPrev;
            if (bestPrev > bestLog)
            {
                bestLog = bestPrev;
                bestState = to;
            }
        }

        for (var i = 0; i < StateCount; i++) _logBeam[i] = nextBeam[i] - bestLog;

        _state = (CallTurnState)bestState;
        if (_state == CallTurnState.SelfSpeaking) _selfSec += dt;
        else if (_state == CallTurnState.RemoteSpeaking) _remoteSec += dt;
        else if (_state == CallTurnState.CrossTalk) _crossTalkSec += dt;

        if (_state is CallTurnState.SelfSpeaking or CallTurnState.RemoteSpeaking)
        {
            if (_lastSpeaker is CallTurnState.SelfSpeaking or CallTurnState.RemoteSpeaking && _lastSpeaker != _state)
            {
                _turns++;
            }

            _lastSpeaker = _state;
        }

        _recentWindow.Enqueue((obs.NowSeconds, _state));
        while (_recentWindow.Count > 0 && obs.NowSeconds - _recentWindow.Peek().AtSec > 180.0)
        {
            _recentWindow.Dequeue();
        }

        int recentSelf = 0, recentRemote = 0;
        foreach (var item in _recentWindow)
        {
            if (item.State is CallTurnState.SelfSpeaking or CallTurnState.CrossTalk) recentSelf++;
            if (item.State is CallTurnState.RemoteSpeaking or CallTurnState.CrossTalk) recentRemote++;
        }

        var inCall = !visualOnly && recentSelf >= 6 && recentRemote >= 6;
        return new CallTurnSnapshot(
            _state,
            inCall,
            _turns,
            Math.Round(_selfSec, 1),
            Math.Round(_remoteSec, 1),
            Math.Round(_crossTalkSec, 1),
            visualOnly);
    }
}
