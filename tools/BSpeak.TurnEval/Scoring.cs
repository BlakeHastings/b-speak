namespace BSpeak.TurnEval;

/// <summary>
/// One committed segment. <see cref="Time"/> is when the strategy decided (the end of the window that finished
/// it), which is what the room acts on; <see cref="Start"/> is where the audio it carries begins.
/// </summary>
public readonly record struct Commit(double Time, double Start);

/// <summary>A cut-off the scorer found, kept so a reader can check it against the words.</summary>
public sealed record CutOffEvent(string RecordingId, double Time, TrueTurn Turn);

/// <summary>The counts behind every metric, for one recording or summed over many.</summary>
public sealed class Score
{
    public int Recordings { get; private set; }
    public int Turns { get; private set; }
    public double SpeechSeconds { get; private set; }
    public int TurnsCutOff { get; private set; }
    public int CutOffs { get; private set; }
    public int MultiWordTurns { get; private set; }
    public int MultiWordTurnsCutOff { get; private set; }
    public int CutOffsBeforeFillerOnly { get; private set; }
    public int CutOffsAtLengthCap { get; private set; }
    public int CutOffFragments { get; private set; }
    public int SentenceFragments { get; private set; }
    public int Commits { get; private set; }
    public int CommitsWithWords { get; private set; }
    public int Fragments { get; private set; }
    public int EmptyCommits { get; private set; }
    public int EmptyCommitsOnOthers { get; private set; }
    public int Abandoned { get; private set; }
    public int TurnsClosed { get; private set; }
    public int TurnsMerged { get; private set; }
    public int TurnsMissed { get; private set; }
    public int Words { get; private set; }
    public int WordsDelivered { get; private set; }
    public List<double> Latencies { get; } = [];
    public List<CutOffEvent> CutOffEvents { get; } = [];

    public double PercentTurnsCutOff => Pct(TurnsCutOff, Turns);
    public double PercentMultiWordTurnsCutOff => Pct(MultiWordTurnsCutOff, MultiWordTurns);
    public double CutOffsPerMinute => SpeechSeconds > 0 ? CutOffs / (SpeechSeconds / 60) : 0;
    public double PercentFragments => Pct(Fragments, CommitsWithWords);
    public double PercentSentenceFragments => Pct(SentenceFragments, CommitsWithWords);
    public double LatencyMedian => Stats.Percentile(Latencies, 50);
    public double LatencyP90 => Stats.Percentile(Latencies, 90);

    private static double Pct(int n, int d) => d == 0 ? 0 : 100.0 * n / d;

    public void Add(Score other)
    {
        Recordings += other.Recordings;
        Turns += other.Turns;
        SpeechSeconds += other.SpeechSeconds;
        TurnsCutOff += other.TurnsCutOff;
        CutOffs += other.CutOffs;
        MultiWordTurns += other.MultiWordTurns;
        MultiWordTurnsCutOff += other.MultiWordTurnsCutOff;
        CutOffsBeforeFillerOnly += other.CutOffsBeforeFillerOnly;
        CutOffsAtLengthCap += other.CutOffsAtLengthCap;
        CutOffFragments += other.CutOffFragments;
        SentenceFragments += other.SentenceFragments;
        Commits += other.Commits;
        CommitsWithWords += other.CommitsWithWords;
        Fragments += other.Fragments;
        EmptyCommits += other.EmptyCommits;
        EmptyCommitsOnOthers += other.EmptyCommitsOnOthers;
        Abandoned += other.Abandoned;
        TurnsClosed += other.TurnsClosed;
        TurnsMerged += other.TurnsMerged;
        TurnsMissed += other.TurnsMissed;
        Words += other.Words;
        WordsDelivered += other.WordsDelivered;
        Latencies.AddRange(other.Latencies);
        CutOffEvents.AddRange(other.CutOffEvents);
    }

    /// <summary>
    /// Scores the commits a strategy made against the ground truth. All times are seconds.
    /// <list type="bullet">
    /// <item>A word belongs to the commit whose audio span [Start, Time] holds its midpoint; a word in no commit was never delivered.</item>
    /// <item>CUT-OFF: a commit decided inside a true turn, after its first word starts and before its last word starts. It is
    /// FILLER-ONLY when every word of the turn after it is a filled pause ("um"), and AT THE LENGTH CAP when its audio span
    /// reached <paramref name="lengthCapSeconds"/> (the endpointer cut a long utterance, not a pause).</item>
    /// <item>FRAGMENT: a commit holding wearer words whose last word does not end a sentence or dialogue act.</item>
    /// <item>A turn is CLOSED by the first commit decided at or after its last word starts and before the wearer's next turn
    /// starts; LATENCY is that decision time minus the end of the last word. A turn none of whose words were delivered is
    /// MISSED; one that was delivered but not closed before the next turn is MERGED.</item>
    /// <item>An EMPTY commit holds no wearer word (noise, breath, laughter or someone else's voice bleeding in); it is
    /// ON OTHERS when other people's speech covers at least half its span.</item>
    /// </list>
    /// </summary>
    public static Score Compute(
        string recordingId,
        IReadOnlyList<EvalWord> words,
        IReadOnlyList<EvalSpurt> others,
        IReadOnlyList<TrueTurn> turns,
        IReadOnlyList<Commit> commits,
        int abandoned = 0,
        double lengthCapSeconds = double.PositiveInfinity)
    {
        var s = new Score { Recordings = 1, Turns = turns.Count, Words = words.Count, Abandoned = abandoned, Commits = commits.Count };
        var ordered = commits.OrderBy(c => c.Time).ToList();

        // Words to commits, by midpoint.
        var owner = new int[words.Count];
        Array.Fill(owner, -1);
        var byMid = Enumerable.Range(0, words.Count).OrderBy(w => words[w].Mid).ToArray();
        var cursor = 0;
        foreach (var w in byMid)
        {
            var mid = words[w].Mid;
            while (cursor < ordered.Count && ordered[cursor].Time < mid) cursor++;
            if (cursor < ordered.Count && mid >= ordered[cursor].Start) owner[w] = cursor;
        }
        s.WordsDelivered = owner.Count(o => o >= 0);

        // Commits: fragments and empties.
        var lastWord = new int[ordered.Count];
        Array.Fill(lastWord, -1);
        for (var w = 0; w < words.Count; w++)
            if (owner[w] >= 0) lastWord[owner[w]] = w;
        for (var c = 0; c < ordered.Count; c++)
        {
            if (lastWord[c] >= 0)
            {
                s.CommitsWithWords++;
                if (!words[lastWord[c]].EndsUnit) s.Fragments++;
                if (!words[lastWord[c]].EndsSentence) s.SentenceFragments++;
            }
            else
            {
                s.EmptyCommits++;
                var span = ordered[c].Time - ordered[c].Start;
                if (span > 0 && CoveredBy(others, ordered[c].Start, ordered[c].Time) >= span / 2) s.EmptyCommitsOnOthers++;
            }
        }

        // Turns: cut-offs, closure and latency.
        for (var t = 0; t < turns.Count; t++)
        {
            var turn = turns[t];
            s.SpeechSeconds += turn.Duration;
            if (turn.WordCount >= 2) s.MultiWordTurns++;
            var cutIndices = Enumerable.Range(0, ordered.Count).Where(c => ordered[c].Time > turn.Start && ordered[c].Time < turn.LastWordStart).ToList();
            s.CutOffFragments += cutIndices.Count(c => lastWord[c] >= 0 && !words[lastWord[c]].EndsUnit);
            var cuts = cutIndices.Select(c => ordered[c]).ToList();
            if (cuts.Count > 0)
            {
                s.TurnsCutOff++;
                if (turn.WordCount >= 2) s.MultiWordTurnsCutOff++;
                s.CutOffs += cuts.Count;
                foreach (var c in cuts)
                {
                    var rest = Enumerable.Range(turn.First, turn.WordCount).Select(w => words[w]).Where(w => w.Start >= c.Time);
                    if (rest.All(w => IsFiller(w.Text))) s.CutOffsBeforeFillerOnly++;
                    if (c.Time - c.Start >= lengthCapSeconds - 0.1) s.CutOffsAtLengthCap++;
                }
                s.CutOffEvents.AddRange(cuts.Select(c => new CutOffEvent(recordingId, c.Time, turn)));
            }

            var delivered = false;
            for (var w = turn.First; w <= turn.Last && !delivered; w++) delivered = owner[w] >= 0;
            if (!delivered) { s.TurnsMissed++; continue; }

            var next = t + 1 < turns.Count ? turns[t + 1].Start : double.PositiveInfinity;
            var close = ordered.FirstOrDefault(c => c.Time >= turn.LastWordStart && c.Time < next);
            if (close == default) { s.TurnsMerged++; continue; }
            s.TurnsClosed++;
            s.Latencies.Add(close.Time - turn.End);
        }
        return s;
    }

    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "um", "uh", "er", "erm", "ah", "eh", "mm", "hmm", "mm-hmm", "uh-huh", "oh", "mm-mm", "uh-uh",
    };

    /// <summary>A filled pause or vocal noise with no content ("um", "mm").</summary>
    public static bool IsFiller(string text) => Fillers.Contains(text.Trim().TrimEnd('.', ',', '?', '!'));

    /// <summary>Seconds of [from, to] during which at least one other speaker is talking.</summary>
    public static double CoveredBy(IReadOnlyList<EvalSpurt> others, double from, double to)
    {
        var covered = 0.0;
        var cursor = from;
        foreach (var o in others.OrderBy(o => o.Start))
        {
            if (o.Start >= to) break;
            var a = Math.Max(cursor, o.Start);
            var b = Math.Min(to, o.End);
            if (b > a) { covered += b - a; cursor = b; }
        }
        return covered;
    }
}

public static class Stats
{
    /// <summary>Linear-interpolated percentile (0..100); NaN for an empty list.</summary>
    public static double Percentile(IReadOnlyCollection<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = values.Order().ToArray();
        var rank = p / 100 * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }
}
