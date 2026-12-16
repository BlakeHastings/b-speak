using BSpeak.Infrastructure.Audio;
using System.Globalization;

namespace BSpeak.TurnEval;

/// <summary>
/// Checks on a session recording that the turn metrics take for granted (<c>run --session-checks</c>):
/// <list type="bullet">
/// <item><b>Agent leak.</b> Agent replies come from speakers or a headset. If they reach the mic, the VAD hears
/// speech while an agent plays and no wearer word is near: <see cref="LeakWindows"/> of <see cref="AgentWindows"/>.</item>
/// <item><b>Stretched words</b> (issue #9). When Whisper drops a filler, the word before it spans up to the next word,
/// and trimming to voice stretches it over the filler: the word then holds a silence the endpointer may have committed
/// in. <see cref="WordsWithGap"/> counts words holding a silence of at least <see cref="GapSeconds"/>;
/// <see cref="WordsOverCommit"/> those that hold a whole commit (the word starts before the commit's silence began and
/// ends after the commit), which is what moves the word into the next commit and mis-scores the turn.</item>
/// <item><b>Resumptions.</b> After each commit, how long before the wearer's next word, and whether an agent started
/// speaking first: the room merges a resumption into the utterance before it (continuation) only within
/// <c>room.continuationWindowMs</c> and before any agent speech plays.</item>
/// <item><b>Barge-ins</b> (issue #14). Every onset of the production endpointer inside agent speech, whether it then
/// committed (speech: it stops the agent) or was dropped as too short (noise: with ducking the agent carries on), and
/// for speech how long after its first voiced window the onset (the stop without ducking, the duck with it) and the
/// confirmation (the stop with ducking) came. See <see cref="AddBargeIns"/>.</item>
/// </list>
/// </summary>
public sealed class SessionChecks
{
    /// <summary>A silence inside a word at least this long marks it as stretched over something else.</summary>
    public const double GapSeconds = 0.3;

    public int AgentWindows { get; private set; }
    public int LeakWindows { get; private set; }
    public int WordsInAgentSpeech { get; private set; }
    public int Words { get; private set; }
    public int WordsWithGap { get; private set; }
    public int WordsOverCommit { get; private set; }

    /// <summary>Per commit: seconds to the wearer's next word, or null when an agent started speaking first (or nothing followed).</summary>
    public List<double> ResumedAfter { get; } = [];

    /// <summary>Commits after which an agent started speaking before the wearer said anything more.</summary>
    public int AgentFirst { get; private set; }

    /// <summary>Per commit followed by agent speech: seconds from the commit to the agent starting.</summary>
    public List<double> AgentStartAfter { get; } = [];

    /// <summary>Onsets inside agent speech in a replay of the production endpointer, in order. See <see cref="AddBargeIns"/>.</summary>
    public List<BargeInCheck> BargeIns { get; } = [];

    public static SessionChecks Compute(
        IReadOnlyList<EvalWord> words,
        IReadOnlyList<EvalSpurt> others,
        IReadOnlyList<float> probabilities,
        IReadOnlyList<Commit> commits,
        float onsetThreshold,
        double shipSilenceSeconds)
    {
        var c = new SessionChecks { Words = words.Count };
        var w = Replay.WindowSeconds;

        // Agent leak: windows inside agent speech, with no wearer word within 200 ms, that the VAD calls speech.
        var nearWord = Replay.OthersOnlyMask(probabilities.Count, words, others);
        foreach (var o in others)
            for (var i = Math.Max(0, (int)(o.Start / w)); i < probabilities.Count && i * w < o.End; i++)
            {
                if (!nearWord[i]) continue;
                c.AgentWindows++;
                if (probabilities[i] >= onsetThreshold) c.LeakWindows++;
            }
        c.WordsInAgentSpeech = words.Count(x => others.Any(o => x.Mid > o.Start && x.Mid < o.End));

        // Stretched words.
        foreach (var word in words)
        {
            if (LongestInnerSilence(word, probabilities) >= GapSeconds) c.WordsWithGap++;
            if (commits.Any(k => word.Start < k.Time - shipSilenceSeconds && word.End > k.Time)) c.WordsOverCommit++;
        }

        // Resumptions.
        foreach (var k in commits)
        {
            var next = words.FirstOrDefault(x => x.Start >= k.Time);
            var agent = others.FirstOrDefault(o => o.Start >= k.Time);
            if (agent is not null && (next is null || agent.Start < next.Start))
            {
                c.AgentFirst++;
                c.AgentStartAfter.Add(agent.Start - k.Time);
                continue;
            }
            if (next is not null) c.ResumedAfter.Add(next.Start - k.Time);
        }
        return c;
    }

    /// <summary>The longest run of windows below the speech threshold between two voiced windows inside the word.</summary>
    public static double LongestInnerSilence(EvalWord word, IReadOnlyList<float> probabilities, float threshold = Alignment.DefaultThreshold)
    {
        var w = Replay.WindowSeconds;
        var first = Math.Max(0, (int)Math.Floor(word.Start / w + 1e-9));
        var last = Math.Min(probabilities.Count - 1, (int)Math.Ceiling(word.End / w - 1e-9) - 1);
        int? lastVoiced = null;
        var longest = 0;
        for (var i = first; i <= last; i++)
        {
            if (probabilities[i] < threshold) continue;
            if (lastVoiced is { } v) longest = Math.Max(longest, i - v - 1);
            lastVoiced = i;
        }
        return longest * w;
    }

    /// <summary>
    /// The candidate fix for a stretched word (issue #9): the word ends where its first inner silence of at least
    /// <see cref="GapSeconds"/> begins. <c>run --clip-stretched</c> applies it to session recordings before scoring.
    /// </summary>
    public static EvalWord ClipAtFirstGap(EvalWord word, IReadOnlyList<float> probabilities, float threshold = Alignment.DefaultThreshold)
    {
        var w = Replay.WindowSeconds;
        var first = Math.Max(0, (int)Math.Floor(word.Start / w + 1e-9));
        var last = Math.Min(probabilities.Count - 1, (int)Math.Ceiling(word.End / w - 1e-9) - 1);
        var gap = (int)Math.Ceiling(GapSeconds / w - 1e-9);
        int? lastVoiced = null;
        for (var i = first; i <= last; i++)
        {
            if (probabilities[i] < threshold) continue;
            if (lastVoiced is { } v && i - v - 1 >= gap) return word with { End = Math.Max(word.Start, (v + 1) * w) };
            lastVoiced = i;
        }
        return word;
    }

    /// <summary>
    /// Replays the production <see cref="Endpointer"/> with <paramref name="options"/> and keeps every onset that falls
    /// inside agent speech (from a playback's start to its end, or to the interruption that onset caused). For each,
    /// whether it committed or was dropped, and for speech, from its first voiced window (the start of the window that
    /// opened the segment) to the end of the window where the onset and the confirmation came. A turn the endpointer
    /// commits without a separate confirmation counts as confirmed at its commit.
    /// </summary>
    public void AddBargeIns(IReadOnlyList<float[]> windows, IReadOnlyList<float> probabilities, AudioOptions options, IReadOnlyList<EvalSpurt> others)
    {
        var w = Replay.WindowSeconds;
        var endpointer = new Endpointer(options);
        int? start = null;
        double? onset = null, confirmed = null;
        var n = Math.Min(windows.Count, probabilities.Count);
        for (var i = 0; i < n; i++)
        {
            var result = endpointer.Process(windows[i], probabilities[i]);
            var end = (i + 1) * w;
            start ??= endpointer.SegmentWindows > 0 ? i : null;
            switch (result.Kind)
            {
                case EndpointKind.Onset:
                    // Live, the interruption is stamped a little after the onset that caused it.
                    onset = others.Any(o => o.Start <= end && end <= o.End + 0.1) ? end : null;
                    confirmed = null;
                    break;
                case EndpointKind.Confirmed:
                    confirmed = end;
                    break;
                case EndpointKind.Committed or EndpointKind.Abandoned when onset is { } at:
                    var speech = result.Kind == EndpointKind.Committed;
                    var from = start!.Value * w;
                    BargeIns.Add(new BargeInCheck(at, speech, at - from, speech ? (confirmed ?? end) - from : null, end));
                    onset = null;
                    break;
            }
            if (endpointer.SegmentWindows == 0) start = null;
        }
    }

    public void Add(SessionChecks o)
    {
        BargeIns.AddRange(o.BargeIns);
        AgentWindows += o.AgentWindows;
        LeakWindows += o.LeakWindows;
        WordsInAgentSpeech += o.WordsInAgentSpeech;
        Words += o.Words;
        WordsWithGap += o.WordsWithGap;
        WordsOverCommit += o.WordsOverCommit;
        ResumedAfter.AddRange(o.ResumedAfter);
        AgentFirst += o.AgentFirst;
        AgentStartAfter.AddRange(o.AgentStartAfter);
    }

    public string Describe(string label)
    {
        var inv = CultureInfo.InvariantCulture;
        string Count(double lo, double hi) => ResumedAfter.Count(x => x >= lo && x < hi).ToString(inv);
        return string.Join(Environment.NewLine,
            string.Format(inv, "{0}: agent speech {1:F1} min away from wearer words; the VAD called {2:F2}% of it speech ({3} windows). Wearer words inside agent speech: {4}.",
                label, AgentWindows * Replay.WindowSeconds / 60, 100.0 * LeakWindows / Math.Max(1, AgentWindows), LeakWindows, WordsInAgentSpeech),
            string.Format(inv, "  Words holding a silence of {0:F1} s or more: {1} of {2}; words holding a whole commit (stretched over it): {3}.",
                GapSeconds, WordsWithGap, Words, WordsOverCommit),
            string.Format(inv, "  After a commit: the wearer resumed before any agent spoke {0} times (within 1 s: {1}, 1-2 s: {2}, 2-3 s: {3}, 3-5 s: {4}, 5-10 s: {5}, later: {6}); an agent spoke first {7} times, median {8:F1} s after the commit (p10 {9:F1} s).",
                ResumedAfter.Count, Count(0, 1), Count(1, 2), Count(2, 3), Count(3, 5), Count(5, 10), Count(10, double.PositiveInfinity),
                AgentFirst, Stats.Percentile(AgentStartAfter, 50), Stats.Percentile(AgentStartAfter, 10)),
            DescribeBargeIns(inv));
    }

    private string DescribeBargeIns(IFormatProvider inv)
    {
        var speech = BargeIns.Where(b => b.Speech).ToList();
        var noise = BargeIns.Where(b => !b.Speech).Select(b => (b.Closed - b.At) * 1000).ToList();
        var toOnset = speech.Select(b => b.ToOnset * 1000).ToList();
        var toStop = speech.Select(b => b.ToConfirmed!.Value * 1000).ToList();
        var added = speech.Select(b => (b.ToConfirmed!.Value - b.ToOnset) * 1000).ToList();
        var line = string.Format(inv, "  Barge-ins (onsets in agent speech, replayed): {0}; {1} dropped as too short to be speech (stopping at the onset stops the agent for these; ducking lets it carry on{2}), {3} speech.",
            BargeIns.Count, noise.Count,
            noise.Count > 0 ? string.Format(inv, ", ducked from the onset to the drop for median {0:F0} ms, max {1:F0}", Stats.Percentile(noise, 50), noise.Max()) : "",
            speech.Count);
        if (speech.Count == 0) return line;
        return line + Environment.NewLine + string.Format(inv,
            "  For speech, from its first voiced window: the onset (the stop without ducking, the duck with it) median {0:F0} ms, max {1:F0}; the confirmation (the stop with ducking) median {2:F0} ms, max {3:F0}; added before the stop: median {4:F0} ms, max {5:F0}.",
            Stats.Percentile(toOnset, 50), toOnset.Max(), Stats.Percentile(toStop, 50), toStop.Max(), Stats.Percentile(added, 50), added.Max());
    }
}

/// <param name="At">When the onset came, in seconds of the recording.</param>
/// <param name="Speech">The turn committed; false when it was dropped as too short to be speech.</param>
/// <param name="ToOnset">Seconds from the first voiced window to the end of the onset's window.</param>
/// <param name="ToConfirmed">For speech: seconds from the first voiced window to the end of the confirmation's window.</param>
/// <param name="Closed">When the endpointer committed or dropped the turn: for noise, ducking ends here.</param>
public sealed record BargeInCheck(double At, bool Speech, double ToOnset, double? ToConfirmed, double Closed);
