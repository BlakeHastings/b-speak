using System.Text.Json;
using System.Threading.Channels;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Host;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace BSpeak.Infrastructure.Tests;

/// <summary>Mic frames from memory instead of a device. Completes after the last frame unless kept open.</summary>
internal sealed class FakeCaptureSource : ICaptureSource
{
    private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>();

    public FakeCaptureSource(int sampleRate, float[] audio, int frameSamples, bool keepOpen = false)
    {
        SampleRate = sampleRate;
        for (var i = 0; i < audio.Length; i += frameSamples)
            _frames.Writer.TryWrite(audio.AsSpan(i, Math.Min(frameSamples, audio.Length - i)).ToArray());
        if (!keepOpen) _frames.Writer.TryComplete();
    }

    public int SampleRate { get; }
    public ChannelReader<float[]> Frames => _frames.Reader;
}

/// <summary>Speech when a window is loud enough: deterministic, and needs no model.</summary>
internal sealed class EnergyVad : IVoiceActivityDetector
{
    public float Probability(float[] window)
    {
        var sum = 0.0;
        foreach (var s in window) sum += s * s;
        return Math.Sqrt(sum / window.Length) > 0.01 ? 0.95f : 0.02f;
    }

    public void Reset() { }
}

internal sealed class CountingStt : ISpeechToText
{
    private int _n;

    public Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default) =>
        Task.FromResult($"fixture utterance {++_n} ({audio16k.Length / 16_000.0:F2} s of audio)");
}

internal sealed class NoPlayback : IPlayback
{
    public void Play(PlaybackRequest request) { }
    public void Stop(string speechId) { }
    public void Duck(bool on) { }
    public void PlayEarcon(Earcon earcon) { }
}

internal sealed class FakeLifetime(CancellationTokenSource stop) : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => stop.Token;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => stop.Cancel();
}

internal sealed class TestOutputLogger(ITestOutputHelper output) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try { output.WriteLine(formatter(state, exception)); } catch (InvalidOperationException) { } // after the test ended
    }
}

public sealed class SessionWavTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bspeak-wav-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Reads a file another handle still has open for writing, as a reader would after a crash.</summary>
    private static byte[] ReadShared(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    private static float[] Ramp(int n) => Enumerable.Range(0, n).Select(i => (i % 1000) / 1000f - 0.5f).ToArray();

    [Fact]
    public void A_closed_recording_reads_back_whole_and_is_a_standard_wav()
    {
        var path = Path.Combine(_dir, "closed.wav");
        var audio = Ramp(40_000);
        using (var w = new SessionWavWriter(path, 16_000)) w.Write(audio);

        var (samples, rate) = SessionWav.Read(path);
        Assert.Equal(16_000, rate);
        Assert.Equal(audio, samples);

        var (decoded, decodedRate) = WavAudio.Decode(ReadShared(path)); // any WAV reader, trusting the header
        Assert.Equal(16_000, decodedRate);
        Assert.Equal(40_000, decoded.Length);
    }

    [Fact]
    public void An_abruptly_closed_recording_reads_back_with_the_right_length()
    {
        var path = Path.Combine(_dir, "crashed.wav");
        var w = new SessionWavWriter(path, 16_000);
        w.Write(Ramp(16_000));
        w.PatchHeader();              // the last periodic patch said one second
        w.Write(Ramp(8_000));
        w.Flush();                    // the bytes reached the OS, then the process died: no final patch, no dispose

        var (samples, _) = SessionWav.Read(path);
        Assert.Equal(24_000, samples.Length);
        Assert.Equal(Ramp(8_000), samples[16_000..]);

        // A reader that trusts the stale header still gets a valid WAV, up to the last patch.
        Assert.Equal(16_000, WavAudio.Decode(ReadShared(path)).Samples.Length);
        w.Dispose();
    }

    [Fact]
    public void A_recording_whose_header_was_never_patched_reads_back_whole()
    {
        var path = Path.Combine(_dir, "unpatched.wav");
        var w = new SessionWavWriter(path, 16_000);
        w.Write(Ramp(5_000));
        w.Flush();

        Assert.Equal(5_000, SessionWav.Read(path).Samples.Length);
        Assert.Equal(5_000, WavAudio.Decode(ReadShared(path)).Samples.Length); // 0 length means read to the end
        w.Dispose();
    }
}

public sealed class SessionRecordingTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bspeak-rec-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string SileroPath => Path.Combine(
        Environment.GetEnvironmentVariable("BSPEAK_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak"),
        "models", "silero_vad.onnx");

    /// <summary>
    /// The fixture sentence with a 1.6 s pause inserted at its quietest point between 35% and 65% of the way
    /// through, like someone stopping to think mid-instruction, then a second of silence to end the turn.
    /// </summary>
    private static (float[] Audio, int Rate, double PauseAt) WithMidSentencePause(string fixture)
    {
        var (speech, rate) = WavAudio.Decode(File.ReadAllBytes(Fixture(fixture)));
        var hop = rate / 50;
        var best = -1;
        var bestEnergy = double.MaxValue;
        for (var start = (int)(speech.Length * 0.35); start + hop < speech.Length * 0.65; start += hop / 2)
        {
            var e = 0.0;
            for (var i = start; i < start + hop; i++) e += speech[i] * speech[i];
            if (e < bestEnergy) { bestEnergy = e; best = start + hop / 2; }
        }
        var pause = new float[(int)(rate * 1.6)];
        var tail = new float[rate];
        return ([.. speech[..best], .. pause, .. speech[best..], .. tail], rate, best / (double)rate);
    }

    [Fact]
    public async Task A_fixture_with_a_mid_sentence_pause_records_a_probable_cut_off()
    {
        var (audio, rate, pauseAt) = WithMidSentencePause("kokoro-af_heart-meeting.wav");
        using var silero = File.Exists(SileroPath) ? new SileroVad(SileroPath) : null;
        IVoiceActivityDetector vad = silero is not null ? silero : new EnergyVad();
        output.WriteLine($"fixture at {rate} Hz, {audio.Length / (double)rate:F2} s, 1.6 s pause inserted at {pauseAt:F2} s; vad: {(silero is null ? "energy" : "silero")}");

        var options = new AudioOptions { DeviceSampleRate = rate };
        var metrics = new TurnMetrics();
        var logger = new TestOutputLogger(output);
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), new InMemoryEventLog(), new NoPlayback());
        var recorder = SessionRecorder.Start(_dir, DateTimeOffset.Now, logger);
        var observer = new TurnObserver(metrics, logger, recorder, options);
        using var render = new RenderDevice(options);
        var pipeline = new CapturePipeline(new FakeCaptureSource(rate, audio, rate / 100), render, vad, new CountingStt(), room, options, logger, observer);

        await pipeline.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        observer.Dispose();

        var jsonl = File.ReadAllText(recorder.EventsPath);
        output.WriteLine("---- " + Path.GetFileName(recorder.EventsPath));
        output.WriteLine(jsonl);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "bspeak-b4-fixture-run.jsonl"), jsonl);

        var events = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        string Type(JsonElement e) => e.GetProperty("type").GetString()!;
        Assert.Equal("session", Type(events[0]));
        Assert.Equal("end", Type(events[^1]));
        Assert.Equal(2, events.Count(e => Type(e) == "committed"));
        Assert.Equal(2, events.Count(e => Type(e) == "transcript"));
        var cutOff = Assert.Single(events, e => Type(e) == "probable-cut-off");
        Assert.InRange(cutOff.GetProperty("resumedAfterSeconds").GetDouble(), 0.5, 2.0);
        var stats = metrics.Snapshot();
        Assert.Equal(new TurnStats(2, 0, 1, 0, 2.0, 1.5), stats with { FloorReleases = new FloorReleaseCounts(0, 0, 0) });
        // No Smart Turn given: the fixed gap opened the floor, once after the first part (the 1.6 s pause is longer
        // than the 1 s gap) and once after the end, and each release is in the recording.
        var releases = events.Where(e => Type(e) == "floor-released").ToList();
        Assert.Equal(new FloorReleaseCounts(0, 0, releases.Count), stats.FloorReleases);
        Assert.All(releases, r => Assert.Equal("fallback", r.GetProperty("reason").GetString()));
        Assert.InRange(releases.Count, 1, 2);

        // The WAV is the endpointer's input: every whole 32 ms window of the fixture, resampled to 16 kHz.
        var (samples, wavRate) = SessionWav.Read(recorder.WavPath);
        Assert.Equal(16_000, wavRate);
        Assert.Equal(events[^1].GetProperty("sample").GetInt64(), samples.Length);
        Assert.InRange(samples.Length, audio.Length * 16_000L / rate - 2 * Endpointer.WindowSamples, audio.Length * 16_000L / rate);
    }

    [Fact]
    public void An_early_commit_is_recorded_as_one_and_a_timed_one_as_before()
    {
        var dir = Directory.CreateTempSubdirectory("bspeak-early-").FullName;
        try
        {
            var metrics = new TurnMetrics();
            var recorder = SessionRecorder.Start(dir, DateTimeOffset.Now, NullLogger.Instance);
            var early = new EarlyEnd(new EarlyEndOptions(), _ => Task.FromResult(1f));
            using (var observer = new TurnObserver(metrics, NullLogger.Instance, recorder, new AudioOptions(), earlyEnd: early))
            {
                var window = new float[Endpointer.WindowSamples];
                observer.Window(window, new EndpointResult(EndpointKind.Committed, window, EarlyAfterMs: 608));
                observer.Window(window, new EndpointResult(EndpointKind.Committed, window));
            }
            var lines = File.ReadAllLines(recorder.EventsPath).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal(600, lines[0].GetProperty("earlyEnd").GetProperty("minSilenceMs").GetInt32());
            var commits = lines.Where(l => l.GetProperty("type").GetString() == "committed").ToList();
            Assert.Equal(608, commits[0].GetProperty("earlyAfterMs").GetInt32());
            Assert.False(commits[1].TryGetProperty("earlyAfterMs", out _));
            Assert.Equal(1, lines[^1].GetProperty("earlyEnds").GetInt32());
            Assert.Equal((2, 1), (metrics.Snapshot().Commits, metrics.Snapshot().EarlyEnds));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_empty_room_stop_flushes_and_closes_the_recording()
    {
        var options = new AudioOptions();
        var log = new InMemoryEventLog();
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), log, new NoPlayback(), TimeSpan.FromMilliseconds(200));
        var recorder = SessionRecorder.Start(_dir, DateTimeOffset.Now, NullLogger.Instance);
        var observer = new TurnObserver(new TurnMetrics(), NullLogger.Instance, recorder, options);
        using var render = new RenderDevice(options);
        // Three seconds of mic audio queued, and the device never ends on its own, like a real one.
        var source = new FakeCaptureSource(48_000, new float[48_000 * 3], 480, keepOpen: true);
        var pipeline = new CapturePipeline(source, render, new EnergyVad(), new CountingStt(), room, options, NullLogger.Instance, observer);

        using var stopping = new CancellationTokenSource();
        var capture = AudioRuntime.RunCaptureAsync(pipeline, observer, log, stopping.Token);
        var tick = HostApp.TickAsync(room, new FakeLifetime(stopping), NullLogger.Instance, stopping.Token);
        room.Join("Atlas");
        room.Leave("Atlas");

        await Task.WhenAll(capture, tick).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(room.ShouldShutDown);
        var bytes = File.ReadAllBytes(recorder.WavPath);
        Assert.Equal(bytes.Length - SessionWavWriter.HeaderBytes, BitConverter.ToInt32(bytes, 40)); // header patched on close
        var recorded = SessionWav.Read(recorder.WavPath).Samples.Length;
        Assert.InRange(recorded, 40_000, 48_000); // all three seconds made it to disk, give or take the resampler's latency
        var last = JsonDocument.Parse(File.ReadAllLines(recorder.EventsPath)[^1]).RootElement;
        Assert.Equal("end", last.GetProperty("type").GetString());
        Assert.Equal(recorded, last.GetProperty("sample").GetInt64());
    }
}
