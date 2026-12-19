using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// When a turn may end before the full end-of-turn silence. The <c>turn.earlyEnd*</c> settings of config.json; the host
/// maps them here. Durations are milliseconds of silence as the endpointer counts it.
/// </summary>
public sealed record EarlyEndOptions
{
    /// <summary>The turn never ends early before this much silence.</summary>
    public int MinSilenceMs { get; init; } = 600;

    /// <summary>Smart Turn's probability of "finished" that ends the turn (measured under ONNX Runtime 1.22.0).</summary>
    public float Threshold { get; init; } = 0.7f;

    /// <summary>How often Smart Turn is asked: first this long before <see cref="MinSilenceMs"/>, so its answer is there in time, then this often.</summary>
    public int RecheckMs { get; init; } = 100;
}

/// <summary>
/// Ends a turn before <see cref="AudioOptions.EndOfTurnSilenceMs"/> when two things agree that you finished: Smart Turn
/// hears it in the sound, and the text transcribed during the pause (<see cref="EarlyTranscription"/>) ends a sentence.
/// When either disagrees, or is not ready, the endpointer's silence ends the turn as it always did. The transcript is
/// ready whenever this ends a turn, so the words go out at once.
/// <para>
/// It asks Smart Turn about what <see cref="UserFloor"/> would (the turn so far), through the same judge, one call at a
/// time. The two never compete: this asks only while you pause inside a turn, the floor only once the turn has shipped.
/// If Smart Turn fails, this stops for good and every turn ends by silence. Not thread safe: the capture thread owns it.
/// </para>
/// </summary>
public sealed class EarlyEnd(EarlyEndOptions options, Func<float[], Task<float>> judge, ILogger? logger = null)
{
    private readonly int _minFrames = Endpointer.Frames(options.MinSilenceMs);
    private readonly int _firstFrames = Math.Max(1, Endpointer.Frames(options.MinSilenceMs - options.RecheckMs));
    private readonly int _recheckFrames = Endpointer.Frames(options.RecheckMs);
    private Task<float>? _inflight;
    private bool _finished, _failed;

    public EarlyEndOptions Options => options;

    /// <summary>Smart Turn calls made so far.</summary>
    public long ModelCalls { get; private set; }

    /// <summary>Feeds one window, after the endpointer processed it; true when the turn should end now.</summary>
    /// <param name="turnSoFar">The audio to ask Smart Turn about, ending with this window.</param>
    /// <param name="text">The transcript of the turn so far, or null while there is none.</param>
    public bool Observe(Endpointer endpointer, Func<float[]> turnSoFar, string? text)
    {
        if (_failed) return false;
        if (!endpointer.WouldCommit)
        {
            // Speaking again, or no turn: an answer still on its way is about a pause that is over.
            _inflight = null;
            _finished = false;
            return false;
        }
        Answer();
        var silence = endpointer.SilenceWindows;
        if (silence >= _firstFrames && (silence - _firstFrames) % _recheckFrames == 0 && _inflight is null && !_failed)
        {
            ModelCalls++;
            try { _inflight = judge(turnSoFar()); }
            catch (Exception ex) { _inflight = Task.FromException<float>(ex); }
            Answer();
        }
        return _finished && silence >= _minFrames && text is not null && EndsSentence(text);
    }

    /// <summary>Takes Smart Turn's answer if it has come.</summary>
    private void Answer()
    {
        if (_inflight is not { IsCompleted: true } done) return;
        _inflight = null;
        if (done.IsCompletedSuccessfully)
        {
            _finished = done.Result >= options.Threshold;
            return;
        }
        _finished = false;
        _failed = true;
        logger?.LogWarning("[turn] Smart Turn failed ({Error}); from now on every turn ends by silence", done.Exception?.GetBaseException().Message ?? "cancelled");
    }

    /// <summary>The text ends in a full stop, a question mark or an exclamation mark, and does not trail off in dots.</summary>
    public static bool EndsSentence(string text)
    {
        text = text.TrimEnd();
        return text.Length > 0 && text[^1] is ('.' or '?' or '!') && !text.EndsWith("..", StringComparison.Ordinal);
    }
}
