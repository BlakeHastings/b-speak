using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.TurnEval;

/// <summary>One transcription started during a pause, and what became of it.</summary>
/// <param name="StartedAt">The window (its end) at which it started.</param>
/// <param name="CommittedAt">The window at which the turn committed with this run still good; null when it was thrown away.</param>
public sealed record EagerRun(int StartedAt, float[] Audio, int? CommittedAt);

/// <param name="LastVoiced">The last window at or above the onset threshold before the commit.</param>
/// <param name="Eager">The run the commit used, or null when it had to be transcribed afterwards.</param>
public sealed record CommitRun(int CommittedAt, int LastVoiced, float[] Audio, EagerRun? Eager);

/// <summary>
/// <c>stt</c>: what transcribing during the pause (<see cref="AudioOptions.TranscribeAfterSilenceMs"/>) does, with the
/// real Whisper: how many runs are thrown away, whether the text is the one the whole utterance gives, how long Whisper
/// and a cancellation take, and the time from the last speech to the transcript through the real
/// <see cref="CapturePipeline"/> fed in real time.
/// </summary>
public static partial class SttLatency
{
    /// <summary>Replays the production endpointer and the rule of when a run starts and is thrown away.</summary>
    public static (IReadOnlyList<EagerRun> Runs, IReadOnlyList<CommitRun> Commits) Replay(AudioOptions options, IReadOnlyList<float[]> windows, IReadOnlyList<float> probabilities)
    {
        var endpointer = new Endpointer(options);
        var startFrames = Endpointer.Frames(options.TranscribeAfterSilenceMs);
        var runs = new List<EagerRun>();
        var commits = new List<CommitRun>();
        EagerRun? current = null;
        int quiet = 0, voiced = 0;
        for (var i = 0; i < Math.Min(windows.Count, probabilities.Count); i++)
        {
            var p = probabilities[i];
            var result = endpointer.Process(windows[i], p);
            if (p >= options.OnsetThreshold) voiced = i;
            if (p >= options.OffsetThreshold)
            {
                quiet = 0;
                if (current is not null) runs.Add(current);
                current = null;
            }
            else if (++quiet >= startFrames && current is null && endpointer.WouldCommit)
                current = new EagerRun(i, endpointer.AudioPaddedToCommit(), null);
            if (result.Kind != EndpointKind.Committed) continue;
            if (current is not null) runs.Add(current = current with { CommittedAt = i });
            commits.Add(new CommitRun(i, voiced, result.Audio!, current));
            current = null;
        }
        return (runs, commits);
    }

    [GeneratedRegex(@"[^\p{L}\p{N}' ]")]
    private static partial Regex Punctuation();

    private static string[] Words(string text) =>
        Punctuation().Replace(text.ToLowerInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Word edit distance between two transcripts, ignoring case and punctuation.</summary>
    public static int WordEdits(string a, string b)
    {
        var x = Words(a);
        var y = Words(b);
        var row = Enumerable.Range(0, y.Length + 1).ToArray();
        for (var i = 1; i <= x.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= y.Length; j++)
                (row[j], diagonal) = (Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (x[i - 1] == y[j - 1] ? 0 : 1)), row[j]);
        }
        return row[^1];
    }

    private static string Ms(IReadOnlyCollection<double> v) =>
        v.Count == 0 ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{Stats.Percentile(v, 50):F0} / {Stats.Percentile(v, 90):F0} / {v.Max():F0} ms");

    internal sealed record Input(string Id, float[][] Windows, float[] Probabilities);

    internal static async Task RunAsync(IReadOnlyList<Input> inputs, int[] starts, string whisperModel, int limit, bool cancel, bool realTime, bool showDifferences, string smartTurnModel)
    {
        Console.WriteLine("| Starts after | Commits | Runs started | Used | Thrown away | Commits without a run |");
        Console.WriteLine("|---|---|---|---|---|---|");
        foreach (var start in starts)
        {
            var all = inputs.Select(i => Replay(new AudioOptions { TranscribeAfterSilenceMs = start }, i.Windows, i.Probabilities)).ToList();
            var runs = all.Sum(r => r.Runs.Count);
            var commits = all.Sum(r => r.Commits.Count);
            var used = all.Sum(r => r.Runs.Count(x => x.CommittedAt is not null));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"| {start} ms | {commits} | {runs} | {used} | {runs - used} ({100.0 * (runs - used) / Math.Max(1, runs):F0}%) | {commits - used} |"));
        }

        await using var whisper = new WhisperSpeechToText(whisperModel, "en");
        for (var i = 0; i < 3; i++) await whisper.TranscribeAsync(new float[16_000]);
        Console.WriteLine();
        Console.WriteLine($"Whisper {Path.GetFileName(whisperModel)} on {WhisperSpeechToText.Runtime}. Times: median / p90 / max.");

        if (cancel) await CancellationAsync(whisper, inputs);
        Console.WriteLine();
        Console.WriteLine("| Starts after | Utterances | Same text | Same words | Word edits | Same text when the whole audio runs twice | Whisper, whole audio | Whisper, during the pause | Last speech to transcript, before | After | Later than the floor minimum (1200 ms), before | After |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var start in limit == 0 ? [] : starts)
        {
            var options = new AudioOptions { TranscribeAfterSilenceMs = start };
            var commits = inputs.SelectMany(i => Replay(options, i.Windows, i.Probabilities).Commits).ToList();
            if (commits.Count > limit) commits = [.. Enumerable.Range(0, limit).Select(k => commits[(int)((k + 0.5) * commits.Count / limit)])];
            int same = 0, sameWords = 0, edits = 0, words = 0, again = 0, compared = 0;
            List<double> full = [], eager = [], before = [], after = [];
            foreach (var c in commits)
            {
                var (text, ms) = await TimeAsync(whisper, c.Audio);
                full.Add(ms);
                var silence = (c.CommittedAt - c.LastVoiced) * TurnEval.Replay.WindowSeconds * 1000;
                before.Add(silence + ms);
                if (c.Eager is not { } run) { after.Add(silence + ms); continue; }
                var (early, earlyMs) = await TimeAsync(whisper, run.Audio);
                eager.Add(earlyMs);
                after.Add(Math.Max(silence, (run.StartedAt - c.LastVoiced) * TurnEval.Replay.WindowSeconds * 1000 + earlyMs));
                if ((await TimeAsync(whisper, c.Audio)).Text == text) again++;
                compared++;
                if (early == text) same++;
                var e = WordEdits(text, early);
                edits += e;
                words += Words(text).Length;
                if (e == 0) sameWords++;
                else if (showDifferences) Console.WriteLine($"  whole: {text}\n  early: {early}");
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"| {start} ms | {compared} | {same} | {sameWords} | {edits} of {words} words | {again} | {Ms(full)} | {Ms(eager)} | {Ms(before)} | {Ms(after)} | {before.Count(x => x > 1200)} of {before.Count} | {after.Count(x => x > 1200)} of {after.Count} |"));
        }

        if (!realTime) return;
        Console.WriteLine();
        Console.WriteLine("Through the real capture pipeline, fed in real time around every utterance:");
        Console.WriteLine("| Starts after | Utterances | Last speech to transcript | Commit to transcript | Transcriptions started | Turns ended early |");
        Console.WriteLine("|---|---|---|---|---|---|");
        using var smartTurn = new SmartTurnDetector(smartTurnModel, threads: 2); // as the host runs it
        // Every mode runs on a recording before the next recording, twice over, so a GPU that gets busier falls on all of them.
        var modes = starts.Prepend(0).Select(s => (Start: s, Early: false)).Concat(starts.Select(s => (Start: s, Early: true))).ToList();
        var results = modes.Select(_ => new List<RealTimeRun>()).ToList();
        for (var round = 0; round < 2; round++)
            foreach (var input in inputs)
                for (var m = 0; m < modes.Count; m++)
                {
                    var run = await RealTimeAsync(input, new AudioOptions { TranscribeAfterSilenceMs = modes[m].Start, DeviceSampleRate = 16_000 }, whisper,
                        modes[m].Early ? audio => Task.Run(() => smartTurn.CompletionProbability(audio)) : null);
                    results[m].Add(run);
                    var expected = Replay(new AudioOptions(), input.Windows, input.Probabilities).Commits.Select(c => c.CommittedAt);
                    if (!modes[m].Early && !expected.SequenceEqual(run.Turns.Select(t => t.Window))) Console.WriteLine($"  {input.Id}: commits differ from the endpointer's own replay");
                }
        for (var m = 0; m < modes.Count; m++)
        {
            var turns = results[m].SelectMany(r => r.Turns).ToList();
            var name = modes[m].Start == 0 ? "off (as before)" : modes[m].Early ? $"{modes[m].Start} ms, and turns may end early" : $"{modes[m].Start} ms";
            Console.WriteLine($"| {name} | {turns.Count} | {Ms([.. turns.Select(t => t.FromSpeech)])} (mean {turns.Average(t => t.FromSpeech):0}) | {Ms([.. turns.Select(t => t.FromCommit)])} | {results[m].Sum(r => r.Calls)} | {turns.Count(t => t.Why == "early")} |");
        }
        Console.WriteLine();
        foreach (var (mode, runs) in modes.Zip(results).Where(x => x.First.Early))
            Console.WriteLine($"{mode.Start} ms, what each turn waited for: " + string.Join(", ", runs.SelectMany(r => r.Turns).GroupBy(t => t.Why).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()} ({g.Average(t => t.FromSpeech):0} ms)")));
    }

    /// <param name="Window">The window the turn ended at.</param>
    /// <param name="Why">"early", or what kept the turn waiting for the whole silence, as of its end.</param>
    private sealed record RealTimeTurn(int Window, string Why, double FromSpeech, double FromCommit);
    private sealed record RealTimeRun(List<RealTimeTurn> Turns, int Calls);

    private static async Task<(string Text, double Ms)> TimeAsync(ISpeechToText stt, float[] audio)
    {
        var clock = Stopwatch.StartNew();
        var text = await stt.TranscribeAsync(audio);
        return (text, clock.Elapsed.TotalMilliseconds);
    }

    /// <summary>How long a cancelled run takes to let go, and what a real run behind it pays.</summary>
    private static async Task CancellationAsync(WhisperSpeechToText whisper, IReadOnlyList<Input> inputs)
    {
        var audio = inputs.SelectMany(i => Replay(new AudioOptions(), i.Windows, i.Probabilities).Commits).OrderByDescending(c => c.Audio.Length).Take(10).Select(c => c.Audio).ToList();
        Console.WriteLine();
        Console.WriteLine("| Cancelled after | Runs | Cancelled run returns after | The next run, queued at the cancel | The same run alone |");
        Console.WriteLine("|---|---|---|---|---|");
        foreach (var delay in new[] { 0, 20, 60, 100, 200, 300 })
        {
            List<double> returns = [], next = [], alone = [];
            foreach (var a in audio)
            {
                alone.Add((await TimeAsync(whisper, a)).Ms);
                using var cts = new CancellationTokenSource();
                var run = Task.Run(() => whisper.TranscribeAsync(a, cts.Token));
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed.TotalMilliseconds < delay) Thread.Yield();
                if (run.IsCompleted) continue;
                var clock = Stopwatch.StartNew();
                await cts.CancelAsync();
                var real = TimeAsync(whisper, a);
                try { await run; } catch (OperationCanceledException) { }
                returns.Add(clock.Elapsed.TotalMilliseconds);
                next.Add((await real).Ms);
            }
            Console.WriteLine($"| {delay} ms | {returns.Count} | {Ms(returns)} | {Ms(next)} | {Ms(alone)} |");
        }
    }

    private sealed class CachedVad(float[] probabilities) : IVoiceActivityDetector
    {
        private int _next;
        public float Probability(float[] window) => probabilities[_next++];
        public void Reset() => _next = 0;
    }

    private sealed class CountingStt(ISpeechToText inner) : ISpeechToText
    {
        public int Calls;
        public volatile string? Text;
        public async Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            var text = await inner.TranscribeAsync(audio16k, ct);
            ct.ThrowIfCancellationRequested();
            return Text = text;
        }
    }

    private sealed class Silent : IPlayback
    {
        public void Play(PlaybackRequest request) { }
        public void Stop(string speechId) { }
        public void Duck(bool on) { }
        public void PlayEarcon(Earcon earcon) { }
    }

    private sealed class PacedSource : ICaptureSource
    {
        private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>();
        public int SampleRate => 16_000;
        public ChannelReader<float[]> Frames => _frames.Reader;

        /// <summary>One window every 32 ms inside the marked stretches, as fast as it goes outside them.</summary>
        public void Feed(float[][] windows, bool[] paced)
        {
            var clock = Stopwatch.StartNew();
            var due = 0.0;
            for (var i = 0; i < windows.Length; i++)
            {
                if (!paced[i]) { due = clock.Elapsed.TotalMilliseconds; }
                else
                {
                    due += TurnEval.Replay.WindowSeconds * 1000;
                    while (clock.Elapsed.TotalMilliseconds < due) Thread.Sleep(1);
                }
                _frames.Writer.TryWrite(windows[i]);
            }
            _frames.Writer.Complete();
        }
    }

    private sealed class Timer(float[] probabilities, AudioOptions options, CountingStt stt, Func<float> heard) : ICaptureObserver
    {
        private readonly Queue<(double Speech, double Commit, int Window, string Why)> _open = new();
        private double _speech;
        private int _index;
        public List<RealTimeTurn> Turns { get; } = [];

        private static double Now => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

        public void Window(float[] window, EndpointResult result)
        {
            if (probabilities[_index] >= options.OnsetThreshold) _speech = Now;
            if (probabilities[_index] >= options.OffsetThreshold) stt.Text = null; // about a pause that is over
            if (result.Kind == EndpointKind.Committed)
            {
                var why = result.EarlyAfterMs is not null ? "early"
                    : stt.Text is not { } text ? "no transcript yet"
                    : !EarlyEnd.EndsSentence(text) ? "not a sentence"
                    : heard() < new EarlyEndOptions().Threshold ? "Smart Turn unsure" : "other";
                lock (_open) _open.Enqueue((_speech, Now, _index, why));
            }
            _index++;
        }

        public void Transcribed(string text)
        {
            (double Speech, double Commit, int Window, string Why) turn;
            lock (_open) turn = _open.Dequeue();
            Turns.Add(new RealTimeTurn(turn.Window, turn.Why, Now - turn.Speech, Now - turn.Commit));
        }
    }

    private static async Task<RealTimeRun> RealTimeAsync(Input input, AudioOptions options, ISpeechToText whisper, Func<float[], Task<float>>? judge)
    {
        var paced = new bool[input.Windows.Length];
        foreach (var c in Replay(new AudioOptions(), input.Windows, input.Probabilities).Commits)
            for (var i = Math.Max(0, c.CommittedAt - c.Audio.Length / Endpointer.WindowSamples); i < Math.Min(paced.Length, c.CommittedAt + 50); i++) paced[i] = true;
        var source = new PacedSource();
        var stt = new CountingStt(whisper);
        var heard = 0f;
        if (judge is { } inner) judge = async audio => heard = await inner(audio);
        var timer = new Timer(input.Probabilities, options, stt, () => heard);
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), new InMemoryEventLog(), new Silent());
        using var render = new RenderDevice(options);
        var pipeline = new CapturePipeline(source, render, new CachedVad(input.Probabilities), stt, room, options, NullLogger.Instance, timer,
            judge is null ? null : new UserFloor(new FloorOptions(), options.OnsetThreshold, judge),
            earlyEnd: judge is null ? null : new EarlyEnd(new EarlyEndOptions(), judge));
        var feeding = Task.Factory.StartNew(() => source.Feed(input.Windows, paced), TaskCreationOptions.LongRunning);
        await pipeline.RunAsync(CancellationToken.None);
        await feeding;
        return new RealTimeRun(timer.Turns, stt.Calls);
    }
}
