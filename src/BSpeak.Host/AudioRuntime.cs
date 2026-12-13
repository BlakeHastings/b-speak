using BSpeak.Application;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;

namespace BSpeak.Host;

/// <param name="Tts">The text to speech provider speaking now.</param>
/// <param name="TtsSkipped">Providers passed over on the way down the list, with why.</param>
/// <param name="Recording">The WAV this run is recording to, when audio.recordSessionsDir is set.</param>
public sealed record AudioStatus(string State, string? Error, string? Input, string? Output, string Stt, string Tts, IReadOnlyList<string> TtsSkipped, string? Recording = null);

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

    public AudioStatus Status => new(_state, _error, _capture?.DeviceName, _render?.DeviceName, Describe(config.Stt),
        _tts?.Active ?? $"not started (will try {string.Join(", then ", config.Tts.Providers)})", _tts?.Skipped ?? [], Recording);

    private static string Describe(SttOptions o) => o.Provider.Equals("whisper", StringComparison.OrdinalIgnoreCase)
        ? $"whisper {o.Model}{(WhisperSpeechToText.Runtime == "unknown" ? "" : $" on {WhisperSpeechToText.Runtime}")}"
        : $"{o.Provider} {o.RemoteModel} at {o.Endpoint}";

    public async Task RunAsync(CancellationToken ct)
    {
        if (!config.Audio.Enabled)
        {
            _state = "off";
            router.Use(fallback);
            logger.LogInformation("[audio] disabled: speech is printed here, and you type with: bspeak utterance post \"...\"");
            return;
        }

        try
        {
            _state = "downloading models";
            var store = new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, logger);
            await store.EnsureCoreAsync(ct);

            _state = "loading models";
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var vad = new SileroVad(store.SileroPath);
            var stt = SpeechEngines.CreateStt(config.Stt, store, http);
            await stt.TranscribeAsync(new float[16_000], ct); // warm up: the first call compiles GPU shaders
            if (stt is WhisperSpeechToText) logger.LogInformation("[stt] whisper {Model} on {Runtime}", config.Stt.Model, WhisperSpeechToText.Runtime);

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
            var observer = new TurnObserver(Turns, logger, StartRecording(), config.Audio);
            var capture = new CapturePipeline(_capture, _render, vad, stt, room, config.Audio, logger, observer);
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
            logger.LogError(ex, "[audio] could not start audio; speech will be printed instead");
            router.Use(fallback);
        }
        finally
        {
            _capture?.Dispose();
            _render?.Dispose();
        }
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
