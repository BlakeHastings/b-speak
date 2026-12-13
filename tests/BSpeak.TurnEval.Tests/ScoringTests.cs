using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval.Tests;

public sealed class ScoringTests
{
    private static EvalWord W(double start, double end, string text, bool unitEnd = false) =>
        new(start, end, text, SentenceEnd: unitEnd, ActEnd: false);

    private static Score Score(EvalWord[] words, Commit[] commits, EvalSpurt[]? others = null)
    {
        others ??= [];
        return TurnEval.Score.Compute("t", words, others, Turns.Build(words, others), commits);
    }

    // One turn: "I think ... we should go." with a 1.5 s thinking pause after "think".
    private static readonly EvalWord[] Pause =
    [
        W(0.0, 0.4, "I"), W(0.4, 1.0, "think"),
        W(2.5, 2.8, "we"), W(2.8, 3.1, "should"), W(3.1, 3.5, "go", unitEnd: true),
    ];

    [Fact]
    public void A_commit_inside_a_pause_longer_than_the_threshold_is_exactly_one_cut_off_and_a_fragment()
    {
        // 750 ms after "think" ends the endpointer commits; the turn ends 750 ms after "go".
        var s = Score(Pause, [new Commit(1.75, 0.0), new Commit(4.25, 2.4)]);
        Assert.Equal(1, s.Turns);
        Assert.Equal(1, s.CutOffs);
        Assert.Equal(1, s.TurnsCutOff);
        Assert.Equal(100, s.PercentTurnsCutOff);
        Assert.Equal(2, s.CommitsWithWords);
        Assert.Equal(1, s.Fragments);                       // "I think" is not a complete thought; "we should go." is
        Assert.Equal(1, s.TurnsClosed);
        Assert.Equal(0.75, Assert.Single(s.Latencies), 6);   // from the end of the last word, not of the first commit
    }

    [Fact]
    public void A_commit_at_a_sentence_end_is_not_a_fragment_and_latency_runs_from_the_last_word_end()
    {
        var s = Score(Pause, [new Commit(5.0, 0.0)]);
        Assert.Equal(0, s.CutOffs);
        Assert.Equal(0, s.Fragments);
        Assert.Equal(1, s.CommitsWithWords);
        Assert.Equal(1.5, Assert.Single(s.Latencies), 6);
    }

    [Fact]
    public void Cut_offs_per_minute_use_the_time_inside_turns()
    {
        var s = Score(Pause, [new Commit(1.75, 0.0), new Commit(4.25, 2.4)]);
        Assert.Equal(3.5, s.SpeechSeconds, 6);
        Assert.Equal(60 / 3.5, s.CutOffsPerMinute, 6);
    }

    [Fact]
    public void A_commit_during_the_last_word_is_not_a_cut_off()
    {
        // Committed after the last word started: nothing more of the turn was left to say.
        var s = Score(Pause, [new Commit(3.2, 0.0)]);
        Assert.Equal(0, s.CutOffs);
        Assert.Equal(1, s.TurnsClosed);
    }

    [Fact]
    public void Someone_else_taking_the_floor_splits_turns_but_a_backchannel_does_not()
    {
        EvalWord[] words = [W(0, 1, "Done", unitEnd: true), W(3, 4, "Next", unitEnd: true)];
        var backchannel = Turns.Build(words, [new EvalSpurt(1.5, 2.0, "B", "yeah")]);
        Assert.Single(backchannel);
        var floor = Turns.Build(words, [new EvalSpurt(1.2, 2.8, "B", "okay so what about the remote")]);
        Assert.Equal(2, floor.Count);
        // Talking over the wearer without filling a pause does not split their turn.
        var overlap = Turns.Build([W(0, 1, "a"), W(1, 2, "b")], [new EvalSpurt(0.5, 1.8, "B", "long overlap")]);
        Assert.Single(overlap);
    }

    [Fact]
    public void With_two_turns_a_commit_between_them_is_not_a_cut_off()
    {
        EvalWord[] words = [W(0, 1, "Done", unitEnd: true), W(3, 4, "Next", unitEnd: true)];
        EvalSpurt[] others = [new(1.2, 2.8, "B", "okay so what about the remote")];
        var s = Score(words, [new Commit(1.75, 0), new Commit(4.75, 2.9)], others);
        Assert.Equal(2, s.Turns);
        Assert.Equal(0, s.CutOffs);
        Assert.Equal(2, s.TurnsClosed);
        Assert.Equal([0.75, 0.75], s.Latencies.Select(l => Math.Round(l, 6)));
    }

    [Fact]
    public void A_turn_not_closed_before_the_next_one_is_merged_and_an_undelivered_turn_is_missed()
    {
        EvalWord[] words = [W(0, 1, "One", unitEnd: true), W(1.5, 2, "two", unitEnd: true), W(10, 11, "three", unitEnd: true)];
        EvalSpurt[] others = [new(1.05, 1.45, "B", "ok"), new(1.0, 1.48, "C", "long enough to take the floor")];
        // Both are shorter than a second: backchannels, so they do not split the turn.
        Assert.Single(Turns.Build(words[..2], others));

        EvalSpurt[] floor = [new(1.0, 2.5, "C", "a real turn")];
        var s = Score(words, [new Commit(2.75, 0)], floor);
        // Turns: "One" | "two" | "three". The single commit spans "One" and "two": the first is merged, the second
        // closed, the third never delivered.
        Assert.Equal(3, s.Turns);
        Assert.Equal(1, s.TurnsMerged);
        Assert.Equal(1, s.TurnsClosed);
        Assert.Equal(1, s.TurnsMissed);
    }

    [Fact]
    public void A_commit_with_no_wearer_words_is_empty_and_counted_on_others_when_they_were_talking()
    {
        EvalWord[] words = [W(0, 1, "Hi", unitEnd: true)];
        EvalSpurt[] others = [new(5, 8, "B", "a long answer from someone else")];
        var s = Score(words, [new Commit(1.8, 0), new Commit(8.5, 5.2)], others);
        Assert.Equal(1, s.EmptyCommits);
        Assert.Equal(1, s.EmptyCommitsOnOthers);
        Assert.Equal(1, s.CommitsWithWords);
        Assert.Equal(0, s.Fragments);
    }

    [Fact]
    public void A_cut_off_followed_only_by_a_filled_pause_is_counted_as_filler_only()
    {
        EvalWord[] words = [W(0, 1, "Done", unitEnd: true), W(2.5, 2.8, "um", unitEnd: true)];
        var s = Score(words, [new Commit(1.75, 0), new Commit(3.6, 2.4)]);
        Assert.Equal(1, s.CutOffs);
        Assert.Equal(1, s.CutOffsBeforeFillerOnly);
        Assert.Equal(0, s.Fragments);
    }

    [Fact]
    public void A_cut_off_at_the_maximum_utterance_length_is_counted_at_the_cap()
    {
        EvalWord[] words = [W(0, 1, "long"), W(1, 2, "talk"), W(2, 3, "more", unitEnd: true)];
        var s = TurnEval.Score.Compute("t", words, [], Turns.Build(words, []), [new Commit(1.5, 0), new Commit(3.8, 1.5)], lengthCapSeconds: 1.5);
        Assert.Equal(1, s.CutOffs);
        Assert.Equal(1, s.CutOffsAtLengthCap);
        Assert.Equal(1, s.MultiWordTurnsCutOff);
    }

    [Fact]
    public void Word_edges_shrink_to_the_voiced_windows_inside_them()
    {
        const double win = Replay.WindowSeconds;
        // A word aligned over 0..1.6 s whose voice only fills windows 10..19 (0.32..0.64 s): the rest was a pause.
        var probabilities = Enumerable.Range(0, 60).Select(i => i is >= 10 and < 20 ? 0.9f : 0.05f).ToArray();
        var trimmed = Alignment.TrimToVoice([new EvalWord(0, 1.6, "Okay"), new EvalWord(1.7, 1.8, "mm")], probabilities);
        Assert.Equal(10 * win, trimmed[0].Start, 6);
        Assert.Equal(20 * win, trimmed[0].End, 6);
        Assert.Equal((1.7, 1.8), (trimmed[1].Start, trimmed[1].End));   // no voiced window: left as given
    }

    [Fact]
    public void Sentence_ends_are_read_from_text_when_the_source_leaves_them_out()
    {
        Assert.True(new EvalWord(0, 1, "done.").EndsUnit);
        Assert.True(new EvalWord(0, 1, "really?").EndsUnit);
        Assert.False(new EvalWord(0, 1, "and").EndsUnit);
        Assert.True(new EvalWord(0, 1, "and", SentenceEnd: false, ActEnd: true).EndsUnit);
    }

    [Fact]
    public void Percentile_interpolates()
    {
        Assert.Equal(2.5, Stats.Percentile([1, 2, 3, 4], 50));
        Assert.Equal(3.7, Stats.Percentile([1, 2, 3, 4], 90), 6);
        Assert.True(double.IsNaN(Stats.Percentile([], 50)));
    }
}

public sealed class ReplayTests
{
    private const double Win = Replay.WindowSeconds;

    /// <summary>Probabilities of 0.9 while a word is spoken and 0 otherwise, one per 32 ms window.</summary>
    private static float[] Probabilities(EvalWord[] words, double seconds) =>
        Enumerable.Range(0, (int)(seconds / Win))
            .Select(i => words.Any(w => i * Win < w.End && (i + 1) * Win > w.Start) ? 0.9f : 0f).ToArray();

    private static float[][] Silence(int count) => Enumerable.Range(0, count).Select(_ => new float[Endpointer.WindowSamples]).ToArray();

    [Theory]
    [InlineData(1.5, 1)]  // a pause longer than the 750 ms end of turn silence cuts the speaker off once
    [InlineData(0.5, 0)]  // a shorter one stays in the turn
    public void The_production_endpointer_cuts_off_on_a_long_pause_inside_one_turn(double pause, int cutOffs)
    {
        EvalWord[] words =
        [
            new(0.5, 1.0, "I"), new(1.0, 1.5, "think", false, false),
            new(1.5 + pause, 2.0 + pause, "we"), new(2.0 + pause, 2.5 + pause, "should"), new(2.5 + pause, 3.0 + pause, "go", true, true),
        ];
        var probabilities = Probabilities(words, 6 + pause);
        var result = Replay.Run(new SilenceStrategy(new AudioOptions()), Silence(probabilities.Length), probabilities);
        var s = Score.Compute("t", words, [], Turns.Build(words, []), result.Commits);
        Assert.Equal(cutOffs, s.CutOffs);
        Assert.Equal(cutOffs + 1, s.Commits);
        Assert.Equal(cutOffs, s.Fragments);
        Assert.Equal(1, s.TurnsClosed);
        // 750 ms of silence is 23 windows; the decision lands at most a window after the 750 ms mark.
        Assert.InRange(Assert.Single(s.Latencies), 0.75 - Win, 0.75 + 2 * Win);
    }

    [Fact]
    public void A_commit_is_timed_at_the_end_of_the_window_that_decided_it_and_spans_the_audio_it_holds()
    {
        var probabilities = Enumerable.Repeat(0.9f, 20).Concat(Enumerable.Repeat(0f, 40)).ToArray();
        var result = Replay.Run(new SilenceStrategy(new AudioOptions()), Silence(probabilities.Length), probabilities);
        var commit = Assert.Single(result.Commits);
        // 20 speech windows, then 23 trailing windows reach 750 ms: decided while processing window index 42.
        Assert.Equal(43 * Win, commit.Time, 6);
        Assert.Equal(0, commit.Start, 6);                    // no pre-roll before the first window
    }

    [Fact]
    public void Masked_windows_reach_the_strategy_as_silence()
    {
        var probabilities = Enumerable.Repeat(0.9f, 60).ToArray();
        var mask = Enumerable.Range(0, 60).Select(i => i >= 20).ToArray();
        var result = Replay.Run(new SilenceStrategy(new AudioOptions()), Silence(60), probabilities, mask);
        Assert.Single(result.Commits);
    }

    [Fact]
    public void The_others_only_mask_keeps_a_margin_around_the_wearers_words()
    {
        var mask = Replay.OthersOnlyMask(120, [new EvalWord(1.0, 1.5, "hi")], [new EvalSpurt(0, 3.2, "B")]);
        Assert.True(mask[(int)(0.5 / Win)]);
        Assert.False(mask[(int)(0.9 / Win)]);
        Assert.False(mask[(int)(1.6 / Win)]);
        Assert.True(mask[(int)(2.0 / Win)]);
        Assert.False(mask[(int)(3.3 / Win) + 1]);
    }
}

public sealed class AmiImporterTests
{
    private const string Words = """
        <?xml version="1.0" encoding="ISO-8859-1" standalone="yes"?>
        <nite:root nite:id="X.A.words" xmlns:nite="http://nite.sourceforge.net/">
           <w nite:id="X.A.words0" starttime="1.0" endtime="1.4">Okay</w>
           <w nite:id="X.A.words1" starttime="1.4" endtime="1.4" punc="true">.</w>
           <vocalsound nite:id="X.A.words2" starttime="2.0" endtime="2.0" type="laugh"/>
           <w nite:id="X.A.words3" starttime="3.0" endtime="3.2">so</w>
           <w nite:id="X.A.words4" starttime="3.2" endtime="3.2" punc="true">,</w>
           <w nite:id="X.A.words5" starttime="3.3" endtime="3.6">we&#39;re</w>
           <w nite:id="X.A.words6" starttime="3.6" endtime="4.0">done</w>
           <w nite:id="X.A.words7">untimed</w>
        </nite:root>
        """;

    private const string Acts = """
        <?xml version="1.0" encoding="ISO-8859-1" standalone="yes"?>
        <nite:root nite:id="X.A.dialog-act" xmlns:nite="http://nite.sourceforge.net/">
           <dact nite:id="d1"><nite:child href="X.A.words.xml#id(X.A.words0)..id(X.A.words1)"/></dact>
           <dact nite:id="d2"><nite:child href="X.A.words.xml#id(X.A.words3)"/></dact>
           <dact nite:id="d3"><nite:child href="X.A.words.xml#id(X.A.words5)..id(X.A.words7)"/></dact>
        </nite:root>
        """;

    [Fact]
    public void Punctuation_marks_sentence_ends_and_dialogue_acts_mark_act_ends()
    {
        var words = AmiImporter.ParseWords(Words, Acts).Select(w => w.Word).ToList();
        Assert.Equal(["Okay", "so", "we're", "done"], words.Select(w => w.Text));
        Assert.Equal([true, false, false, false], words.Select(w => w.SentenceEnd ?? false));
        Assert.Equal([true, true, false, true], words.Select(w => w.ActEnd ?? false));
        Assert.Equal(3.3, words[2].Start);
    }

    [Fact]
    public void Other_speakers_words_join_into_spurts()
    {
        var words = AmiImporter.ParseWords(Words, null);
        var spurts = AmiImporter.Spurts(words, "A").ToList();
        Assert.Equal(2, spurts.Count);
        Assert.Equal((3.0, 4.0), (spurts[1].Start, spurts[1].End));
        Assert.Equal("so we're done", spurts[1].Text);
    }

    [Fact]
    public void Channels_map_participants_to_headsets()
    {
        var map = AmiImporter.ReadChannels("""
            <nite:root xmlns:nite="http://nite.sourceforge.net/">
              <meeting observation="ES2002a"><speaker nxt_agent="B" channel="1"/><speaker nxt_agent="A" channel="0"/></meeting>
            </nite:root>
            """);
        Assert.Equal(1, map["ES2002a"]["B"]);
        Assert.Equal(0, map["ES2002a"]["A"]);
    }
}
