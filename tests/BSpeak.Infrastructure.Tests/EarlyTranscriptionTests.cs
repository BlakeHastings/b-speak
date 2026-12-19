using System.Threading.Channels;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Infrastructure.Tests;

/// <summary>Issue #56: speech to text starts during the pause, and only a run for exactly what was committed is ever used.</summary>
public sealed class EarlyTranscriptionTests
{
    /// <summary>A pipeline fed one window at a time, which returns once the window has been handled.</summary>
    internal sealed class Rig : ICaptureSource, IVoiceActivityDetector, ICaptureObserver, IAsyncDisposable
    {
        private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>();
        private readonly Feeder _feeder;
        private readonly CancellationTokenSource _stop = new();
        private readonly RenderDevice _render;
        private readonly Task _run;
        private int _fed;

        public Rig(AudioOptions? options = null, UserFloor? floor = null, EarlyEnd? earlyEnd = null)
        {
            options ??= new AudioOptions();
            options.DeviceSampleRate = 16_000;
            _feeder = new Feeder(_frames.Reader);
            _render = new RenderDevice(options);
            Room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), Log, new NoPlayback());
            var pipeline = new CapturePipeline(this, _render, this, Stt, Room, options, NullLogger.Instance, this, floor, earlyEnd: earlyEnd);
            // The resampler keeps 128 samples back for its filter: give it those, so that each window fed comes out at once.
            _frames.Writer.TryWrite(new float[160]);
            _fed = 1;
            _run = pipeline.RunAsync(_stop.Token);
        }

        public InMemoryEventLog Log { get; } = new();
        /// <summary>The frames, counting a frame as done once the pipeline comes back for more.</summary>
        private sealed class Feeder(ChannelReader<float[]> inner) : ChannelReader<float[]>
        {
            private int _read, _done;
            public int Done => Volatile.Read(ref _done);
            public override bool TryRead(out float[] item)
            {
                Volatile.Write(ref _done, _read);
                if (!inner.TryRead(out item!)) return false;
                _read++;
                return true;
            }
            public override ValueTask<bool> WaitToReadAsync(CancellationToken ct = default) => inner.WaitToReadAsync(ct);
        }

        public RoomService Room { get; }
        public HeldStt Stt { get; } = new();
        public List<int> Commits { get; } = [];
        public List<EndpointResult> Results { get; } = [];
        public List<string> Transcribed { get; } = [];

        public int SampleRate => 16_000;
        public ChannelReader<float[]> Frames => _feeder;

        /// <summary>The window's level is its voice probability.</summary>
        public float Probability(float[] window) => window[^1];
        public void Reset() { }

        public void Window(float[] window, EndpointResult result)
        {
            Results.Add(result);
            if (result.Kind == EndpointKind.Committed) Commits.Add(Results.Count - 1);
        }

        void ICaptureObserver.Transcribed(string text) { lock (Transcribed) Transcribed.Add(text); }

        public IReadOnlyList<string> Utterances => [.. Log.After(0).Select(e => e.Event).OfType<UserSpoke>().Select(u => u.Text)];

        /// <summary>Feeds this many windows of this voice probability.</summary>
        public async Task Feed(int windows, float probability)
        {
            for (var i = 0; i < windows; i++)
            {
                var window = new float[Endpointer.WindowSamples];
                Array.Fill(window, probability);
                _frames.Writer.TryWrite(window);
                _fed++;
                await Until(() => _feeder.Done >= _fed);
            }
        }

        public Task Speak(int windows = 20) => Feed(windows, 0.9f);
        public Task Pause(int windows) => Feed(windows, 0f);

        public static async Task Until(Func<bool> done)
        {
            var give = DateTime.UtcNow.AddSeconds(20);
            for (var tries = 0; !done(); tries++)
            {
                if (DateTime.UtcNow > give) throw new TimeoutException();
                if (tries < 2000) await Task.Yield();
                else await Task.Delay(1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _run; } catch (OperationCanceledException) { }
            _render.Dispose();
        }
    }

    /// <summary>Speech to text whose runs the test finishes by hand.</summary>
    internal sealed class HeldStt : ISpeechToText
    {
        public sealed record Call(float[] Audio, CancellationToken Token, TaskCompletionSource<string> Text);

        private readonly List<Call> _calls = [];

        /// <summary>False: a run goes on to its end even when cancelled, as an engine may.</summary>
        public bool HonoursCancellation { get; set; } = true;

        public int Count { get { lock (_calls) return _calls.Count; } }
        public Call this[int i] { get { lock (_calls) return _calls[i]; } }

        public Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
        {
            var call = new Call(audio16k, ct, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (HonoursCancellation) ct.Register(() => call.Text.TrySetCanceled(ct));
            lock (_calls) _calls.Add(call);
            return call.Text.Task;
        }
    }

    private const int Quiet = 6;  // 200 ms in windows
    private const int End = 23;   // 750 ms in windows

    [Fact]
    public async Task The_run_started_during_the_pause_is_the_turns_transcript_and_the_turn_ends_when_it_always_did()
    {
        await using var rig = new Rig();
        await rig.Speak();
        await rig.Pause(Quiet - 1);
        Assert.Equal(0, rig.Stt.Count);
        await rig.Pause(1);
        await Rig.Until(() => rig.Stt.Count == 1);
        rig.Stt[0].Text.SetResult("hello there.");
        await rig.Pause(End - Quiet - 1);
        Assert.Empty(rig.Commits);
        Assert.Empty(rig.Utterances); // ready, but the turn has not ended
        await rig.Pause(1);
        Assert.Equal([20 + End - 1], rig.Commits);
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["hello there."], rig.Utterances);
        Assert.Equal(1, rig.Stt.Count);
        // The same length as the committed audio: a rule on the length cannot tell them apart.
        Assert.Equal(rig.Results[^1].Audio!.Length, rig.Stt[0].Audio.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carrying_on_throws_the_run_away_and_its_text_never_surfaces(bool honoursCancellation)
    {
        await using var rig = new Rig();
        rig.Stt.HonoursCancellation = honoursCancellation;
        await rig.Speak();
        await rig.Pause(Quiet + 2);
        await Rig.Until(() => rig.Stt.Count == 1);
        await rig.Speak();
        await Rig.Until(() => rig.Stt[0].Token.IsCancellationRequested);
        if (!honoursCancellation) rig.Stt[0].Text.SetResult("the first half");
        await rig.Pause(Quiet);
        await Rig.Until(() => rig.Stt.Count == 2);
        rig.Stt[1].Text.SetResult("the first half and the rest.");
        await rig.Pause(End);
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["the first half and the rest."], rig.Utterances);
        Assert.Equal(["the first half and the rest."], rig.Transcribed);
        Assert.Equal(2, rig.Stt.Count);
        Assert.True(rig.Stt[1].Audio.Length > rig.Stt[0].Audio.Length);
    }

    [Fact]
    public async Task Faint_voice_after_the_run_started_makes_it_stale_even_when_the_turn_goes_on_to_commit()
    {
        await using var rig = new Rig();
        await rig.Speak();
        await rig.Pause(Quiet);
        await Rig.Until(() => rig.Stt.Count == 1);
        await rig.Pause(End - Quiet - 3);
        // Above the offset threshold, below the onset: the endpointer counts it as silence, but it was not transcribed.
        await rig.Feed(1, 0.4f);
        await rig.Pause(2);
        Assert.Equal([20 + End - 1], rig.Commits);
        Assert.True(rig.Stt[0].Token.IsCancellationRequested);
        await Rig.Until(() => rig.Stt.Count == 2);
        Assert.Same(rig.Results[^1].Audio, rig.Stt[1].Audio);
        rig.Stt[1].Text.SetResult("all of it.");
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["all of it."], rig.Utterances);
    }

    [Fact]
    public async Task Back_to_back_turns_arrive_in_order_even_when_the_second_is_transcribed_first()
    {
        await using var rig = new Rig();
        await rig.Speak();
        await rig.Pause(End);
        await rig.Speak();
        await rig.Pause(End);
        Assert.Equal(2, rig.Commits.Count);
        await Rig.Until(() => rig.Stt.Count == 2);
        rig.Stt[1].Text.SetResult("second.");
        await Task.Delay(50);
        Assert.Empty(rig.Transcribed);
        rig.Stt[0].Text.SetResult("first.");
        await Rig.Until(() => rig.Transcribed.Count == 2);
        Assert.Equal(["first.", "second."], rig.Transcribed);
    }

    [Fact]
    public async Task Nothing_starts_early_while_a_committed_turn_still_waits_for_speech_to_text()
    {
        await using var rig = new Rig();
        foreach (var _ in Enumerable.Range(0, 2)) { await rig.Speak(); await rig.Pause(End); }
        await Rig.Until(() => rig.Stt.Count == 2); // the worker is on the first turn; the second waits with its run
        await rig.Speak();
        await rig.Pause(End);
        Assert.Equal(2, rig.Stt.Count);
        rig.Stt[0].Text.SetResult("first.");
        rig.Stt[1].Text.SetResult("second.");
        await Rig.Until(() => rig.Stt.Count == 3);
        rig.Stt[2].Text.SetResult("third.");
        await Rig.Until(() => rig.Transcribed.Count == 3);
        Assert.Equal(["first.", "second.", "third."], rig.Transcribed);
    }

    [Fact]
    public async Task A_run_that_fails_is_transcribed_again_once_the_turn_ends()
    {
        await using var rig = new Rig();
        await rig.Speak();
        await rig.Pause(Quiet);
        await Rig.Until(() => rig.Stt.Count == 1);
        rig.Stt[0].Text.SetException(new InvalidOperationException("no"));
        await rig.Pause(End - Quiet);
        await Rig.Until(() => rig.Stt.Count == 2);
        rig.Stt[1].Text.SetResult("again.");
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["again."], rig.Utterances);
    }

    [Fact]
    public async Task A_sound_too_short_to_be_speech_starts_nothing()
    {
        await using var rig = new Rig();
        await rig.Speak(6);
        await rig.Pause(End + 2);
        Assert.Contains(rig.Results, r => r.Kind == EndpointKind.Abandoned);
        Assert.Equal(0, rig.Stt.Count);
    }

    [Fact]
    public async Task Zero_turns_it_off()
    {
        await using var rig = new Rig(new AudioOptions { TranscribeAfterSilenceMs = 0 });
        await rig.Speak();
        await rig.Pause(End - 1);
        Assert.Equal(0, rig.Stt.Count);
        await rig.Pause(1);
        await Rig.Until(() => rig.Stt.Count == 1);
        Assert.Same(rig.Results[^1].Audio, rig.Stt[0].Audio);
    }
}
