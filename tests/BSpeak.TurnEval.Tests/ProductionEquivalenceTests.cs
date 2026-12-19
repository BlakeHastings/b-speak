using System.Threading.Channels;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace BSpeak.TurnEval.Tests;

/// <summary>
/// The live floor rule against the harness's reference. Audio goes through the real <see cref="CapturePipeline"/>
/// (resampler, Silero, endpointer, <see cref="UserFloor"/> with the real Smart Turn model answering at once, the room);
/// an observer records every window it saw, the voice probabilities and the floor releases. The same windows and
/// probabilities then go through the harness's <see cref="TurnStrategy"/> two-stage rule with the recommended settings
/// and the cap counted from the ship, with Smart Turn scored on the same windows. Commits and floor openings must
/// match window for window. Skipped when the Silero or Smart Turn model is not downloaded.
/// </summary>
public sealed class ProductionEquivalenceTests(ITestOutputHelper output)
{
    private static string Home => Environment.GetEnvironmentVariable("BSPEAK_HOME") is { Length: > 0 } h
        ? h
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak");

    private static string SileroPath => Path.Combine(Home, "models", "silero_vad.onnx");
    private static string SmartTurnPath => Path.Combine(Home, "models", "smart-turn-v3.2-cpu.onnx");
    private static string CorpusDir => Path.Combine(Home, "eval", "corpus");

    private static string? MissingModels =>
        File.Exists(SileroPath) && File.Exists(SmartTurnPath) ? null : "Silero or Smart Turn is not downloaded (bspeak model pull).";

    private static string? MissingCorpus =>
        MissingModels ?? (File.Exists(Path.Combine(CorpusDir, "ami-ES2002b.D.wav")) ? null : "The AMI corpus is not imported (turneval import-ami).");

    public sealed class ModelsFactAttribute : FactAttribute
    {
        public ModelsFactAttribute() => Skip = MissingModels;
    }

    public sealed class CorpusFactAttribute : FactAttribute
    {
        public CorpusFactAttribute() => Skip = MissingCorpus;
    }

    private sealed class Source : ICaptureSource
    {
        private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>();

        public Source(int rate, float[] audio)
        {
            SampleRate = rate;
            var frame = rate / 100;
            for (var i = 0; i < audio.Length; i += frame)
                _frames.Writer.TryWrite(audio.AsSpan(i, Math.Min(frame, audio.Length - i)).ToArray());
            _frames.Writer.TryComplete();
        }

        public int SampleRate { get; }
        public ChannelReader<float[]> Frames => _frames.Reader;
    }

    /// <summary>Silero, remembering every probability in order.</summary>
    private sealed class RecordingVad(IVoiceActivityDetector inner) : IVoiceActivityDetector
    {
        public List<float> Probabilities { get; } = [];
        public float Probability(float[] window) { var p = inner.Probability(window); Probabilities.Add(p); return p; }
        public void Reset() => inner.Reset();
    }

    private sealed class Recorder : ICaptureObserver
    {
        public List<float[]> Windows { get; } = [];
        public List<int> Commits { get; } = [];
        public int EarlyCommits { get; private set; }
        public List<FloorRelease> Releases { get; } = [];
        public void Window(float[] window, EndpointResult result)
        {
            Windows.Add((float[])window.Clone());
            if (result.Kind == EndpointKind.Committed) Commits.Add(Windows.Count - 1);
            if (result.EarlyAfterMs is not null) EarlyCommits++;
        }
        public void Transcribed(string text) { }
        public void FloorReleased(FloorRelease release) => Releases.Add(release);
    }

    private sealed class InstantStt : ISpeechToText
    {
        public Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default) => Task.FromResult("words");
    }

    private sealed class NoPlayback : IPlayback
    {
        public void Play(PlaybackRequest request) { }
        public void Stop(string speechId) { }
        public void Duck(bool on) { }
        public void PlayEarcon(Earcon earcon) { }
    }

    /// <summary>Smart Turn on the recorded windows, as the harness's cache does (the last 8 s of the range).</summary>
    private sealed class Scorer(SmartTurnDetector detector, IReadOnlyList<float[]> windows) : ITurnEndScorer
    {
        public List<(int End, float P)> Calls { get; } = [];
        public float Probability(int startWindow, int endWindow)
        {
            var start = Math.Max(Math.Max(0, startWindow), endWindow - UserFloor.ModelWindows);
            var audio = new float[(endWindow - start) * Endpointer.WindowSamples];
            for (var i = start; i < endWindow; i++) windows[i].CopyTo(audio, (i - start) * Endpointer.WindowSamples);
            var p = detector.CompletionProbability(audio);
            Calls.Add((endWindow - 1, p));
            return p;
        }
    }

    private async Task Compare(string label, float[] audio, int rate)
    {
        using var silero = new SileroVad(SileroPath);
        using var detector = new SmartTurnDetector(SmartTurnPath, threads: 2);
        var options = new AudioOptions { DeviceSampleRate = rate };
        var vad = new RecordingVad(silero);
        var recorder = new Recorder();
        var production = new List<(long Window, float P)>();
        var floor = new UserFloor(new FloorOptions(), options.OnsetThreshold, a =>
        {
            var p = detector.CompletionProbability(a);
            return Task.FromResult(p);
        });
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), new InMemoryEventLog(), new NoPlayback());
        using var render = new RenderDevice(options);
        var pipeline = new CapturePipeline(new Source(rate, audio), render, vad, new InstantStt(), room, options, NullLogger.Instance, recorder, floor);
        await pipeline.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(10));

        var turn = new TurnOptions { FloorMinSilenceMs = 1200, FloorThreshold = 0.7f, FloorCapMs = 2500, FloorCapFromShip = true };
        var scorer = new Scorer(detector, recorder.Windows);
        var strategy = new TurnStrategy(options, turn, ShipRule.Silence, FloorRule.SmartTurn, scorer);
        var reference = Replay.Run(strategy, recorder.Windows, vad.Probabilities);

        var harnessFloors = reference.Floors.Select(t => (long)Math.Round(t / Replay.WindowSeconds) - 1).ToList();
        var harnessCommits = reference.Commits.Select(c => (int)Math.Round(c.Time / Replay.WindowSeconds) - 1).ToList();
        output.WriteLine($"{label}: {recorder.Windows.Count} windows ({recorder.Windows.Count * Replay.WindowSeconds:F1} s), " +
            $"{recorder.Commits.Count} commits, {recorder.Releases.Count} floor releases " +
            $"({recorder.Releases.Count(r => r.Reason == FloorReleaseReason.SmartTurn)} smart-turn, {recorder.Releases.Count(r => r.Reason == FloorReleaseReason.Cap)} cap), " +
            $"{floor.ModelCalls} Smart Turn calls in production, {scorer.Calls.Count} in the harness");
        output.WriteLine("| Release | Production window (s) | Reason | Probability | Harness floor window (s) |");
        output.WriteLine("|---|---|---|---|---|");
        for (var i = 0; i < Math.Max(recorder.Releases.Count, harnessFloors.Count); i++)
        {
            var p = i < recorder.Releases.Count ? recorder.Releases[i] : (FloorRelease?)null;
            var h = i < harnessFloors.Count ? harnessFloors[i] : (long?)null;
            output.WriteLine($"| {i + 1} | {(p is { } x ? $"{x.Window} ({(x.Window + 1) * Replay.WindowSeconds:F2})" : "none")} | {p?.Reason.ToString() ?? ""} | " +
                $"{(p?.Probability is { } pr ? pr.ToString("F3") : "")} | {(h is { } y ? $"{y} ({(y + 1) * Replay.WindowSeconds:F2})" : "none")} |");
        }

        Assert.Equal(recorder.Windows.Count, vad.Probabilities.Count);
        Assert.Equal(harnessCommits, recorder.Commits);
        Assert.Equal(harnessFloors, recorder.Releases.Select(r => r.Window));
        Assert.All(recorder.Releases, r => Assert.Equal(r.Window, r.CheckedWindow));
        Assert.Equal(scorer.Calls.Count, floor.ModelCalls);
        Assert.NotEmpty(recorder.Releases);
    }

    /// <summary>Probabilities already known, held back until every transcription the harness has started by then is done in production too.</summary>
    private sealed class ReplayVad(IReadOnlyList<float> probabilities, IReadOnlyList<int> runStarts, CompletingStt stt) : IVoiceActivityDetector
    {
        private int _next, _waited;
        public float Probability(float[] window)
        {
            var expected = runStarts.Count(s => s < _next);
            Assert.True(SpinWait.SpinUntil(() => stt.Done >= expected, TimeSpan.FromSeconds(10)), $"window {_next}: {expected} transcriptions expected, {stt.Done} done");
            if (expected > _waited) Thread.Sleep(20); // the engine is done; its task completes a moment later
            _waited = expected;
            return probabilities[_next++];
        }
        public void Reset() { }
    }

    private sealed class CompletingStt : ISpeechToText
    {
        private int _done;
        public int Done => Volatile.Read(ref _done);
        public Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _done);
            return Task.FromResult(Text(audio16k));
        }

        /// <summary>A sentence or half of one, decided by the audio alone.</summary>
        public static string Text(float[] audio) => audio.Length / Endpointer.WindowSamples % 4 == 0 ? "and then" : "A sentence.";
    }

    private sealed class NextWindowTexts : IEagerTranscripts
    {
        public List<int> Starts { get; } = [];
        public EagerText Get(int start, int end, int frames)
        {
            Starts.Add(end - 1);
            return new EagerText(CompletingStt.Text(new float[frames * Endpointer.WindowSamples]), Replay.WindowSeconds * 1000); // ready at the next window, the soonest production can see it
        }
    }

    /// <summary>The early end (issue #56): the same turns end at the same windows in production and in the harness.</summary>
    private async Task CompareEarlyEnds(string label, float[] audio)
    {
        using var silero = new SileroVad(SileroPath);
        using var detector = new SmartTurnDetector(SmartTurnPath, threads: 2);
        var windows = Replay.Windows(audio);
        var probabilities = windows.Select(silero.Probability).ToArray();
        var options = new AudioOptions { DeviceSampleRate = 16_000 };

        var turn = new TurnOptions
        {
            FloorMinSilenceMs = 1200, FloorThreshold = 0.7f, FloorCapMs = 2500, FloorCapFromShip = true,
            SmartSilenceMs = 500, ShipRecheckMs = 100, ShipMinSilenceMs = 600, ShipThreshold = 0.7f, ShipCapMs = 750, ShipText = 1,
        };
        var texts = new NextWindowTexts();
        var reference = Replay.Run(new TurnStrategy(options, turn, ShipRule.SmartTurn, FloorRule.SmartTurn, new Scorer(detector, windows), texts), windows, probabilities);
        var harnessCommits = reference.Commits.Select(c => (int)Math.Round(c.Time / Replay.WindowSeconds) - 1).ToList();
        var harnessFloors = reference.Floors.Select(t => (long)Math.Round(t / Replay.WindowSeconds) - 1).ToList();

        Task<float> Judge(float[] a) => Task.FromResult(detector.CompletionProbability(a));
        var recorder = new Recorder();
        var stt = new CompletingStt();
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), new InMemoryEventLog(), new NoPlayback());
        using var render = new RenderDevice(options);
        var pipeline = new CapturePipeline(new Source(16_000, [.. audio, .. new float[Endpointer.WindowSamples]]), render, new ReplayVad([.. probabilities, 0f, 0f], texts.Starts, stt), stt, room, options,
            NullLogger.Instance, recorder, new UserFloor(new FloorOptions(), options.OnsetThreshold, Judge), earlyEnd: new EarlyEnd(new EarlyEndOptions(), Judge));
        await pipeline.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(10));

        output.WriteLine($"{label}: {recorder.Commits.Count} commits, {recorder.EarlyCommits} early, {recorder.Releases.Count} floor releases");
        Assert.Equal(harnessCommits, recorder.Commits);
        Assert.Equal(harnessFloors, recorder.Releases.Select(r => r.Window));
        Assert.True(recorder.EarlyCommits > 0);
    }

    [ModelsFact]
    public async Task The_live_early_end_matches_the_harness_on_the_kokoro_fixtures()
    {
        var (heart, rate) = WavAudio.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "kokoro-af_heart-meeting.wav")));
        var michael = Kokoro("kokoro-am_michael-meeting.wav");
        float[] Silence(double s) => new float[(int)(s * rate)];
        float[] audio = [.. Silence(0.5), .. heart, .. Silence(3.5), .. michael.AsSpan(0, (int)(1.7 * rate)), .. Silence(3.2), .. michael, .. Silence(1.0), .. heart, .. Silence(4)];
        await CompareEarlyEnds("kokoro fixtures", Resampling.Resample(audio, rate, 16_000));
    }

    [CorpusFact]
    public async Task The_live_early_end_matches_the_harness_on_an_ami_slice()
    {
        var (samples, rate) = WavAudio.Decode(File.ReadAllBytes(Path.Combine(CorpusDir, "ami-ES2002b.D.wav")));
        Assert.Equal(16_000, rate);
        await CompareEarlyEnds("ami-ES2002b.D 1980 to 2220 s", samples.AsSpan(1980 * rate, 240 * rate).ToArray());
    }

    private static float[] Kokoro(string name) =>
        WavAudio.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))).Samples;

    [ModelsFact]
    public async Task The_live_floor_matches_the_harness_on_the_kokoro_fixtures()
    {
        var rate = WavAudio.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "kokoro-af_heart-meeting.wav"))).SampleRate;
        float[] Silence(double s) => new float[(int)(s * rate)];
        var heart = Kokoro("kokoro-af_heart-meeting.wav");
        var michael = Kokoro("kokoro-am_michael-meeting.wav");
        // A finished sentence and a long pause; the same sentence cut mid-thought ("that the") and a pause; a pause
        // too short for the floor; the full sentence again.
        float[] audio =
        [
            .. Silence(0.5), .. heart, .. Silence(3.5),
            .. michael.AsSpan(0, (int)(1.7 * rate)), .. Silence(3.2),
            .. michael, .. Silence(1.0), .. heart, .. Silence(4),
        ];
        await Compare("kokoro fixtures", audio, rate);
    }

    [CorpusFact]
    public async Task The_live_floor_matches_the_harness_on_an_ami_slice()
    {
        // Four minutes of ES2002b participant D, raw headset audio (other people's voices left in, so plenty of
        // onsets, noise and holds), including the turn ending "... us" at 2165.82 s.
        var (samples, rate) = WavAudio.Decode(File.ReadAllBytes(Path.Combine(CorpusDir, "ami-ES2002b.D.wav")));
        var slice = samples.AsSpan(1980 * rate, 240 * rate).ToArray();
        await Compare("ami-ES2002b.D 1980 to 2220 s", slice, rate);
    }
}
