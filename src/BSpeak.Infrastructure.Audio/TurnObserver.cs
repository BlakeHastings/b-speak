using BSpeak.Application;
using BSpeak.Domain;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// The capture pipeline's observer in the host: keeps the clock of samples fed to the endpointer, feeds
/// <see cref="TurnMetrics"/> (probable cut-offs, barge-ins) from endpointer results and from agent playback in the
/// room's event log, logs each probable cut-off, and, when a <see cref="SessionRecorder"/> is given, records the
/// audio and every event in that clock.
/// </summary>
public sealed class TurnObserver : ICaptureObserver, IDisposable
{
    public const int FormatVersion = 1;

    private readonly TurnMetrics _metrics;
    private readonly SessionRecorder? _recorder;
    private readonly ILogger _logger;
    private readonly Queue<(int Utterance, long Sample)> _awaitingTranscript = new();
    private long _samples;
    private int _utterances;

    /// <param name="floor">The floor rule in use, recorded in the session header.</param>
    /// <param name="earlyEnd">The early end rule in use, recorded there too; null when every turn ends by silence.</param>
    public TurnObserver(TurnMetrics metrics, ILogger logger, SessionRecorder? recorder = null, AudioOptions? options = null, UserFloor? floor = null, EarlyEnd? earlyEnd = null)
    {
        _metrics = metrics;
        _logger = logger;
        _recorder = recorder;
        if (recorder is null) return;
        var o = options ?? new AudioOptions();
        var stats = metrics.Snapshot();
        recorder.Event(new SessionHeader(
            "session",
            0L,
            DateTimeOffset.UtcNow,
            FormatVersion,
            SessionRecorder.SampleRate,
            Endpointer.WindowSamples,
            Path.GetFileName(recorder.WavPath),
            o.MuteMicWhilePlaying
                ? "endpointer input: 16 kHz mono float32, zeroed while agent audio plays (muteMicWhilePlaying)"
                : "endpointer input: 16 kHz mono float32",
            new EndpointerSettings(
                o.OnsetThreshold, o.OffsetThreshold, o.OnsetMs, o.MinSpeechMs, o.EndOfTurnSilenceMs,
                o.PreRollMs, o.MaxUtteranceSeconds, o.MuteMicWhilePlaying, o.DeviceSampleRate),
            new HeuristicSettings(stats.CutOffWindowSeconds, stats.TalkedOverWindowSeconds),
            new BargeInSettings(o.BargeInDuckDb),
            floor is null ? null : new FloorSettings(
                floor.UsesSmartTurn ? "smart-turn" : "fallback",
                floor.FallbackReason,
                floor.Options.MinSilenceMs, floor.Options.Threshold, floor.Options.RecheckMs, floor.Options.CapMs,
                "ship",
                floor.Options.FallbackGapMs),
            earlyEnd is null ? null : new EarlyEndSettings(earlyEnd.Options.MinSilenceMs, earlyEnd.Options.Threshold, earlyEnd.Options.RecheckMs)));
    }

    public TurnMetrics Metrics => _metrics;

    /// <summary>Samples fed to the endpointer so far: the time base of the recording.</summary>
    public long Samples => Interlocked.Read(ref _samples);

    private static double Seconds(long samples) => samples / (double)SessionRecorder.SampleRate;

    public void Window(float[] window, EndpointResult result)
    {
        var end = Interlocked.Add(ref _samples, window.Length);
        _recorder?.Audio(window);
        switch (result.Kind)
        {
            case EndpointKind.Onset:
                _metrics.Onset(Seconds(end));
                _recorder?.Event(new SampleEvent("onset", end, DateTimeOffset.UtcNow));
                break;
            case EndpointKind.Confirmed:
                _recorder?.Event(new SampleEvent("confirmed", end, DateTimeOffset.UtcNow));
                break;
            case EndpointKind.Committed:
                var id = ++_utterances;
                lock (_awaitingTranscript) _awaitingTranscript.Enqueue((id, end));
                var verdict = _metrics.Committed(Seconds(end), early: result.EarlyAfterMs is not null);
                _recorder?.Event(new CommittedEvent("committed", end, DateTimeOffset.UtcNow, id, end - result.Audio!.Length, result.EarlyAfterMs));
                if (verdict is not null) Report(verdict, end, id);
                break;
            case EndpointKind.Abandoned:
                _metrics.Abandoned(Seconds(end));
                _recorder?.Event(new SampleEvent("abandoned", end, DateTimeOffset.UtcNow));
                break;
        }
    }

    private void Report(TurnVerdict verdict, long sample, int utterance)
    {
        var seconds = Math.Round(verdict.SecondsAfterCommit, 2);
        if (verdict.Kind == TurnVerdictKind.ProbableCutOff)
        {
            _logger.LogInformation("[turns] probable cut-off: resumed {Seconds:F1} s after commit", verdict.SecondsAfterCommit);
            _recorder?.Event(new CutOffEvent("probable-cut-off", sample, DateTimeOffset.UtcNow, utterance, seconds));
        }
        else
        {
            _logger.LogInformation("[turns] probable talked-over: an agent started {Seconds:F1} s after commit and you talked over it", verdict.SecondsAfterCommit);
            _recorder?.Event(new TalkedOverEvent("probable-talked-over", sample, DateTimeOffset.UtcNow, utterance, seconds));
        }
    }

    public void Transcribed(string text)
    {
        (int Utterance, long Sample) pending;
        lock (_awaitingTranscript)
            if (!_awaitingTranscript.TryDequeue(out pending)) return;
        _recorder?.Event(new TranscriptEvent("transcript", pending.Sample, DateTimeOffset.UtcNow, pending.Utterance, text, Samples));
    }

    /// <summary>
    /// The floor rule let an agent have the floor. <c>sample</c> is the end of the window where it opened;
    /// <c>checkedAtSample</c> the end of the audio Smart Turn heard (earlier when its answer came back a window or two
    /// later); <c>probability</c> Smart Turn's answer, or null for the cap and the fixed gap.
    /// </summary>
    public void FloorReleased(FloorRelease release)
    {
        _metrics.FloorReleased(release.Reason);
        _recorder?.Event(new FloorReleasedEvent(
            "floor-released",
            (release.Window + 1) * Endpointer.WindowSamples,
            DateTimeOffset.UtcNow,
            release.Reason switch
            {
                FloorReleaseReason.SmartTurn => "smart-turn",
                FloorReleaseReason.Cap => "cap",
                _ => "fallback",
            },
            release.Probability is { } p ? Math.Round(p, 4) : (double?)null,
            (release.CheckedWindow + 1) * Endpointer.WindowSamples));
    }

    /// <summary>Agent playback from the room's event log, stamped with the capture clock when it is seen.</summary>
    public void Room(DomainEvent e)
    {
        var now = Samples;
        switch (e)
        {
            case PlaybackStarted p:
                _metrics.AgentStarted(Seconds(now));
                _recorder?.Event(new PlaybackEvent("playback-started", now, DateTimeOffset.UtcNow, p.SpeechId, p.Participant));
                break;
            case PlaybackFinished f:
                _metrics.AgentStopped(Seconds(now));
                _recorder?.Event(new PlaybackEvent("playback-finished", now, DateTimeOffset.UtcNow, f.SpeechId, f.Participant));
                break;
            case SpeechInterrupted i:
                _metrics.AgentStopped(Seconds(now));
                _recorder?.Event(new PlaybackInterruptedEvent("playback-interrupted", now, DateTimeOffset.UtcNow, i.SpeechId, i.Participant, i.HeardThrough));
                break;
        }
    }

    /// <summary>Follows the room's event log from now on until cancelled.</summary>
    public async Task WatchRoomAsync(IEventLog log, CancellationToken ct)
    {
        var seq = log.Head;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var changed = log.Changed;
                foreach (var stored in log.After(seq))
                {
                    seq = stored.Seq;
                    Room(stored.Event);
                }
                if (log.Head > seq) continue;
                await changed.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Writes the closing event and closes the recording, if there is one.</summary>
    public void Dispose()
    {
        if (_recorder is null) return;
        var stats = _metrics.Snapshot();
        _recorder.Event(new EndEvent("end", Samples, DateTimeOffset.UtcNow, stats.Commits, stats.BargeIns, stats.ProbableCutOffs, stats.ProbableTalkedOver, stats.NoiseBargeIns, stats.EarlyEnds, stats.FloorReleases));
        _recorder.Dispose();
    }
}
