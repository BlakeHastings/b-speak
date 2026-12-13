namespace BSpeak.TurnEval;

/// <summary>
/// The pause statistics that decide whether any silence threshold can work: how long people pause inside their own
/// turn, against how soon someone else comes in when the floor really passes.
/// </summary>
public sealed class PauseStats
{
    /// <summary>Silences between consecutive words of the same turn, from the word times.</summary>
    public List<double> WithinTurnWordGaps { get; } = [];

    /// <summary>Longest word gap in each turn of two or more words (0 when the words touch).</summary>
    public List<double> LongestWordGapPerTurn { get; } = [];

    /// <summary>Silences the VAD saw inside a turn: runs of windows below the offset threshold, between the turn's first and last word.</summary>
    public List<double> WithinTurnVadSilences { get; } = [];

    /// <summary>Longest VAD silence in each turn of two or more words (0 when there is none).</summary>
    public List<double> LongestVadSilencePerTurn { get; } = [];

    /// <summary>Floor transfer offset: next other speaker's start minus the end of the wearer's turn (negative is overlap).</summary>
    public List<double> FloorTransferOffsets { get; } = [];

    /// <summary>Wearer turn end to the wearer's own next turn start.</summary>
    public List<double> WearerTurnToTurnGaps { get; } = [];

    public void Add(PauseStats o)
    {
        WithinTurnWordGaps.AddRange(o.WithinTurnWordGaps);
        LongestWordGapPerTurn.AddRange(o.LongestWordGapPerTurn);
        WithinTurnVadSilences.AddRange(o.WithinTurnVadSilences);
        LongestVadSilencePerTurn.AddRange(o.LongestVadSilencePerTurn);
        FloorTransferOffsets.AddRange(o.FloorTransferOffsets);
        WearerTurnToTurnGaps.AddRange(o.WearerTurnToTurnGaps);
    }

    public static PauseStats Compute(
        IReadOnlyList<EvalWord> words,
        IReadOnlyList<EvalSpurt> others,
        IReadOnlyList<TrueTurn> turns,
        IReadOnlyList<float>? probabilities,
        float offsetThreshold,
        TurnRules? rules = null)
    {
        rules ??= new TurnRules();
        var s = new PauseStats();
        var floor = others.Where(o => o.Duration >= rules.BackchannelMaxSeconds).OrderBy(o => o.Start).ToList();
        for (var t = 0; t < turns.Count; t++)
        {
            var turn = turns[t];
            var longest = 0.0;
            for (var w = turn.First; w < turn.Last; w++)
            {
                var gap = words[w + 1].Start - words[w].End;
                if (gap > 0) { s.WithinTurnWordGaps.Add(gap); longest = Math.Max(longest, gap); }
            }
            if (turn.WordCount >= 2) s.LongestWordGapPerTurn.Add(longest);

            if (probabilities is not null && turn.WordCount >= 2)
            {
                var silences = VadSilences(probabilities, offsetThreshold, turn.Start, turn.LastWordStart);
                s.WithinTurnVadSilences.AddRange(silences);
                s.LongestVadSilencePerTurn.Add(silences.Count == 0 ? 0 : silences.Max());
            }

            var nextOther = floor.FirstOrDefault(o => o.Start >= turn.LastWordStart);
            var nextOwn = t + 1 < turns.Count ? turns[t + 1].Start : double.PositiveInfinity;
            if (nextOther is not null && nextOther.Start < nextOwn) s.FloorTransferOffsets.Add(nextOther.Start - turn.End);
            if (t + 1 < turns.Count) s.WearerTurnToTurnGaps.Add(nextOwn - turn.End);
        }
        return s;
    }

    /// <summary>Lengths of runs of windows below <paramref name="threshold"/> lying wholly inside (from, to).</summary>
    public static List<double> VadSilences(IReadOnlyList<float> probabilities, float threshold, double from, double to)
    {
        var result = new List<double>();
        var first = (int)Math.Ceiling(from / Replay.WindowSeconds);
        var last = Math.Min(probabilities.Count, (int)Math.Floor(to / Replay.WindowSeconds));
        var run = 0;
        for (var i = first; i < last; i++)
        {
            if (probabilities[i] < threshold) { run++; continue; }
            if (run > 0 && i - run > first) result.Add(run * Replay.WindowSeconds);
            run = 0;
        }
        return result;
    }
}
