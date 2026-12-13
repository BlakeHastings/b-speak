using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval.Tests;

/// <summary>TALK-OVER, UNREPAIRED FRAGMENT and FLOOR LATENCY on hand-built timelines with the answers stated.</summary>
public sealed class FloorScoringTests
{
    private static EvalWord W(double start, double end, string text, bool unitEnd = false) =>
        new(start, end, text, SentenceEnd: unitEnd, ActEnd: false);

    private static Score Score(EvalWord[] words, Commit[] commits, double[] floors, double repair = 3.0, EvalSpurt[]? others = null)
    {
        others ??= [];
        return TurnEval.Score.Compute("t", words, others, Turns.Build(words, others), commits, floors: floors, repairWindowSeconds: repair);
    }

    // One turn, 0.0 to 3.5 s: "I think ... we should go." with a 1.5 s pause after "think". The last word starts at 3.1 s.
    private static readonly EvalWord[] Pause =
    [
        W(0.0, 0.4, "I"), W(0.4, 1.0, "think"),
        W(2.5, 2.8, "we"), W(2.8, 3.1, "should"), W(3.1, 3.5, "go", unitEnd: true),
    ];

    // Today's rule: commit 750 ms into the pause (1.75 s), floor 700 ms later (2.45 s), before "we" at 2.5 s.
    private static readonly Commit[] TwoCommits = [new(1.75, 0.0), new(4.25, 2.4)];

    [Fact]
    public void A_floor_opening_inside_the_pause_is_one_talk_over_and_the_fragment_is_unrepaired()
    {
        var s = Score(Pause, TwoCommits, [2.45, 4.95]);
        Assert.Equal(1, s.TalkOvers);
        Assert.Equal(1, s.TurnsTalkedOver);
        Assert.Equal(1, s.MultiWordTurnsTalkedOver);
        Assert.Equal(1, s.Fragments);                       // "I think"
        Assert.Equal(1, s.UnrepairedFragments);             // the floor opened (2.45 s) before "we" (2.5 s)
        Assert.Equal(1.45, Assert.Single(s.FloorLatencies), 6);  // 4.95 - 3.5
    }

    [Fact]
    public void When_the_speaker_resumes_before_the_floor_opens_there_is_no_talk_over_and_the_fragment_is_repaired()
    {
        // The floor after the first commit never opened: "we" (2.5 s) came first.
        var s = Score(Pause, TwoCommits, [4.95]);
        Assert.Equal(0, s.TalkOvers);
        Assert.Equal(0, s.TurnsTalkedOver);
        Assert.Equal(1, s.Fragments);
        Assert.Equal(0, s.UnrepairedFragments);
        Assert.Equal(1, s.CutOffs);                         // the ship still cut the turn: a cut-off, not a talk-over
    }

    [Fact]
    public void A_floor_opening_during_the_last_word_is_not_a_talk_over()
    {
        var s = Score(Pause, [new Commit(3.2, 0.0)], [3.2]);
        Assert.Equal(0, s.TalkOvers);
        Assert.Equal(-0.3, Assert.Single(s.FloorLatencies), 6);
    }

    [Fact]
    public void A_floor_opening_at_the_first_word_start_is_not_inside_the_turn()
    {
        var s = Score(Pause, [new Commit(4.25, 0.0)], [0.0, 4.95]);
        Assert.Equal(0, s.TalkOvers);
    }

    [Fact]
    public void Two_floor_openings_inside_one_turn_count_twice_but_the_turn_once()
    {
        EvalWord[] words = [W(0, 1, "a"), W(3, 4, "b"), W(6, 7, "c", unitEnd: true)];
        var s = Score(words, [new Commit(1.75, 0), new Commit(4.75, 2.5), new Commit(7.75, 5.5)], [2.45, 5.45, 8.45]);
        Assert.Equal(2, s.TalkOvers);
        Assert.Equal(1, s.TurnsTalkedOver);
        Assert.Equal(1.45, Assert.Single(s.FloorLatencies), 6);
    }

    [Fact]
    public void A_floor_opening_after_someone_else_took_the_floor_is_not_a_talk_over()
    {
        EvalWord[] words = [W(0, 1, "Done", unitEnd: true), W(5, 6, "Next", unitEnd: true)];
        EvalSpurt[] others = [new(1.5, 4.5, "B", "okay so what about the remote")];
        var s = Score(words, [new Commit(1.75, 0), new Commit(6.75, 4.8)], [2.45, 7.45], others: others);
        Assert.Equal(2, s.Turns);
        Assert.Equal(0, s.TalkOvers);
        Assert.Equal([1.45, 1.45], s.FloorLatencies.Select(x => Math.Round(x, 6)));
    }

    [Fact]
    public void A_continuation_after_the_repair_window_leaves_the_fragment_unrepaired()
    {
        // "I think", then 4 s of silence, then the rest. Commit at 1.75 s; "we" starts at 5.0 s, 3.25 s later.
        EvalWord[] words = [W(0.0, 0.4, "I"), W(0.4, 1.0, "think"), W(5.0, 5.3, "we"), W(5.3, 5.6, "go", unitEnd: true)];
        Commit[] commits = [new(1.75, 0.0), new(6.35, 4.9)];
        Assert.Equal(1, Score(words, commits, []).UnrepairedFragments);
        Assert.Equal(0, Score(words, commits, [], repair: 4.0).UnrepairedFragments);
    }

    [Fact]
    public void A_fragment_nothing_follows_is_unrepaired_and_a_complete_commit_never_counts()
    {
        Assert.Equal(1, Score([W(0, 0.5, "so"), W(0.5, 1.0, "um")], [new Commit(1.75, 0)], []).UnrepairedFragments);
        Assert.Equal(0, Score([W(0, 0.5, "Yes", unitEnd: true)], [new Commit(1.25, 0)], [1.95]).UnrepairedFragments);
    }

    [Fact]
    public void A_floor_that_opens_at_the_moment_of_the_commit_counts_for_the_repair()
    {
        // Two-stage can open the floor in the same window it ships; "we" at 2.5 s is then too late.
        var s = Score(Pause, TwoCommits, [1.75, 4.25]);
        Assert.Equal(1, s.UnrepairedFragments);
        Assert.Equal(1, s.TalkOvers);
    }

    [Fact]
    public void A_turn_the_floor_never_opened_after_is_held_and_has_no_floor_latency()
    {
        var s = Score(Pause, TwoCommits, []);
        Assert.Equal(1, s.TurnsFloorHeld);
        Assert.Empty(s.FloorLatencies);
        Assert.Equal(0, s.TalkOvers);
    }
}

/// <summary>The floor rules and the strategy machine, on synthetic voice probabilities.</summary>
public sealed class TurnStrategyTests
{
    private const double Win = Replay.WindowSeconds;

    private static float[][] Silence(int count) => Enumerable.Range(0, count).Select(_ => new float[Endpointer.WindowSamples]).ToArray();

    /// <summary>Runs of (probability, windows).</summary>
    private static float[] Runs(params (float P, int Windows)[] runs) => [.. runs.SelectMany(r => Enumerable.Repeat(r.P, r.Windows))];

    private sealed class FakeScorer(Func<int, int, float> answer) : ITurnEndScorer
    {
        public List<(int Start, int End)> Calls { get; } = [];
        public float Probability(int startWindow, int endWindow)
        {
            Calls.Add((startWindow, endWindow));
            return answer(startWindow, endWindow);
        }
    }

    private static ReplayResult Run(IEndpointingStrategy strategy, float[] p) => Replay.Run(strategy, Silence(p.Length), p);

    [Fact]
    public void Todays_floor_opens_the_gap_after_the_commit()
    {
        // 20 windows of speech, then silence: the commit is decided at window 42 (23 windows of silence), the floor
        // 22 windows (700 ms) later, at the end of window 64.
        var r = Run(new SilenceStrategy(new AudioOptions()), Runs((0.9f, 20), (0f, 80)));
        Assert.Equal(43 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal(65 * Win, Assert.Single(r.Floors), 6);
    }

    [Fact]
    public void Todays_floor_waits_when_the_speaker_starts_again_inside_the_gap()
    {
        // Commit at window 42; speech again from window 50 (announced at 54, before the floor's 64); the second
        // utterance commits at window 92, and the floor opens once, 22 windows after that.
        var r = Run(new SilenceStrategy(new AudioOptions()), Runs((0.9f, 20), (0f, 30), (0.9f, 20), (0f, 60)));
        Assert.Equal(2, r.Commits.Count);
        Assert.Equal(93 * Win, r.Commits[1].Time, 6);
        Assert.Equal(115 * Win, Assert.Single(r.Floors), 6);
    }

    [Fact]
    public void The_silence_rule_through_TurnStrategy_matches_the_production_endpointer_window_for_window()
    {
        var random = new Random(7);
        var p = new List<float>();
        while (p.Count < 20_000)
        {
            var speech = random.NextDouble() < 0.5;
            var length = random.Next(1, speech ? 80 : 60);
            for (var i = 0; i < length; i++) p.Add(speech ? (float)(0.3 + 0.7 * random.NextDouble()) : (float)(0.6 * random.NextDouble()));
        }
        var options = new AudioOptions { MaxUtteranceSeconds = 5 };   // exercise the length cap too
        var production = Run(new SilenceStrategy(options), [.. p]);
        var simulated = Run(new TurnStrategy(options, new TurnOptions(), ShipRule.Silence, FloorRule.Gap, null), [.. p]);
        Assert.True(production.Commits.Count > 50);
        Assert.Equal(production.Commits, simulated.Commits);
        Assert.Equal(production.Abandoned, simulated.Abandoned);
        Assert.Equal(production.Onsets, simulated.Onsets);
        Assert.Equal(production.Floors, simulated.Floors);
    }

    [Fact]
    public void Smart_turn_ships_at_the_first_check_when_the_model_says_done()
    {
        // SmartSilenceMs 300 is 9 windows: speech ends at window 19, the 9th silent window is window 28.
        var scorer = new FakeScorer((_, _) => 0.9f);
        var r = Run(new TurnStrategy(new AudioOptions(), new TurnOptions(), ShipRule.SmartTurn, FloorRule.Gap, scorer), Runs((0.9f, 20), (0f, 80)));
        Assert.Equal(29 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal((0, 29), Assert.Single(scorer.Calls));          // the turn so far, up to and including window 28
        Assert.Equal((29 + 22) * Win, Assert.Single(r.Floors), 6);   // the floor rule is still today's gap
    }

    [Fact]
    public void Smart_turn_rechecks_while_the_silence_lasts_and_ships_at_the_cap()
    {
        // ShipCapMs 1600 is 50 windows; checks at 9, 18, 27, 36, 45 windows of silence all say "not done".
        var scorer = new FakeScorer((_, _) => 0.1f);
        var turn = new TurnOptions { ShipCapMs = 1600 };
        var strategy = new TurnStrategy(new AudioOptions(), turn, ShipRule.SmartTurn, FloorRule.Gap, scorer);
        var r = Run(strategy, Runs((0.9f, 20), (0f, 80)));
        Assert.Equal(70 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal([29, 38, 47, 56, 65], scorer.Calls.Select(c => c.End));
        Assert.Equal(5, strategy.ModelCalls);
        Assert.Equal(5, r.ModelCalls);
    }

    [Fact]
    public void Smart_turn_hears_the_turn_from_its_onset_with_pre_roll_and_never_the_future()
    {
        var fed = 0;
        var scorer = new FakeScorer((_, end) =>
        {
            Assert.True(end <= fed, $"asked for audio up to window {end} with only {fed} fed");
            return 0.9f;
        });
        var strategy = new TurnStrategy(new AudioOptions(), new TurnOptions(), ShipRule.SmartTurn, FloorRule.Gap, scorer);
        foreach (var p in Runs((0f, 30), (0.9f, 20), (0f, 40)))
        {
            fed++;
            strategy.Process(new float[Endpointer.WindowSamples], p);
        }
        // Onset at window 30; 250 ms of pre-roll is 8 windows, so the turn starts at window 22.
        Assert.Equal(22, Assert.Single(scorer.Calls).Start);
    }

    [Fact]
    public void Two_stage_ships_on_silence_and_opens_the_floor_only_when_the_model_says_done()
    {
        // Ship at window 42 (750 ms). The model says done only for audio ending at window 52 or later. Checks run
        // at the ship and at 27 and 36 windows of silence (windows 46 and 55): the floor opens at the end of window 55.
        var scorer = new FakeScorer((_, end) => end >= 52 ? 0.9f : 0.1f);
        var r = Run(new TurnStrategy(new AudioOptions(), new TurnOptions(), ShipRule.Silence, FloorRule.SmartTurn, scorer), Runs((0.9f, 20), (0f, 80)));
        Assert.Equal(43 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal(56 * Win, Assert.Single(r.Floors), 6);
        Assert.Equal([43, 47, 56], scorer.Calls.Select(c => c.End));
    }

    [Fact]
    public void Two_stage_never_opens_the_floor_before_a_ship()
    {
        var scorer = new FakeScorer((_, _) => 0.9f);
        var r = Run(new TurnStrategy(new AudioOptions(), new TurnOptions(), ShipRule.Silence, FloorRule.SmartTurn, scorer), Runs((0.9f, 20), (0f, 80)));
        Assert.Equal(r.Commits.Select(c => c.Time), r.Floors);      // done at the first chance: the ship itself
    }

    [Fact]
    public void Two_stage_holds_the_floor_when_the_speaker_starts_again_and_caps_the_wait()
    {
        // The model never says done; FloorCapMs 1600 is 50 windows. Speech resumes at window 60, before the cap
        // (window 69), so the floor stays shut; the second utterance ships at window 102 and the floor opens at the
        // cap, 50 windows of silence after the speech ended at window 79: the end of window 129.
        var scorer = new FakeScorer((_, _) => 0.1f);
        var turn = new TurnOptions { FloorCapMs = 1600 };
        var r = Run(new TurnStrategy(new AudioOptions(), turn, ShipRule.Silence, FloorRule.SmartTurn, scorer), Runs((0.9f, 20), (0f, 40), (0.9f, 20), (0f, 80)));
        Assert.Equal(2, r.Commits.Count);
        Assert.Equal(130 * Win, Assert.Single(r.Floors), 6);
        // The second check hears the whole turn: both utterances, from the first onset.
        Assert.All(scorer.Calls.Where(c => c.End > 80), c => Assert.Equal(0, c.Start));
    }

    [Theory]
    [InlineData(0.9f, 65)]    // done: opens at 45 windows (1440 ms) of silence, where today's gap floor opens
    [InlineData(0.1f, 114)]   // not done: held to the 3000 ms cap, 94 windows of silence
    public void With_a_minimum_silence_smart_turn_can_only_hold_the_floor_longer(float answer, int floorWindow)
    {
        var scorer = new FakeScorer((_, _) => answer);
        var turn = new TurnOptions { FloorMinSilenceMs = 1440, FloorCapMs = 3000 };
        var r = Run(new TurnStrategy(new AudioOptions(), turn, ShipRule.Silence, FloorRule.SmartTurn, scorer), Runs((0.9f, 20), (0f, 120)));
        Assert.Equal(43 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal(floorWindow * Win, Assert.Single(r.Floors), 6);
        Assert.All(scorer.Calls, c => Assert.True(c.End >= 65));
    }

    [Theory]
    [InlineData(false, 111)]  // the noise at window 60 starts the silence over: the cap is 50 windows after it
    [InlineData(true, 70)]    // counted from the ship's silence (speech ended at window 19): 50 windows after that
    public void Noise_after_the_ship_stretches_the_cap_unless_it_counts_from_the_ship(bool fromShip, int floorWindow)
    {
        var scorer = new FakeScorer((_, _) => 0.1f);
        var turn = new TurnOptions { FloorMinSilenceMs = 1200, FloorCapMs = 1600, FloorCapFromShip = fromShip };
        // One loud window at 60: too short to announce an onset, so the floor is not held for it.
        var r = Run(new TurnStrategy(new AudioOptions(), turn, ShipRule.Silence, FloorRule.SmartTurn, scorer), Runs((0.9f, 20), (0f, 40), (0.6f, 1), (0f, 80)));
        Assert.Equal(43 * Win, Assert.Single(r.Commits).Time, 6);
        Assert.Equal(floorWindow * Win, Assert.Single(r.Floors), 6);
    }

    [Fact]
    public void A_cap_that_waits_for_a_pause_cuts_at_the_first_pause_past_the_cap()
    {
        // MaxUtteranceSeconds 3 is 94 windows. Speech runs to window 99, then a 10 window pause: today cuts at
        // window 93 mid-speech; CapPauseMs 300 (9 windows) cuts in the pause instead, at its 9th window, 108.
        var o = new AudioOptions { MaxUtteranceSeconds = 3 };
        var p = Runs((0.9f, 100), (0f, 10), (0.9f, 30), (0f, 40));
        var today = Run(new TurnStrategy(o, new TurnOptions(), ShipRule.Silence, FloorRule.Gap, null), p);
        var waits = Run(new TurnStrategy(o, new TurnOptions { CapPauseMs = 300 }, ShipRule.Silence, FloorRule.Gap, null), p);
        Assert.Equal(94 * Win, today.Commits[0].Time, 6);
        Assert.Equal(109 * Win, waits.Commits[0].Time, 6);
    }
}
