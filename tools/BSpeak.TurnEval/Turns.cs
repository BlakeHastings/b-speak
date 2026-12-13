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

    /// <summary>
    /// The one-human rule (session recordings, where the others are agents): instead of the overlap rule, the floor
    /// passes between word i and word i+1 when another speaker's spurt starts after word i starts and no later than
    /// word i+1 starts. An agent that began talking ended the wearer's turn, however long it spoke, and the wearer
    /// talking on over one agent spurt (a barge-in) stays one turn.
    /// </summary>
    public bool FloorOnStart { get; init; }

    /// <summary>When set, a silence between two of the wearer's words at least this long ends the turn on its own.</summary>
    public double? MaxPauseSeconds { get; init; }

    /// <summary>The rule for one human talking to agents (see <see cref="FloorOnStart"/>), with a 5 s silence limit.</summary>
    public static TurnRules OneHuman(double maxPauseSeconds = 5.0) =>
        new() { BackchannelMaxSeconds = 0, FloorOnStart = true, MaxPauseSeconds = maxPauseSeconds };
}

public static class Turns
{
    /// <summary>
    /// Cuts the wearer's words into true turns. By default the floor passes between word i and word i+1 when someone
    /// else's non-backchannel spurt overlaps the silence between them (by at least <see cref="TurnRules.MinFloorOverlapSeconds"/>,
    /// or all of it when it is shorter), and words that touch or overlap never split. With
    /// <see cref="TurnRules.FloorOnStart"/> it passes when a spurt starts in (word i start, word i+1 start] instead,
    /// and with <see cref="TurnRules.MaxPauseSeconds"/> a long enough silence also ends the turn.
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
            var passed = rules.FloorOnStart
                ? floor.Any(o => o.Start > words[i].Start && o.Start <= words[i + 1].Start)
                : FloorPassed(words[i].End, words[i + 1].Start, floor, rules);
            if (!passed && rules.MaxPauseSeconds is { } max) passed = words[i + 1].Start - words[i].End >= max;
            if (!passed) continue;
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
