using BSpeak.Application;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// When an agent may start talking after a turn of yours (the floor), decided from the audio. The <c>turn</c>
/// section of config.json; the host maps it here. Durations are milliseconds of silence as the endpointer counts it
/// (windows below the onset threshold since the last speech).
/// </summary>
public sealed record FloorOptions
{
    /// <summary>The floor never opens before this much silence; Smart Turn is first asked here.</summary>
    public int MinSilenceMs { get; init; } = 1200;

    /// <summary>Smart Turn's probability of "finished" that opens the floor (measured under ONNX Runtime 1.22.0).</summary>
    public float Threshold { get; init; } = 0.7f;

    /// <summary>While Smart Turn hears "not done" and the silence goes on, ask again this often.</summary>
    public int RecheckMs { get; init; } = 300;

    /// <summary>
    /// The floor opens at this much silence whatever Smart Turn says. Counted from where the silence stood when your
    /// turn shipped, on the clock, so a brief noise after the ship cannot stretch it.
    /// </summary>
    public int CapMs { get; init; } = 2500;

    /// <summary>Without Smart Turn (off, missing or failing): the floor opens this long after you stop.</summary>
    public int FallbackGapMs { get; init; } = 1000;
}

/// <param name="Window">The window (counted from 0 since capture began) at whose end the floor opened.</param>
/// <param name="CheckedWindow">
/// The window the decision was made on: Smart Turn heard audio up to its end. The same as <paramref name="Window"/>
/// unless the model's answer came back a window or two later.
/// </param>
/// <param name="Probability">Smart Turn's answer, for <see cref="FloorReleaseReason.SmartTurn"/>.</param>
public readonly record struct FloorRelease(long Window, long CheckedWindow, FloorReleaseReason Reason, float? Probability);

/// <summary>
/// The capture side's floor rule, fed every window after the endpointer. Shipping is the endpointer's business; this
/// decides when, after a ship, an agent may start talking:
/// <list type="bullet">
/// <item>Once the silence reaches <see cref="FloorOptions.MinSilenceMs"/>, ask Smart Turn about the turn so far: the
/// audio from the onset (with pre-roll) of the first utterance since the floor last opened, up to now (the model keeps
/// the last 8 s). At or above <see cref="FloorOptions.Threshold"/> the floor opens. Otherwise ask again every
/// <see cref="FloorOptions.RecheckMs"/> of continued silence.</item>
/// <item>At <see cref="FloorOptions.CapMs"/>, counted from where the silence stood at the ship, it opens anyway.</item>
/// <item>Never while you are speaking (an announced onset) and never before something shipped since it last
/// opened.</item>
/// <item>Without a model, or once it fails, it opens <see cref="FloorOptions.FallbackGapMs"/> after you stop (a
/// commit or an abandoned onset), as long as you have not started again.</item>
/// </list>
/// Smart Turn runs off the capture thread through <c>judge</c>. An answer is used at the first window after it
/// arrives, unless the speech resumed meanwhile, in which case it is dropped. With a judge that answers at once the
/// decisions are those of the turn-taking harness's two-stage strategy, window for window (with its
/// <c>FloorCapFromShip</c>). Not thread safe: the capture thread owns it.
/// </summary>
public sealed class UserFloor
{
    /// <summary>Windows in the 8 s Smart Turn hears.</summary>
    public const int ModelWindows = 8 * 16_000 / Endpointer.WindowSamples;

    private readonly float _onset, _threshold;
    private readonly int _minFrames, _recheckFrames, _capFrames, _gapFrames;
    private readonly Func<float[], Task<float>>? _judge;
    private readonly ILogger? _logger;
    private readonly float[]?[] _ring = new float[ModelWindows][];

    private long _index = -1;
    private bool _inSegment;
    private long _segmentStart;
    private long _turnStart = -1;
    private int _quiet;
    private bool _pending, _userSpeaking;
    private long _stoppedAt, _capFrom;
    private Task<float>? _inflight;
    private long _inflightWindow;

    /// <param name="onsetThreshold">The endpointer's onset threshold: a window at or above it is not silence.</param>
    /// <param name="judge">Smart Turn on 16 kHz audio, run off the capture thread; null uses the fixed gap.</param>
    /// <param name="fallbackReason">Why there is no judge, for <see cref="Mode"/>.</param>
    public UserFloor(FloorOptions options, float onsetThreshold, Func<float[], Task<float>>? judge, string? fallbackReason = null, ILogger? logger = null)
    {
        Options = options;
        _onset = onsetThreshold;
        _threshold = options.Threshold;
        _minFrames = Endpointer.Frames(options.MinSilenceMs);
        _recheckFrames = Endpointer.Frames(options.RecheckMs);
        _capFrames = Endpointer.Frames(options.CapMs);
        _gapFrames = Endpointer.Frames(options.FallbackGapMs);
        _judge = judge;
        _logger = logger;
        FallbackReason = judge is null ? fallbackReason ?? "no end of turn model" : null;
    }

    public FloorOptions Options { get; }

    /// <summary>Null while Smart Turn decides; otherwise why the fixed gap is in use.</summary>
    public string? FallbackReason { get; private set; }

    public bool UsesSmartTurn => FallbackReason is null;

    /// <summary>The rule in force, in words, for logs and <c>bspeak host get</c>.</summary>
    public string Mode => UsesSmartTurn
        ? $"smart-turn: the floor opens after {Options.MinSilenceMs} ms of silence if Smart Turn hears you finish (>= {Options.Threshold:0.##}), rechecked every {Options.RecheckMs} ms, and at {Options.CapMs} ms regardless"
        : $"fallback ({FallbackReason}): the floor opens {Options.FallbackGapMs} ms after you stop";

    /// <summary>Smart Turn calls made so far.</summary>
    public long ModelCalls { get; private set; }

    /// <summary>
    /// Feeds one window, after the endpointer has processed it. Returns the release when the floor opens at the end of
    /// this window.
    /// </summary>
    /// <param name="speaking">The endpointer is inside speech after this window (<see cref="Endpointer.Speaking"/>).</param>
    /// <param name="segmentWindows">The endpointer's current segment length (<see cref="Endpointer.SegmentWindows"/>).</param>
    public FloorRelease? Observe(float[] window, float probability, EndpointResult result, bool speaking, int segmentWindows)
    {
        Hear(window, segmentWindows);
        return Observe(probability, result, speaking, segmentWindows);
    }

    /// <summary>
    /// The first half of <see cref="Observe(float[], float, EndpointResult, bool, int)"/>: keeps the window's audio, so that
    /// <see cref="TurnSoFar"/> ends with it. Follow it with the other half once the turn has had its chance to end.
    /// </summary>
    public void Hear(float[] window, int segmentWindows)
    {
        _index++;
        _ring[_index % ModelWindows] = window;
        if (segmentWindows > 0 && !_inSegment)
        {
            _segmentStart = _index - segmentWindows + 1;
            if (_turnStart < 0) _turnStart = _segmentStart;
        }
        _inSegment = segmentWindows > 0;
    }

    /// <summary>The second half: decides the floor for the window <see cref="Hear"/> was just given.</summary>
    public FloorRelease? Observe(float probability, EndpointResult result, bool speaking, int segmentWindows)
    {
        _inSegment = segmentWindows > 0;

        var voiced = speaking || probability >= _onset;
        _quiet = voiced ? 0 : _quiet + 1;
        var shippedNow = false;
        switch (result.Kind)
        {
            case EndpointKind.Onset: _userSpeaking = true; break;
            case EndpointKind.Committed:
                _userSpeaking = false;
                _pending = true;
                shippedNow = true;
                _stoppedAt = _index;
                _capFrom = _index - _quiet;
                break;
            case EndpointKind.Abandoned: _userSpeaking = false; _stoppedAt = _index; break;
        }
        // Speech resumed while Smart Turn was thinking: its answer is about a pause that is over.
        if (voiced || _userSpeaking) _inflight = null;

        var release = Decide(shippedNow);
        if (release is not null)
        {
            _pending = false;
            _inflight = null;
            _turnStart = _inSegment ? _segmentStart : -1;
        }
        return release;
    }

    private FloorRelease? Decide(bool shippedNow)
    {
        if (!_pending || _userSpeaking) return null;
        if (!UsesSmartTurn) return Gap();

        if (_inflight is { IsCompleted: true } done)
        {
            _inflight = null;
            if (Answer(done) is not { } p) return Gap();
            if (p >= _threshold) return new FloorRelease(_index, _inflightWindow, FloorReleaseReason.SmartTurn, p);
        }
        if (_index - _capFrom >= _capFrames) return new FloorRelease(_index, _index, FloorReleaseReason.Cap, null);

        var check = _quiet >= _minFrames && (shippedNow || (_quiet - _minFrames) % _recheckFrames == 0);
        if (!check || _inflight is not null) return null;
        Ask();
        if (_inflight is not { IsCompleted: true } now) return null;  // still thinking: a later window picks it up
        _inflight = null;
        if (Answer(now) is not { } answer) return Gap();
        return answer >= _threshold ? new FloorRelease(_index, _index, FloorReleaseReason.SmartTurn, answer) : null;
    }

    private FloorRelease? Gap() =>
        _index - _stoppedAt >= _gapFrames ? new FloorRelease(_index, _index, FloorReleaseReason.Fallback, null) : null;

    /// <summary>What Smart Turn hears: the turn so far (see the class summary), ending with the last window, at most 8 s.</summary>
    public float[] TurnSoFar()
    {
        var start = Math.Max(_turnStart >= 0 ? _turnStart : _segmentStart, _index + 1 - ModelWindows);
        var audio = new float[(int)(_index + 1 - start) * Endpointer.WindowSamples];
        for (var i = start; i <= _index; i++)
            _ring[i % ModelWindows]!.CopyTo(audio, (int)(i - start) * Endpointer.WindowSamples);
        return audio;
    }

    /// <summary>Starts Smart Turn on the turn so far, ending with this window.</summary>
    private void Ask()
    {
        var audio = TurnSoFar();
        ModelCalls++;
        _inflightWindow = _index;
        try { _inflight = _judge!(audio); }
        catch (Exception ex) { _inflight = Task.FromException<float>(ex); }
    }

    /// <summary>The model's answer, or null after switching to the fixed gap because it failed.</summary>
    private float? Answer(Task<float> task)
    {
        if (task.IsCompletedSuccessfully) return task.Result;
        var error = task.Exception?.GetBaseException().Message ?? "cancelled";
        FallbackReason = $"Smart Turn failed: {error}";
        _logger?.LogWarning("[turn] Smart Turn failed ({Error}); from now on the floor opens {Gap} ms after you stop", error, Options.FallbackGapMs);
        return null;
    }
}
