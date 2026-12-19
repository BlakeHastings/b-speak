using BSpeak.Application;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// Transcribes during the pause that may end a turn, so speech to text overlaps the end-of-turn silence instead of
/// following it. It never decides anything: when the turn ends is the endpointer's business. Once
/// <see cref="AudioOptions.TranscribeAfterSilenceMs"/> of quiet has followed speech that would commit, a run starts on
/// the audio so far. The run is thrown away (and cancelled, so it does not hold up the next one) as soon as a window
/// carries any voice, meaning a probability at or above the endpointer's offset threshold: that audio was not in the
/// run. If the turn commits first, <see cref="Take"/> hands the run over and its text is the turn's transcript. A run
/// nobody takes is never seen by anyone.
/// <para>
/// The run's audio is padded with silence to the length the turn will commit at, so a rule that looks at the length
/// (<c>TranscriptCleaner</c> drops a short lone "thank you") treats both alike.
/// </para>
/// Not thread safe: the capture thread owns it.
/// </summary>
internal sealed class EarlyTranscription(ISpeechToText stt, AudioOptions options, bool enabled, ILogger logger, CancellationToken stopping)
{
    private readonly int _startFrames = enabled && options.TranscribeAfterSilenceMs > 0 ? Endpointer.Frames(options.TranscribeAfterSilenceMs) : int.MaxValue;
    private int _quiet;
    private Run? _run;

    private sealed record Run(Task<string> Text, CancellationTokenSource Cancel);

    /// <summary>Feeds one window, after the endpointer processed it and before anything acts on its result.</summary>
    /// <param name="busy">A committed turn is still waiting for speech to text: it goes first, so nothing starts early.</param>
    public void Observe(float probability, Endpointer endpointer, bool busy)
    {
        if (probability >= options.OffsetThreshold)
        {
            _quiet = 0;
            Discard();
            return;
        }
        _quiet++;
        if (_quiet < _startFrames || _run is not null || busy || !endpointer.WouldCommit) return;
        var audio = endpointer.AudioPaddedToCommit();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _run = new Run(Task.Run(() => stt.TranscribeAsync(audio, cancel.Token), cancel.Token), cancel);
    }

    /// <summary>The run for the turn that just committed, or null when there is none and it must be transcribed now.</summary>
    public Task<string>? Take()
    {
        if (_run is not { } run) return null;
        _run = null;
        _ = ReleaseAsync(run);
        return run.Text;
    }

    /// <summary>The finished text of the current run, or null while there is none.</summary>
    public string? Text => _run is { Text: { IsCompletedSuccessfully: true } text } ? text.Result : null;

    /// <summary>Cancels the current run, if any. Its text, if it still produces one, goes nowhere.</summary>
    public void Discard()
    {
        if (_run is not { } run) return;
        _run = null;
        logger.LogDebug("[stt] early transcription dropped: you carried on");
        _ = CancelAsync(run);
    }

    private static async Task CancelAsync(Run run)
    {
        await run.Cancel.CancelAsync(); // not Cancel(): the callbacks must not run on the capture thread
        await ReleaseAsync(run);
    }

    /// <summary>Once the run ends, however it ends, lets go of its link to the host's stop token.</summary>
    private static async Task ReleaseAsync(Run run)
    {
        await ((Task)run.Text).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        run.Cancel.Dispose();
    }
}
