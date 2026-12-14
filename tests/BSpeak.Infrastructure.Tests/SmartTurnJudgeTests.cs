using BSpeak.Application;
using BSpeak.Host;

namespace BSpeak.Infrastructure.Tests;

/// <summary>
/// The host disposes Smart Turn's ONNX session when it stops (issue #4). A call can still be running on the thread
/// pool at that moment, so the session must outlive it and be disposed when it finishes, never under it.
/// </summary>
public sealed class SmartTurnJudgeTests
{
    /// <summary>A detector that can be held mid-call, and that records being disposed and being used after that.</summary>
    private sealed class FakeDetector : IEndOfTurnDetector, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new(initialState: true);
        public int Disposals;
        public bool UsedAfterDispose;

        public float CompletionProbability(ReadOnlySpan<float> audio16k)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
            if (Volatile.Read(ref Disposals) > 0) UsedAfterDispose = true;
            return 0.9f;
        }

        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    [Fact]
    public async Task Stopping_while_idle_disposes_the_detector_at_once()
    {
        var detector = new FakeDetector();
        var judge = new SmartTurnJudge(detector);
        Assert.Equal(0.9f, await judge.Judge(new float[16_000]));

        judge.Dispose();
        Assert.Equal(1, detector.Disposals);

        judge.Dispose();
        Assert.Equal(1, detector.Disposals);
    }

    [Fact]
    public async Task A_call_still_running_at_the_stop_finishes_before_the_detector_is_disposed()
    {
        var detector = new FakeDetector();
        detector.Release.Reset();
        var judge = new SmartTurnJudge(detector);

        var running = judge.Judge(new float[16_000]);
        Assert.True(detector.Entered.Wait(TimeSpan.FromSeconds(10)));

        judge.Dispose();
        Assert.Equal(0, detector.Disposals);

        detector.Release.Set();
        Assert.Equal(0.9f, await running);
        Assert.False(detector.UsedAfterDispose);
        Assert.Equal(1, detector.Disposals);
    }

    [Fact]
    public async Task A_call_after_the_stop_fails_instead_of_touching_the_disposed_session()
    {
        var detector = new FakeDetector();
        var judge = new SmartTurnJudge(detector);
        judge.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => judge.Judge(new float[16_000]));
        Assert.False(detector.Entered.IsSet);
        Assert.Equal(1, detector.Disposals);
    }
}
