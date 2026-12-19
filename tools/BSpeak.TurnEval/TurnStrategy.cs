using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval;

/// <summary>
/// A strategy that also decides when the floor opens (when an agent may start speaking), separately from when a
/// transcript ships. Strategies that do not implement it get today's room rule, <see cref="GapFloor"/>.
/// </summary>
public interface IFloorStrategy : IEndpointingStrategy
{
    /// <summary>True when the floor opened at the end of the window the last <see cref="IEndpointingStrategy.Process"/> call handled.</summary>
    bool FloorOpened { get; }
}

/// <summary>A strategy that runs an end-of-turn model, so the harness can report its CPU cost.</summary>
public interface ICountsModelCalls
{
    long ModelCalls { get; }
}

/// <summary>
/// Hears whether the speaker sounds finished, given the audio from window <c>start</c> (inclusive) to window
/// <c>end</c> (exclusive) of the audio the strategy was fed. Only the last 8 s matter to Smart Turn.
/// </summary>
public interface ITurnEndScorer
{
    float Probability(int startWindow, int endWindow);
}

/// <summary>
/// Knobs of the strategies in this file, set with <c>--set</c> or <c>--sweep</c> like any <see cref="AudioOptions"/>
/// property. Durations are milliseconds of silence (windows below the onset threshold since the last speech).
/// </summary>
public sealed class TurnOptions
{
    /// <summary>Today's room rule: the floor opens this long after you stop speaking (a commit or an abandoned onset).</summary>
    public int FloorGapMs { get; set; } = 700;

    /// <summary>Silence before the first Smart Turn check.</summary>
    public int SmartSilenceMs { get; set; } = 300;

    /// <summary>While Smart Turn says "not done" and the silence goes on, ask again this often.</summary>
    public int SmartRecheckMs { get; set; } = 300;

    /// <summary>The same for the ship checks only; 0 uses <see cref="SmartRecheckMs"/>, and a value past <see cref="ShipCapMs"/> asks once.</summary>
    public int ShipRecheckMs { get; set; }

    /// <summary>Ship (commit) when Smart Turn's probability reaches this.</summary>
    public float ShipThreshold { get; set; } = 0.5f;

    /// <summary>Ship anyway once the silence reaches this.</summary>
    public int ShipCapMs { get; set; } = 2000;

    /// <summary>Smart Turn never ships before this much silence, however early it was asked (<see cref="SmartSilenceMs"/>); 0 ships at the check.</summary>
    public int ShipMinSilenceMs { get; set; }

    /// <summary>
    /// What the transcript started during the pause must look like before Smart Turn may ship: 0 does not read it, 1
    /// needs it to end a sentence, 2 also refuses one whose last word leaves something open ("and", "so", "um"). The ship
    /// waits until the text is there, for as long as Whisper really took.
    /// </summary>
    public int ShipText { get; set; }

    /// <summary>Quiet before that transcription starts (<see cref="AudioOptions.TranscribeAfterSilenceMs"/> in production).</summary>
    public int EagerStartMs { get; set; } = 200;

    /// <summary>Open the floor when Smart Turn's probability reaches this.</summary>
    public float FloorThreshold { get; set; } = 0.5f;

    /// <summary>Open the floor anyway once the silence reaches this.</summary>
    public int FloorCapMs { get; set; } = 2000;

    /// <summary>
    /// 0: the Smart Turn floor may open at the ship. Above 0: never before this much silence, so Smart Turn can only
    /// hold the floor longer than a plain silence rule would, never open it sooner (checks at this mark, then every
    /// <see cref="SmartRecheckMs"/>).
    /// </summary>
    public int FloorMinSilenceMs { get; set; }

    /// <summary>
    /// False: <see cref="FloorCapMs"/> is silence since the last voiced window, so a brief sound above the onset
    /// threshold starts it over. True: the cap runs on the clock from where the silence stood at the ship (the last
    /// voiced window before the commit), so noise after the ship cannot extend it; only a new ship (you carried on)
    /// does. Without noise the two open the floor at the same moment.
    /// </summary>
    public bool FloorCapFromShip { get; set; }

    /// <summary>
    /// 0 cuts an utterance at <see cref="AudioOptions.MaxUtteranceSeconds"/> as today. Above 0, an utterance past the cap
    /// is cut at the first pause this long instead (or at twice the cap, whichever comes first).
    /// </summary>
    public int CapPauseMs { get; set; }

    /// <summary>Scoring, not the strategy: a fragment continued within this many seconds (and before the floor opens) is repaired.</summary>
    public double RepairWindowSeconds { get; set; } = 3.0;
}

/// <summary>
/// The room's floor rule today: once you stop (a commit, or an onset abandoned as too short), the floor opens
/// <see cref="TurnOptions.FloorGapMs"/> later unless you started speaking again (an announced onset) first. It only
/// opens when something shipped since it last opened, since otherwise no agent has anything to answer.
/// </summary>
public sealed class GapFloor(int gapMs)
{
    private readonly int _gapFrames = Frames(gapMs);
    private bool _pending;
    private bool _userSpeaking;
    private int _stoppedAt;
    private int _index = -1;

    public static int Frames(int ms) => Math.Max(1, (int)Math.Round(ms / (Replay.WindowSeconds * 1000)));

    /// <summary>Feeds what the endpointer said about one window; returns true when the floor opens at its end.</summary>
    public bool Observe(EndpointResult result)
    {
        _index++;
        switch (result.Kind)
        {
            case EndpointKind.Onset: _userSpeaking = true; break;
            case EndpointKind.Committed: _userSpeaking = false; _stoppedAt = _index; _pending = true; break;
            case EndpointKind.Abandoned: _userSpeaking = false; _stoppedAt = _index; break;
        }
        if (!_pending || _userSpeaking || _index - _stoppedAt < _gapFrames) return false;
        _pending = false;
        return true;
    }
}

/// <summary>How a <see cref="TurnStrategy"/> decides to ship the transcript.</summary>
public enum ShipRule
{
    /// <summary>After <see cref="AudioOptions.EndOfTurnSilenceMs"/> of silence, as today.</summary>
    Silence,

    /// <summary>When Smart Turn says done (checked from <see cref="TurnOptions.SmartSilenceMs"/>), or at <see cref="TurnOptions.ShipCapMs"/>.</summary>
    SmartTurn,
}

/// <summary>How a <see cref="TurnStrategy"/> decides to open the floor.</summary>
public enum FloorRule
{
    /// <summary><see cref="GapFloor"/>: a fixed gap after the commit, as today.</summary>
    Gap,

    /// <summary>After a ship, when Smart Turn says done, or once the silence reaches <see cref="TurnOptions.FloorCapMs"/>.</summary>
    SmartTurn,
}

/// <summary>
/// The endpointer with the two decisions separated. Voice tracking is <see cref="Endpointer"/>'s, window for window
/// (onset, offset, pre-roll, minimum speech, length cap), so with <see cref="ShipRule.Silence"/>, <see cref="FloorRule.Gap"/>
/// and no <see cref="TurnOptions.CapPauseMs"/> it commits exactly where the production endpointer does.
/// <para>
/// Smart Turn hears "the turn so far": the audio from the onset (with pre-roll) of the first utterance since the floor
/// last opened, up to and including the current window. Utterances you resume before the floor opens belong to the
/// same turn. It only ever sees audio up to the window being processed.
/// </para>
/// </summary>
public sealed class TurnStrategy : IFloorStrategy, ICountsModelCalls
{
    private enum State { Idle, Speaking, Trailing }

    private readonly ShipRule _ship;
    private readonly FloorRule _floor;
    private readonly ITurnEndScorer? _scorer;
    private readonly float _onset, _offset, _shipThreshold, _floorThreshold;
    private readonly int _onsetFrames, _minSpeechFrames, _endFrames, _preRollFrames, _maxFrames;
    private readonly int _firstCheckFrames, _recheckFrames, _shipRecheckFrames, _shipMinFrames, _shipCapFrames, _floorCapFrames, _capPauseFrames, _floorMinFrames;
    private readonly int _eagerFrames, _shipText;
    private readonly IEagerTranscripts? _texts;
    private int _quietBelowOffset;
    private bool _heardDone;
    private EagerText? _text;
    private double _textReadyAt;
    private readonly GapFloor? _gapFloor;
    private readonly bool _capFromShip;

    private State _state = State.Idle;
    private int _index = -1;
    private int _idleFrames;
    private int _segmentStart;
    private int _speechFrames, _silenceFrames;
    private bool _announced;
    private bool _pastCap;

    // Floor state (smart floor only).
    private int _turnStart = -1;
    private bool _pending;
    private bool _userSpeaking;
    private int _quietFrames;
    private int _capFrom;

    private (int Start, int End) _lastAsked = (-1, -1);
    private float _lastAnswer;

    public TurnStrategy(AudioOptions o, TurnOptions t, ShipRule ship, FloorRule floor, ITurnEndScorer? scorer, IEagerTranscripts? texts = null)
    {
        if (ship == ShipRule.SmartTurn && t.ShipText > 0 && texts is null)
            throw new ArgumentException("ShipText needs transcripts (is the Whisper model present?).");
        _texts = texts;
        _shipText = t.ShipText;
        _eagerFrames = GapFloor.Frames(t.EagerStartMs);
        if ((ship == ShipRule.SmartTurn || floor == FloorRule.SmartTurn) && scorer is null)
            throw new ArgumentException("A Smart Turn rule needs a scorer (is the Smart Turn model present?).");
        _ship = ship;
        _floor = floor;
        _scorer = scorer;
        _onset = o.OnsetThreshold;
        _offset = o.OffsetThreshold;
        _onsetFrames = GapFloor.Frames(o.OnsetMs);
        _minSpeechFrames = GapFloor.Frames(o.MinSpeechMs);
        _endFrames = GapFloor.Frames(o.EndOfTurnSilenceMs);
        _preRollFrames = GapFloor.Frames(o.PreRollMs);
        _maxFrames = GapFloor.Frames(o.MaxUtteranceSeconds * 1000);
        _shipThreshold = t.ShipThreshold;
        _floorThreshold = t.FloorThreshold;
        _firstCheckFrames = GapFloor.Frames(t.SmartSilenceMs);
        _recheckFrames = GapFloor.Frames(t.SmartRecheckMs);
        _shipRecheckFrames = t.ShipRecheckMs > 0 ? GapFloor.Frames(t.ShipRecheckMs) : _recheckFrames;
        _shipMinFrames = t.ShipMinSilenceMs > 0 ? GapFloor.Frames(t.ShipMinSilenceMs) : 0;
        _shipCapFrames = GapFloor.Frames(t.ShipCapMs);
        _floorCapFrames = GapFloor.Frames(t.FloorCapMs);
        _capPauseFrames = t.CapPauseMs > 0 ? GapFloor.Frames(t.CapPauseMs) : 0;
        _floorMinFrames = t.FloorMinSilenceMs > 0 ? GapFloor.Frames(t.FloorMinSilenceMs) : 0;
        _capFromShip = t.FloorCapFromShip;
        if (floor == FloorRule.Gap) _gapFloor = new GapFloor(t.FloorGapMs);
    }

    public bool FloorOpened { get; private set; }
    public long ModelCalls { get; private set; }

    public EndpointResult Process(float[] window, float probability)
    {
        _index++;
        _quietBelowOffset = probability >= _offset ? 0 : _quietBelowOffset + 1;
        if (_quietBelowOffset == 0) _text = null;
        if (_state != State.Trailing) _heardDone = false;
        var result = Step(probability);
        FloorOpened = _gapFloor is not null ? _gapFloor.Observe(result) : SmartFloor(result, probability);
        if (FloorOpened) _turnStart = _state == State.Idle ? -1 : _segmentStart;
        return result;
    }

    private EndpointResult Step(float probability)
    {
        switch (_state)
        {
            case State.Idle:
                if (probability >= _onset)
                {
                    _state = State.Speaking;
                    _segmentStart = _index - Math.Min(_idleFrames, _preRollFrames);
                    if (_turnStart < 0) _turnStart = _segmentStart;
                    _speechFrames = 1;
                    _silenceFrames = 0;
                    _announced = false;
                    _pastCap = false;
                    return MaybeAnnounce();
                }
                _idleFrames++;
                return EndpointResult.None;

            case State.Speaking:
                if (probability < _offset) { _state = State.Trailing; _silenceFrames = 1; }
                else _speechFrames++;
                if (SegmentFrames >= _maxFrames && Cap()) return Finish();
                return MaybeAnnounce();

            default: // Trailing
                if (probability >= _onset)
                {
                    _state = State.Speaking;
                    _speechFrames++;
                    _silenceFrames = 0;
                    return MaybeAnnounce();
                }
                _silenceFrames++;
                if (SegmentFrames >= _maxFrames && Cap()) return Finish();
                if (_pastCap && _silenceFrames >= _capPauseFrames) return Finish();
                return ShouldShip() ? Finish() : EndpointResult.None;
        }
    }

    private int SegmentFrames => _index - _segmentStart + 1;

    /// <summary>True when the length cap cuts now; with <see cref="TurnOptions.CapPauseMs"/>, only at twice the cap.</summary>
    private bool Cap()
    {
        if (_capPauseFrames == 0) return true;
        _pastCap = true;
        return SegmentFrames >= 2 * _maxFrames;
    }

    private bool ShouldShip()
    {
        // Too little speech to ship: end it the way the endpointer does, so it is dropped or abandoned at the same point.
        if (_ship == ShipRule.Silence || !_announced || _speechFrames < _minSpeechFrames) return _silenceFrames >= _endFrames;
        if (_silenceFrames >= _shipCapFrames) return true;
        if (_silenceFrames >= _firstCheckFrames && (_silenceFrames - _firstCheckFrames) % _shipRecheckFrames == 0)
            _heardDone = Ask() >= _shipThreshold;
        return TextComplete() && _heardDone && _silenceFrames >= _shipMinFrames;
    }

    /// <summary>The eager transcript is there by now and ends a sentence (see <see cref="TurnOptions.ShipText"/>); true when the rule does not read it.</summary>
    private bool TextComplete()
    {
        if (_shipText == 0) return true;
        if (_text is null && _quietBelowOffset >= _eagerFrames)
        {
            _text = _texts!.Get(_segmentStart, _index + 1, Math.Max(SegmentFrames, Math.Min(_maxFrames, SegmentFrames + _endFrames - _silenceFrames)));
            _textReadyAt = _index + _text.Ms / (Replay.WindowSeconds * 1000);
        }
        return _text is { } text && _index >= _textReadyAt && EndsThought(text.Text, _shipText >= 2);
    }

    private static readonly HashSet<string> OpenWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "but", "or", "so", "because", "cause", "then", "if", "when", "while", "that", "which", "who", "with", "to", "of", "for",
        "the", "a", "an", "in", "on", "at", "from", "by", "as", "like", "um", "uh", "er", "erm", "hmm", "well", "also", "is", "are", "was",
        "i", "we", "it's", "i'm", "my", "your", "our", "maybe", "actually", "basically", "know", "mean",
    };

    /// <summary>The text ends a sentence, and (<paramref name="strict"/>) not on a word that leaves the thought open.</summary>
    public static bool EndsThought(string text, bool strict)
    {
        if (!EarlyEnd.EndsSentence(text)) return false;
        if (!strict) return true;
        var last = text.TrimEnd('.', '?', '!', ' ').Split(' ')[^1].Trim(',', '"', '\'');
        return !OpenWords.Contains(last);
    }

    private bool IsCheckPoint(int silence) => silence >= _firstCheckFrames && (silence - _firstCheckFrames) % _recheckFrames == 0;

    /// <summary>Smart Turn on the turn so far, ending with the current window. Repeated questions are not asked twice.</summary>
    private float Ask()
    {
        var start = _turnStart >= 0 ? _turnStart : _segmentStart;
        var key = (start, _index + 1);
        if (key == _lastAsked) return _lastAnswer;
        ModelCalls++;
        _lastAsked = key;
        _lastAnswer = _scorer!.Probability(start, _index + 1);
        return _lastAnswer;
    }

    /// <summary>
    /// The floor opens only after something shipped, while you are not speaking (no announced onset), when Smart Turn
    /// says done at a check point (or at the ship itself), or once the silence reaches the floor cap. The silence count
    /// is the endpointer's: windows below the onset threshold since the last speech, carried on after the ship. With
    /// <see cref="TurnOptions.FloorCapFromShip"/> the cap instead counts on the clock from where that silence stood at
    /// the ship.
    /// </summary>
    private bool SmartFloor(EndpointResult result, float probability)
    {
        _quietFrames = _state == State.Speaking || probability >= _onset ? 0 : _quietFrames + 1;
        var shippedNow = false;
        switch (result.Kind)
        {
            case EndpointKind.Onset: _userSpeaking = true; break;
            case EndpointKind.Committed: _userSpeaking = false; _pending = true; shippedNow = true; _capFrom = _index - _quietFrames; break;
            case EndpointKind.Abandoned: _userSpeaking = false; break;
        }
        if (!_pending || _userSpeaking) return false;
        var capped = _capFromShip ? _index - _capFrom >= _floorCapFrames : _quietFrames >= _floorCapFrames;
        var check = _floorMinFrames == 0
            ? shippedNow ? _quietFrames >= _firstCheckFrames : IsCheckPoint(_quietFrames)
            : _quietFrames >= _floorMinFrames && (shippedNow || (_quietFrames - _floorMinFrames) % _recheckFrames == 0);
        if (capped || (check && Ask() >= _floorThreshold))
        {
            _pending = false;
            return true;
        }
        return false;
    }

    private EndpointResult MaybeAnnounce()
    {
        if (_announced || _speechFrames < _onsetFrames) return EndpointResult.None;
        _announced = true;
        return new EndpointResult(EndpointKind.Onset);
    }

    private EndpointResult Finish()
    {
        var announced = _announced;
        var enough = _speechFrames >= _minSpeechFrames;
        var frames = SegmentFrames;
        _state = State.Idle;
        _idleFrames = 0;
        _speechFrames = 0;
        _silenceFrames = 0;
        _announced = false;
        _pastCap = false;
        if (!announced) return EndpointResult.None;
        if (!enough) return new EndpointResult(EndpointKind.Abandoned);
        // Only the length matters to the harness; production would carry the samples.
        return new EndpointResult(EndpointKind.Committed, new float[frames * Endpointer.WindowSamples]);
    }
}
