namespace BSpeak.Infrastructure.Audio;

public enum EndpointKind { None, Onset, Committed, Abandoned, Confirmed }

/// <param name="Audio">The utterance audio at 16 kHz, for <see cref="EndpointKind.Committed"/>.</param>
/// <param name="EarlyAfterMs">For a commit that <see cref="EarlyEnd"/> decided: the silence it came after. Null when the silence (or the length cap) ended the turn.</param>
public readonly record struct EndpointResult(EndpointKind Kind, float[]? Audio = null, int? EarlyAfterMs = null)
{
    public static readonly EndpointResult None = new(EndpointKind.None);
}

/// <summary>
/// Turns per-window voice probabilities into turn boundaries. Speech that lasts <c>OnsetMs</c> announces
/// <see cref="EndpointKind.Onset"/> (you may have started talking). Once it has lasted <c>MinSpeechMs</c> it is
/// <see cref="EndpointKind.Confirmed"/>: the turn can no longer be dropped as noise, so a barge-in may now stop an
/// agent for good. Pauses shorter than the end-of-turn silence stay in the same utterance. When the turn ends it is
/// either <see cref="EndpointKind.Committed"/> with its audio, or <see cref="EndpointKind.Abandoned"/> when it was too
/// short to be speech, so the room can close the turn it opened and undo what the onset began. Every announced turn
/// ends in exactly one of the two. A committed turn was confirmed first, unless it ended in the very window its speech
/// reached <c>MinSpeechMs</c> (only possible when <c>OnsetMs</c> is at least <c>MinSpeechMs</c>, or at the utterance
/// length cap), so a consumer should treat a commit as confirming its turn too.
/// </summary>
public sealed class Endpointer
{
    public const int WindowSamples = 512;
    private const double WindowMs = WindowSamples / 16.0;

    private enum State { Idle, Speaking, Trailing }

    private readonly float _onset, _offset;
    private readonly int _onsetFrames, _minSpeechFrames, _endFrames, _preRollFrames, _maxFrames;
    private readonly Queue<float[]> _preRoll = new();
    private List<float[]> _segment = [];
    private State _state = State.Idle;
    private int _speechFrames;
    private int _silenceFrames;
    private bool _announced, _confirmed;

    public Endpointer(AudioOptions o)
    {
        _onset = o.OnsetThreshold;
        _offset = o.OffsetThreshold;
        _onsetFrames = Frames(o.OnsetMs);
        _minSpeechFrames = Frames(o.MinSpeechMs);
        _endFrames = Frames(o.EndOfTurnSilenceMs);
        _preRollFrames = Frames(o.PreRollMs);
        _maxFrames = Frames(o.MaxUtteranceSeconds * 1000);
    }

    /// <summary>Windows in this many milliseconds, as every turn rule rounds them (at least one).</summary>
    public static int Frames(int ms) => Math.Max(1, (int)Math.Round(ms / WindowMs));

    /// <summary>After the last <see cref="Process"/>: inside speech (not trailing in a pause, not idle).</summary>
    public bool Speaking => _state == State.Speaking;

    /// <summary>After the last <see cref="Process"/>: windows in the current segment, pre-roll included; 0 when idle.</summary>
    public int SegmentWindows => _state == State.Idle ? 0 : _segment.Count;

    /// <summary>After the last <see cref="Process"/>: how many windows the pause you are in has lasted; 0 outside one.</summary>
    public int SilenceWindows => _state == State.Trailing ? _silenceFrames : 0;

    /// <summary>After the last <see cref="Process"/>: you are in a pause, and the turn would commit (not be dropped as noise) if it lasted.</summary>
    public bool WouldCommit => _state == State.Trailing && _announced && _speechFrames >= _minSpeechFrames;

    /// <summary>The utterance so far, followed by silence up to the length it would commit at if this pause lasted.</summary>
    public float[] AudioPaddedToCommit()
    {
        var frames = Math.Max(_segment.Count, Math.Min(_maxFrames, _segment.Count + _endFrames - _silenceFrames));
        return Join(_segment, frames);
    }

    public EndpointResult Process(float[] window, float probability)
    {
        switch (_state)
        {
            case State.Idle:
                if (probability >= _onset)
                {
                    _state = State.Speaking;
                    _segment = [.. _preRoll, window];
                    _preRoll.Clear();
                    _speechFrames = 1;
                    _silenceFrames = 0;
                    _announced = false;
                    _confirmed = false;
                    return MaybeAnnounce();
                }
                _preRoll.Enqueue(window);
                while (_preRoll.Count > _preRollFrames) _preRoll.Dequeue();
                return EndpointResult.None;

            case State.Speaking:
                _segment.Add(window);
                if (probability < _offset) { _state = State.Trailing; _silenceFrames = 1; }
                else _speechFrames++;
                return _segment.Count >= _maxFrames ? Finish() : MaybeAnnounce();

            default: // Trailing
                _segment.Add(window);
                if (probability >= _onset)
                {
                    _state = State.Speaking;
                    _speechFrames++;
                    _silenceFrames = 0;
                    return MaybeAnnounce();
                }
                _silenceFrames++;
                return _silenceFrames >= _endFrames || _segment.Count >= _maxFrames ? Finish() : MaybeAnnounce();
        }
    }

    /// <summary>
    /// Ends the turn now instead of waiting for the rest of the end-of-turn silence. Only while <see cref="WouldCommit"/>:
    /// the result is always a commit.
    /// </summary>
    public EndpointResult EndNow()
    {
        if (!WouldCommit) throw new InvalidOperationException("There is no turn to end.");
        var silence = (int)(_silenceFrames * WindowMs);
        return Finish() with { EarlyAfterMs = silence };
    }

    /// <summary>
    /// Onset once the speech has lasted <c>OnsetMs</c>, then Confirmed once it has lasted <c>MinSpeechMs</c>: in the
    /// same window that gets there, or the next one when both thresholds fall in a single window.
    /// </summary>
    private EndpointResult MaybeAnnounce()
    {
        if (!_announced)
        {
            if (_speechFrames < _onsetFrames) return EndpointResult.None;
            _announced = true;
            return new EndpointResult(EndpointKind.Onset);
        }
        if (_confirmed || _speechFrames < _minSpeechFrames) return EndpointResult.None;
        _confirmed = true;
        return new EndpointResult(EndpointKind.Confirmed);
    }

    private EndpointResult Finish()
    {
        var announced = _announced;
        var enough = _speechFrames >= _minSpeechFrames;
        var segment = _segment;
        _state = State.Idle;
        _segment = [];
        _speechFrames = 0;
        _silenceFrames = 0;
        _announced = false;
        _confirmed = false;
        if (!announced) return EndpointResult.None;
        if (!enough) return new EndpointResult(EndpointKind.Abandoned);
        return new EndpointResult(EndpointKind.Committed, Join(segment, segment.Count));
    }

    private static float[] Join(List<float[]> windows, int frames)
    {
        var audio = new float[frames * WindowSamples];
        for (var i = 0; i < windows.Count; i++) windows[i].CopyTo(audio, i * WindowSamples);
        return audio;
    }
}
