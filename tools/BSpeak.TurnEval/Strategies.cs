using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval;

/// <summary>
/// The seam the harness replays through: anything that, fed 32 ms windows (512 samples at 16 kHz) and their voice
/// probability in order, says when a turn starts and ends. It has the same shape as <see cref="Endpointer.Process"/>,
/// so the production endpointer plugs in unchanged, and a replacement written against this interface can later move
/// into the capture pipeline the same way.
/// </summary>
public interface IEndpointingStrategy
{
    EndpointResult Process(float[] window, float probability);
}

/// <summary>
/// What a strategy is built from: the audio options under test, and the recording being replayed. The recording is
/// there for strategies that need per-file setup; a strategy must never read ground truth (words, others) ahead of
/// the window it is processing, or it is cheating.
/// </summary>
public sealed record StrategyContext(AudioOptions Options, EvalRecording Recording);

/// <summary>Today's production rule: <see cref="Endpointer"/> with the given options.</summary>
public sealed class SilenceStrategy(AudioOptions options) : IEndpointingStrategy
{
    private readonly Endpointer _endpointer = new(options);
    public EndpointResult Process(float[] window, float probability) => _endpointer.Process(window, probability);
}

public static class Strategies
{
    /// <summary>Named strategies for <c>--strategy</c>. Add a new one here.</summary>
    public static readonly IReadOnlyDictionary<string, Func<StrategyContext, IEndpointingStrategy>> All =
        new Dictionary<string, Func<StrategyContext, IEndpointingStrategy>>(StringComparer.OrdinalIgnoreCase)
        {
            ["silence"] = ctx => new SilenceStrategy(ctx.Options),
        };
}

/// <summary>What a replay produced.</summary>
public sealed record ReplayResult(IReadOnlyList<Commit> Commits, int Abandoned, int Onsets);

public static class Replay
{
    public const int SampleRate = 16_000;
    public const double WindowSeconds = (double)Endpointer.WindowSamples / SampleRate;

    /// <summary>
    /// Feeds every window to the strategy in order and records commits by decision time: a commit returned while
    /// processing window i is decided at the end of that window, (i + 1) * 32 ms. Its audio span starts that many
    /// seconds of committed audio earlier. Windows flagged in <paramref name="mask"/> are fed as silence with
    /// probability 0 (used to cut out other people bleeding into the headset).
    /// </summary>
    public static ReplayResult Run(IEndpointingStrategy strategy, IReadOnlyList<float[]> windows, IReadOnlyList<float> probabilities, IReadOnlyList<bool>? mask = null)
    {
        var silent = new float[Endpointer.WindowSamples];
        var commits = new List<Commit>();
        int abandoned = 0, onsets = 0;
        var n = Math.Min(windows.Count, probabilities.Count);
        for (var i = 0; i < n; i++)
        {
            var masked = mask is not null && mask[i];
            var result = strategy.Process(masked ? silent : windows[i], masked ? 0f : probabilities[i]);
            switch (result.Kind)
            {
                case EndpointKind.Onset: onsets++; break;
                case EndpointKind.Abandoned: abandoned++; break;
                case EndpointKind.Committed:
                    var time = (i + 1) * WindowSeconds;
                    commits.Add(new Commit(time, time - (double)result.Audio!.Length / SampleRate));
                    break;
            }
        }
        return new ReplayResult(commits, abandoned, onsets);
    }

    /// <summary>Cuts 16 kHz audio into whole 512-sample windows (a partial last window is dropped, as in production).</summary>
    public static float[][] Windows(float[] samples)
    {
        var count = samples.Length / Endpointer.WindowSamples;
        var windows = new float[count][];
        for (var i = 0; i < count; i++)
            windows[i] = samples.AsSpan(i * Endpointer.WindowSamples, Endpointer.WindowSamples).ToArray();
        return windows;
    }

    /// <summary>
    /// Windows that only carry other people: someone else is talking and no wearer word is within
    /// <paramref name="marginSeconds"/>. Production with a headset has no other humans in the mic; this removes them.
    /// </summary>
    public static bool[] OthersOnlyMask(int windowCount, IReadOnlyList<EvalWord> words, IReadOnlyList<EvalSpurt> others, double marginSeconds = 0.2)
    {
        var mask = new bool[windowCount];
        foreach (var o in others)
            for (var i = Math.Max(0, (int)(o.Start / WindowSeconds)); i < windowCount && i * WindowSeconds < o.End; i++)
                mask[i] = true;
        foreach (var w in words)
            for (var i = Math.Max(0, (int)((w.Start - marginSeconds) / WindowSeconds)); i < windowCount && i * WindowSeconds < w.End + marginSeconds; i++)
                mask[i] = false;
        return mask;
    }
}
