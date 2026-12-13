using BSpeak.Application;
using BSpeak.Infrastructure.Audio;

namespace BSpeak.Infrastructure.Tests;

/// <summary>
/// The capture side's floor rule on synthetic voice probabilities, with a fake end of turn model. The clock is the
/// window index (32 ms each). With today's defaults: 20 windows of speech (0 to 19), then silence; the endpointer ships
/// at window 42 (23 windows of silence). The floor's minimum silence of 1200 ms is 38 windows (first check at window
/// 57), the recheck 300 ms is 9 windows, the cap 2500 ms is 78 windows counted from the last speech before the ship
/// (window 97), and the fixed gap 1000 ms is 31 windows after the ship (window 73).
/// </summary>
public sealed class UserFloorTests
{
    private sealed class Run
    {
        private readonly Endpointer _endpointer = new(new AudioOptions());
        public UserFloor Floor { get; }
        public List<FloorRelease> Releases { get; } = [];
        public List<int> Commits { get; } = [];
        public int Index { get; private set; } = -1;

        public Run(Func<float[], Task<float>>? judge) =>
            Floor = new UserFloor(new FloorOptions(), new AudioOptions().OnsetThreshold, judge);

        public Run Feed(float probability, int windows)
        {
            for (var i = 0; i < windows; i++)
            {
                Index++;
                var window = new float[Endpointer.WindowSamples];
                window[0] = Index;  // so the judge can tell which windows it heard
                var result = _endpointer.Process(window, probability);
                if (result.Kind == EndpointKind.Committed) Commits.Add(Index);
                if (Floor.Observe(window, probability, result, _endpointer.Speaking, _endpointer.SegmentWindows) is { } r) Releases.Add(r);
            }
            return this;
        }
    }

    /// <summary>A model that answers at once and remembers which windows it heard.</summary>
    private sealed class FakeModel(Func<int, float> answerForLastWindow)
    {
        public List<(int First, int Last)> Calls { get; } = [];

        public Task<float> Judge(float[] audio)
        {
            var first = (int)audio[0];
            var last = (int)audio[^Endpointer.WindowSamples];
            Calls.Add((first, last));
            return Task.FromResult(answerForLastWindow(last));
        }
    }

    [Fact]
    public void Done_at_the_minimum_silence_opens_the_floor_then()
    {
        var model = new FakeModel(_ => 0.9f);
        var run = new Run(model.Judge).Feed(0.9f, 20).Feed(0f, 100);
        Assert.Equal([42], run.Commits);
        var release = Assert.Single(run.Releases);
        Assert.Equal(new FloorRelease(57, 57, FloorReleaseReason.SmartTurn, 0.9f), release);
        Assert.Equal((0, 57), Assert.Single(model.Calls));  // the turn from its onset, up to and including the check window
    }

    [Fact]
    public void Not_done_holds_the_floor_rechecks_and_the_cap_opens_it()
    {
        var model = new FakeModel(_ => 0.1f);
        var run = new Run(model.Judge).Feed(0.9f, 20).Feed(0f, 120);
        Assert.Equal([57, 66, 75, 84, 93], model.Calls.Select(c => c.Last));
        Assert.Equal(new FloorRelease(97, 97, FloorReleaseReason.Cap, null), Assert.Single(run.Releases));
        Assert.Equal(5, run.Floor.ModelCalls);
    }

    [Fact]
    public void The_cap_counts_from_the_ship_so_noise_after_it_cannot_stretch_it()
    {
        var model = new FakeModel(_ => 0.1f);
        // A single loud window at 70: not enough to announce an onset, but it starts the silence count over.
        var run = new Run(model.Judge).Feed(0.9f, 20).Feed(0f, 50).Feed(0.6f, 1).Feed(0f, 80);
        Assert.Equal([57, 66], model.Calls.Select(c => c.Last));  // the next check would have been 38 windows after 70
        Assert.Equal(97, Assert.Single(run.Releases).Window);
    }

    [Fact]
    public void Speaking_again_during_the_hold_keeps_it_shut_and_starts_over()
    {
        var model = new FakeModel(_ => 0.9f);
        // Resume at window 50 (announced at 54), before the first check at 57; that part ships at window 92.
        var run = new Run(model.Judge).Feed(0.9f, 20).Feed(0f, 30).Feed(0.9f, 20).Feed(0f, 80);
        Assert.Equal([42, 92], run.Commits);
        var release = Assert.Single(run.Releases);
        Assert.Equal(69 + 38, release.Window);                     // 38 windows of silence after the second part
        Assert.Equal((0, 107), Assert.Single(model.Calls));        // it heard both parts, from the first onset
    }

    [Fact]
    public void The_floor_never_opens_without_a_ship_and_never_while_you_speak()
    {
        var model = new FakeModel(_ => 0.9f);
        var run = new Run(model.Judge).Feed(0f, 200).Feed(0.9f, 300);  // silence, then speech that never stops
        Assert.Empty(run.Releases);
        Assert.Empty(model.Calls);
    }

    [Fact]
    public void Zeroed_audio_while_an_agent_plays_cannot_release_a_floor_for_a_turn_that_did_not_happen()
    {
        // MuteMicWhilePlaying zeroes the windows: voice detection says 0 throughout. Silence alone is not a turn.
        var model = new FakeModel(_ => 0.9f);
        var run = new Run(model.Judge).Feed(0f, 500);
        Assert.Empty(run.Releases);

        // After a real turn the floor opens once, and the zeroed silence after that opens nothing more.
        run.Feed(0.9f, 20).Feed(0f, 500);
        Assert.Single(run.Releases);
    }

    [Theory]
    [InlineData(true)]   // throws on the capture thread
    [InlineData(false)]  // fails on the worker
    public void A_failing_model_falls_back_to_the_fixed_gap_for_good(bool throwsAtOnce)
    {
        var calls = 0;
        Task<float> Judge(float[] audio)
        {
            calls++;
            var error = new InvalidOperationException("onnx exploded");
            return throwsAtOnce ? throw error : Task.FromException<float>(error);
        }
        var run = new Run(Judge).Feed(0.9f, 20).Feed(0f, 100);
        Assert.Equal(new FloorRelease(73, 73, FloorReleaseReason.Fallback, null), Assert.Single(run.Releases));
        Assert.False(run.Floor.UsesSmartTurn);
        Assert.Contains("onnx exploded", run.Floor.FallbackReason);
        Assert.StartsWith("fallback", run.Floor.Mode);

        run.Feed(0.9f, 20).Feed(0f, 100);                         // the next turn does not ask again
        Assert.Equal(1, calls);
        Assert.Equal(120 + 19 + 23 + 31, run.Releases[1].Window);
    }

    [Fact]
    public void Without_a_model_the_floor_opens_the_fixed_gap_after_you_stop()
    {
        var run = new Run(judge: null).Feed(0.9f, 20).Feed(0f, 100);
        Assert.Equal(new FloorRelease(73, 73, FloorReleaseReason.Fallback, null), Assert.Single(run.Releases));
        Assert.StartsWith("fallback (no end of turn model)", run.Floor.Mode);
    }

    [Fact]
    public void Without_a_model_speaking_again_inside_the_gap_holds_the_floor()
    {
        // Ship at 42; speech again from 60 (announced at 64, before 73); the second part ships at 102; the floor 31 later.
        var run = new Run(judge: null).Feed(0.9f, 20).Feed(0f, 40).Feed(0.9f, 20).Feed(0f, 60);
        Assert.Equal(102 + 31, Assert.Single(run.Releases).Window);
    }

    [Fact]
    public void An_answer_that_comes_back_later_opens_the_floor_when_it_arrives()
    {
        var pending = new TaskCompletionSource<float>();
        var run = new Run(_ => pending.Task).Feed(0.9f, 20).Feed(0f, 40);  // through window 59: asked at 57
        Assert.Empty(run.Releases);
        pending.SetResult(0.95f);
        run.Feed(0f, 5);
        Assert.Equal(new FloorRelease(60, 57, FloorReleaseReason.SmartTurn, 0.95f), Assert.Single(run.Releases));
    }

    [Fact]
    public void An_answer_about_a_pause_you_already_ended_is_dropped()
    {
        var answers = new Queue<TaskCompletionSource<float>>();
        var run = new Run(_ => { var t = new TaskCompletionSource<float>(); answers.Enqueue(t); return t.Task; });
        run.Feed(0.9f, 20).Feed(0f, 39);                            // asked at 57, through window 58
        run.Feed(0.9f, 1);                                           // a sound at 59: the pause the model judged is over
        answers.Dequeue().SetResult(0.99f);
        run.Feed(0f, 30);                                            // 30 windows: short of a new check (38) and the cap
        Assert.Empty(run.Releases);
    }
}
