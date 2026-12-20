using BSpeak.Application;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;

namespace BSpeak.Host;

/// <param name="Tts">The text to speech provider speaking now.</param>
/// <param name="TtsSkipped">Providers passed over on the way down the list, with why.</param>
/// <param name="Recording">The WAV this run is recording to, when audio.recordSessionsDir is set.</param>
/// <param name="Floor">The rule deciding when an agent may speak after you stop: Smart Turn, or the fixed gap and why.</param>
/// <param name="SttBackend">Where local speech to text really runs, and why when that is the CPU. Null until it has loaded, with audio off, and for a remote endpoint.</param>
public sealed record AudioStatus(string State, string? Error, string? Input, string? Output, string Stt, string Tts, IReadOnlyList<string> TtsSkipped, string? Recording = null, string? Floor = null, SttBackendStatus? SttBackend = null);

/// <summary>
/// Brings the audio side up in the background: downloads missing models, loads the speech engines,
/// opens the devices and starts the capture and render pipelines. Until it is ready, speech waits in
/// the <see cref="PlaybackRouter"/>; if it fails, the host falls back to printing speech.
/// </summary>
public sealed class AudioRuntime(BSpeakConfig config, RoomService room, PlaybackRouter router, SimulatedPlayback fallback, ILogger logger)
{
    private volatile string _state = "starting";
    private string? _error;
    private CaptureDevice? _capture;
    private RenderDevice? _render;
    private TextToSpeechChain? _tts;
    private UserFloor? _floor;
    private SmartTurnJudge? _smartTurn;
    private volatile SttBackendStatus? _sttBackend;
    private readonly TaskCompletionSource _sttDecided = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// How long a host start waits for the GPU backend to download. Whisper's library is chosen once per process, so a
    /// host that starts without it stays on the CPU until it restarts; most connections need a few seconds.
    /// </summary>
    internal static readonly TimeSpan GpuBackendWait = TimeSpan.FromSeconds(30);

    /// <summary>Ends when it is known what speech to text runs on, or that there will be none.</summary>
    public Task SttDecided => _sttDecided.Task;

    /// <summary>The playback device once audio is up, for volume changes.</summary>
    public RenderDevice? Render => _render;

    /// <summary>The voices the speaking engine has, once text to speech is up.</summary>
    public IReadOnlyList<string>? Voices => _tts?.Voices is { Count: > 0 } v ? v : null;

    /// <summary>The text to speech provider speaking now.</summary>
    public string? TtsProvider => _tts?.Active;

    /// <summary>Live turn-taking counts (commits, barge-ins, probable cut-offs) from the capture side.</summary>
    public TurnMetrics Turns { get; } = new();

    /// <summary>The session recording's WAV and JSONL, when <c>audio.recordSessionsDir</c> is set and recording started.</summary>
    public string? Recording { get; private set; }

    /// <summary>The capture side's floor rule, once audio is up.</summary>
    public UserFloor? Floor => _floor;

    public AudioStatus Status => new(_state, _error, _capture?.DeviceName, _render?.DeviceName, Describe(config.Stt),
        _tts?.Active ?? $"not started (will try {string.Join(", then ", config.Tts.Providers)})", _tts?.Skipped ?? [], Recording,
        _floor?.Mode ?? (_state is "off" or "failed" ? $"typed only: the floor opens {config.Room.UserGapMs} ms after each typed utterance" : null), _sttBackend);

    private static string Describe(SttOptions o) => o.Provider.Equals("whisper", StringComparison.OrdinalIgnoreCase)
        ? $"whisper {o.Model}{(WhisperSpeechToText.Runtime == "unknown" ? "" : $" on {WhisperSpeechToText.Runtime}")}"
        : $"{o.Provider} {o.RemoteModel} at {o.Endpoint}";

    public async Task RunAsync(CancellationToken ct)
    {
        if (!config.Audio.Enabled)
        {
            _state = "off";
            _sttDecided.TrySetResult();
            router.Use(fallback);
            logger.LogInformation("[audio] disabled: speech is printed here, and you type with: bspeak utterance post \"...\"");
            return;
        }

        try
        {
            _state = "downloading models";
            var store = new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, logger, config.Turn);
            var gpuBackend = store.EnsureGpuBackendAsync(ct); // alongside the rest, which rarely has anything to download
            await store.EnsureCoreAsync(ct);
            var floor = await StartFloorAsync(store, ct);

            var plan = await PlanSttAsync(store, gpuBackend, ct);
            _state = "loading models";
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var vad = new SileroVad(store.SileroPath);
            var stt = SpeechEngines.CreateStt(config.Stt, store, http, plan);
            if (stt is WhisperSpeechToText { Backend: { } backend })
            {
                _sttBackend = backend;
                LogBackend(backend);
                WhenDownloaded(gpuBackend, store);
            }
            _sttDecided.TrySetResult();
            var warmUp = System.Diagnostics.Stopwatch.StartNew();
            await stt.TranscribeAsync(new float[16_000], ct); // warm up: the first call compiles GPU shaders
            var duringPause = TranscribeDuringPause(stt, warmUp.Elapsed);

            _state = "starting text to speech";
            _tts = await SpeechEngines.StartTtsAsync(config.Tts, store, http, logger, ct);
            var tts = _tts;
            await WarmVoicesAsync(tts, ct);

            _state = "opening devices";
            PortAudioSystem.EnsureInitialized();
            _render = new RenderDevice(config.Audio) { Volume = Preferences.Load().Volume / 100f };
            _render.Start();
            _capture = new CaptureDevice(config.Audio);
            _capture.Start();
            logger.LogInformation("[audio] mic '{Input}', speaker '{Output}' at {Rate} Hz", _capture.DeviceName, _render.DeviceName, config.Audio.DeviceSampleRate);

            var playback = new AudioPlayback(_render, tts, logger);
            playback.Attach(room);
            var earlyEnd = StartEarlyEnd(duringPause);
            var observer = new TurnObserver(Turns, logger, StartRecording(), config.Audio, floor, earlyEnd);
            var capture = new CapturePipeline(_capture, _render, vad, stt, room, config.Audio, logger, observer, floor,
                transcribeDuringPause: duringPause, earlyEnd: earlyEnd);
            router.Use(playback);
            _state = "ready";
            logger.LogInformation("[audio] ready. Talk whenever you like.");
            playback.PlayEarcon(Earcon.ListeningResumed);
            await Task.WhenAll(playback.RunAsync(ct), RunCaptureAsync(capture, observer, room.Log, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _state = "failed";
            _error = ex.Message;
            _sttDecided.TrySetResult();
            logger.LogError(ex, "[audio] could not start audio; speech will be printed instead");
            router.Use(fallback);
        }
        finally
        {
            // Capture has stopped by now: RunCaptureAsync returns only once the capture loop has ended, so the floor
            // rule asks Smart Turn nothing more. A call it started may still be running on the thread pool; the judge
            // then disposes the ONNX session when that call finishes, never under it.
            _capture?.Dispose();
            _render?.Dispose();
            _smartTurn?.Dispose();
        }
    }

    /// <summary>
    /// What speech to text will run on, once the GPU backend is here or is not coming in time. After an update from a
    /// build that shipped it, this is where a machine that kept no copy gets it back without anyone running setup.
    /// </summary>
    private async Task<SttBackendStatus?> PlanSttAsync(ModelStore store, Task<string?> download, CancellationToken ct)
    {
        if (!download.IsCompleted)
        {
            logger.LogInformation("[stt] waiting up to {Seconds} s for the GPU backend to download", GpuBackendWait.TotalSeconds);
            await Task.WhenAny(download, Task.Delay(GpuBackendWait, ct));
            ct.ThrowIfCancellationRequested();
        }
        var plan = SttBackend.Plan(config.Stt, store.Gpu);
        if (plan?.Why is not (SttBackend.NotDownloaded or SttBackend.Damaged)) return plan;
        if (!download.IsCompleted) return SttBackend.OnCpu(plan.Setting, SttBackend.Downloading);
        return await download is { } error ? SttBackend.OnCpu(plan.Setting, SttBackend.DownloadFailed, error) : plan;
    }

    /// <summary>A backend that arrives too late for this run is used by the next one; say so once it is here.</summary>
    private void WhenDownloaded(Task<string?> download, ModelStore store)
    {
        if (_sttBackend is not { Why: SttBackend.Downloading } waiting) return;
        _ = download.ContinueWith(done =>
        {
            if (!done.IsCompletedSuccessfully) return;
            _sttBackend = done.Result is { } error ? SttBackend.OnCpu(waiting.Setting, SttBackend.DownloadFailed, error) : SttBackend.OnCpu(waiting.Setting, SttBackend.Restart);
            LogBackend(_sttBackend);
        }, TaskScheduler.Default);
    }

    private void LogBackend(SttBackendStatus backend)
    {
        if (backend.Unexpected) logger.LogWarning("[stt] whisper {Model} runs on the CPU, which is much slower. {Detail} {Fix}", config.Stt.Model, backend.Detail, backend.Fix?.Replace("`", ""));
        else logger.LogInformation("[stt] whisper {Model} on {Runtime}{Device}", config.Stt.Model, WhisperSpeechToText.Runtime, backend.Device is { } d ? $" ({d})" : "");
    }

    /// <summary>
    /// Whether to start transcribing during the pause that may end a turn. Not for a remote endpoint, which would be
    /// sent (and may charge for) the audio of every pause. On the CPU only when a run fits in the pause: a run dropped
    /// because you carried on keeps the CPU busy until its encoder is done, whatever is cancelled, so on a slow CPU
    /// every pause you talk through would hold up the transcript you are waiting for (3.7 s became 6.8 s).
    /// </summary>
    private bool TranscribeDuringPause(ISpeechToText stt, TimeSpan run)
    {
        if (stt is not WhisperSpeechToText) return false;
        var fits = FitsInPause(_sttBackend, run, config.Audio);
        if (!fits) logger.LogInformation("[stt] a run takes {Ms} ms on this CPU, so transcribing starts when a turn ends, not during the pause", (int)run.TotalMilliseconds);
        return fits;
    }

    internal static bool FitsInPause(SttBackendStatus? backend, TimeSpan run, AudioOptions audio) =>
        backend is not { OnCpu: true } || run.TotalMilliseconds <= audio.EndOfTurnSilenceMs - audio.TranscribeAfterSilenceMs;

    /// <summary>
    /// The floor rule: Smart Turn when <c>turn.smartTurn</c> is on and the model downloads and loads (loaded and warmed
    /// here, not at the first pause, since the first call is slow), otherwise the fixed gap. Logs which, once.
    /// </summary>
    private async Task<UserFloor> StartFloorAsync(ModelStore store, CancellationToken ct)
    {
        var options = config.ToFloorOptions();
        UserFloor floor;
        if (!config.Turn.SmartTurn) floor = new UserFloor(options, config.Audio.OnsetThreshold, judge: null, "turn.smartTurn is off", logger);
        else
        {
            try
            {
                // Two threads, as the harness measured it.
                _smartTurn = new SmartTurnJudge(new SmartTurnDetector(await store.EnsureSmartTurnAsync(ct), threads: 2));
                _smartTurn.Evaluate(new float[16_000]);
                floor = new UserFloor(options, config.Audio.OnsetThreshold, _smartTurn.Judge, logger: logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _smartTurn?.Dispose();
                _smartTurn = null;
                logger.LogWarning(ex, "[turn] Smart Turn could not start");
                floor = new UserFloor(options, config.Audio.OnsetThreshold, judge: null, $"Smart Turn could not start: {ex.Message}", logger);
            }
        }
        _floor = floor;
        logger.LogInformation("[turn] floor rule: {Mode}", floor.Mode);
        return floor;
    }

    /// <summary>
    /// The rule that may end a turn before the whole silence, or null when <c>turn.earlyEnd</c> is off or what it needs is
    /// not there: Smart Turn, and a transcript during the pause (local Whisper that is quick enough).
    /// </summary>
    private EarlyEnd? StartEarlyEnd(bool duringPause)
    {
        var early = config.Turn.EarlyEnd && _smartTurn is not null && duringPause && config.Audio.TranscribeAfterSilenceMs > 0
            ? new EarlyEnd(config.ToEarlyEndOptions(), _smartTurn.Judge, logger)
            : null;
        logger.LogInformation("[turn] a turn ends after {Silence} ms of silence{Early}", config.Audio.EndOfTurnSilenceMs,
            early is null ? "" : $", or after {early.Options.MinSilenceMs} ms if Smart Turn hears you finish (>= {early.Options.Threshold:0.##}) and the text ends a sentence");
        return early;
    }

    /// <summary>
    /// Runs capture and follows the room for the observer until <paramref name="ct"/> is cancelled, then closes the
    /// observer, which flushes and closes the session recording. Every way the host stops (host delete, the empty
    /// room stop, Ctrl+C) cancels this token.
    /// </summary>
    internal static async Task RunCaptureAsync(CapturePipeline capture, TurnObserver observer, IEventLog log, CancellationToken ct)
    {
        try { await Task.WhenAll(capture.RunAsync(ct), observer.WatchRoomAsync(log, ct)); }
        finally { observer.Dispose(); }
    }

    /// <summary>Opens this run's session recording when <c>audio.recordSessionsDir</c> is set. A failure only turns recording off.</summary>
    private SessionRecorder? StartRecording()
    {
        if (string.IsNullOrWhiteSpace(config.Audio.RecordSessionsDir)) return null;
        try
        {
            var recorder = SessionRecorder.Start(ResolveDir(config.Audio.RecordSessionsDir), DateTimeOffset.Now, logger);
            Recording = recorder.WavPath;
            logger.LogInformation("[record] recording this session to {Wav} and {Events}", recorder.WavPath, recorder.EventsPath);
            return recorder;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[record] could not start the session recording in {Dir}; carrying on without it", config.Audio.RecordSessionsDir);
            return null;
        }
    }

    /// <summary>"~" means your home folder; a relative path is under the b-speak folder (~/.bspeak).</summary>
    public static string ResolveDir(string dir)
    {
        dir = Environment.ExpandEnvironmentVariables(dir.Trim());
        if (dir == "~" || dir.StartsWith("~/") || dir.StartsWith("~\\"))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), dir.Length > 1 ? dir[2..] : "");
        return Path.GetFullPath(dir, Profile.Home);
    }

    /// <summary>Speaks once in every room voice, so a provider that fetches voices on first use (Phonon) has them all before anyone joins.</summary>
    private async Task WarmVoicesAsync(ITextToSpeech tts, CancellationToken ct)
    {
        foreach (var voice in config.Tts.RoomVoices.Skip(1))
            await tts.SynthesizeAsync("Ready.", voice, ct);
    }
}
