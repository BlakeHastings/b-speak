namespace BSpeak.TurnEval;

/// <summary>
/// A true turn: a maximal run of the wearer's words (indices <see cref="First"/>..<see cref="Last"/> into the
/// word list) that no one else took the floor inside.
/// </summary>
public sealed record TrueTurn(int First, int Last, double Start, double End, double LastWordStart)
{
    public int WordCount => Last - First + 1;
    public double Duration => End - Start;
}

/// <summary>How the ground truth is cut into turns.</summary>
public sealed record TurnRules
{
    /// <summary>Another speaker's spurt shorter than this is a backchannel ("yeah", "mm-hmm") and does not take the floor.</summary>
    public double BackchannelMaxSeconds { get; init; } = 1.0;

    /// <summary>
    /// How much of the wearer's pause another speaker must fill to take the floor. A pause shorter than this
    /// only needs to be covered entirely.
    /// </summary>
    public double MinFloorOverlapSeconds { get; init; } = 0.1;
}

public static class Turns
{
    /// <summary>
    /// Cuts the wearer's words into true turns. The floor passes between word i and word i+1 when someone else's
    /// non-backchannel spurt overlaps the silence between them (by at least <see cref="TurnRules.MinFloorOverlapSeconds"/>,
    /// or all of it when it is shorter). Words that touch or overlap never split.
    /// </summary>
    public static IReadOnlyList<TrueTurn> Build(IReadOnlyList<EvalWord> words, IReadOnlyList<EvalSpurt> others, TurnRules? rules = null)
    {
        rules ??= new TurnRules();
        var floor = others.Where(o => o.Duration >= rules.BackchannelMaxSeconds).OrderBy(o => o.Start).ToList();
        var turns = new List<TrueTurn>();
        if (words.Count == 0) return turns;

        var first = 0;
        for (var i = 0; i < words.Count - 1; i++)
        {
            if (!FloorPassed(words[i].End, words[i + 1].Start, floor, rules)) continue;
            turns.Add(Make(words, first, i));
            first = i + 1;
        }
        turns.Add(Make(words, first, words.Count - 1));
        return turns;
    }

    private static TrueTurn Make(IReadOnlyList<EvalWord> words, int first, int last)
    {
        var end = words[first].End;
        for (var k = first; k <= last; k++) end = Math.Max(end, words[k].End);
        return new TrueTurn(first, last, words[first].Start, end, words[last].Start);
    }

    private static bool FloorPassed(double gapStart, double gapEnd, List<EvalSpurt> floor, TurnRules rules)
    {
        var gap = gapEnd - gapStart;
        if (gap <= 0) return false;
        var need = Math.Min(rules.MinFloorOverlapSeconds, gap);
        foreach (var s in floor)
        {
            if (s.Start >= gapEnd) break;
            var overlap = Math.Min(gapEnd, s.End) - Math.Max(gapStart, s.Start);
            if (overlap >= need - 1e-9) return true;
        }
        return false;
    }
}
