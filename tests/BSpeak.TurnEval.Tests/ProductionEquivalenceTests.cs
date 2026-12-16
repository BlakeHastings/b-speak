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
        public List<FloorRelease> Releases { get; } = [];
        public void Window(float[] window, EndpointResult result)
        {
            Windows.Add((float[])window.Clone());
            if (result.Kind == EndpointKind.Committed) Commits.Add(Windows.Count - 1);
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
