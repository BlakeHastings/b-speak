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
/// the window it is processing, or it is cheating. <see cref="Turn"/> holds the knobs of the strategies in
/// <see cref="TurnStrategy"/>; <see cref="Scorer"/> is Smart Turn over the audio as fed (null when the model is absent).
/// </summary>
public sealed record StrategyContext(AudioOptions Options, EvalRecording Recording, TurnOptions? Turn = null, ITurnEndScorer? Scorer = null, IEagerTranscripts? Texts = null)
{
    public TurnOptions TurnOrDefault => Turn ?? new TurnOptions();
}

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
            // Today: ship after EndOfTurnSilenceMs of silence; the floor opens FloorGapMs after that.
            ["silence"] = ctx => new SilenceStrategy(ctx.Options),
            // The same rule through TurnStrategy, for what the production endpointer cannot do (CapPauseMs).
            ["silence-sim"] = ctx => new TurnStrategy(ctx.Options, ctx.TurnOrDefault, ShipRule.Silence, FloorRule.Gap, ctx.Scorer),
            // Ship when Smart Turn says done (or at ShipCapMs); the floor opens FloorGapMs after that.
            ["smart-turn"] = ctx => new TurnStrategy(ctx.Options, ctx.TurnOrDefault, ShipRule.SmartTurn, FloorRule.Gap, ctx.Scorer, ctx.Texts),
            // Ship after EndOfTurnSilenceMs; open the floor when Smart Turn says done (or at FloorCapMs).
            ["two-stage"] = ctx => new TurnStrategy(ctx.Options, ctx.TurnOrDefault, ShipRule.Silence, FloorRule.SmartTurn, ctx.Scorer),
            // Ship on Smart Turn (ShipThreshold, ShipCapMs); open the floor on Smart Turn (FloorThreshold, FloorCapMs).
            ["two-stage-smart"] = ctx => new TurnStrategy(ctx.Options, ctx.TurnOrDefault, ShipRule.SmartTurn, FloorRule.SmartTurn, ctx.Scorer, ctx.Texts),
        };

    /// <summary>Strategies that need the Smart Turn model.</summary>
    public static bool NeedsSmartTurn(string name) => name is not ("silence" or "silence-sim");
}

/// <summary>What a replay produced. <see cref="Floors"/> are the times the floor opened.</summary>
public sealed record ReplayResult(IReadOnlyList<Commit> Commits, int Abandoned, int Onsets)
{
    public IReadOnlyList<double> Floors { get; init; } = [];
    public long ModelCalls { get; init; }
}

public static class Replay
{
    public const int SampleRate = 16_000;
    public const double WindowSeconds = (double)Endpointer.WindowSamples / SampleRate;

    /// <summary>
    /// Feeds every window to the strategy in order and records commits by decision time: a commit returned while
    /// processing window i is decided at the end of that window, (i + 1) * 32 ms. Its audio span starts that many
    /// seconds of committed audio earlier. Windows flagged in <paramref name="mask"/> are fed as silence with
    /// probability 0 (used to cut out other people bleeding into the headset). The floor opens where an
    /// <see cref="IFloorStrategy"/> says, and otherwise by today's rule, <see cref="GapFloor"/> with <paramref name="floorGapMs"/>.
    /// </summary>
    public static ReplayResult Run(IEndpointingStrategy strategy, IReadOnlyList<float[]> windows, IReadOnlyList<float> probabilities, IReadOnlyList<bool>? mask = null, int floorGapMs = 700)
    {
        var silent = new float[Endpointer.WindowSamples];
        var commits = new List<Commit>();
        var floors = new List<double>();
        var gap = strategy is IFloorStrategy ? null : new GapFloor(floorGapMs);
        int abandoned = 0, onsets = 0;
        var n = Math.Min(windows.Count, probabilities.Count);
        for (var i = 0; i < n; i++)
        {
            var masked = mask is not null && mask[i];
            var result = strategy.Process(masked ? silent : windows[i], masked ? 0f : probabilities[i]);
            if (gap?.Observe(result) ?? ((IFloorStrategy)strategy).FloorOpened) floors.Add((i + 1) * WindowSeconds);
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
        return new ReplayResult(commits, abandoned, onsets)
        {
            Floors = floors,
            ModelCalls = strategy is ICountsModelCalls counted ? counted.ModelCalls : 0,
        };
    }

    /// <summary>The windows a strategy is fed: masked ones replaced by silence, as <see cref="Run"/> does.</summary>
    public static IReadOnlyList<float[]> Fed(float[][] windows, IReadOnlyList<bool>? mask)
    {
        if (mask is null) return windows;
        var silent = new float[Endpointer.WindowSamples];
        return windows.Select((w, i) => mask[i] ? silent : w).ToArray();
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
