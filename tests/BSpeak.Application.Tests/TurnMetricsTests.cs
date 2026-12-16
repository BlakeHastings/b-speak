using BSpeak.Application;

namespace BSpeak.Application.Tests;

/// <summary>The probable cut-off heuristics, on synthetic sequences in seconds of captured audio.</summary>
public sealed class TurnMetricsTests
{
    [Fact]
    public void Resuming_0_9_s_after_a_commit_is_a_probable_cut_off()
    {
        var m = new TurnMetrics();
        m.Onset(1.0);
        Assert.Null(m.Committed(4.0));
        m.Onset(4.9);
        var verdict = m.Committed(7.0);

        Assert.Equal(TurnVerdictKind.ProbableCutOff, verdict!.Kind);
        Assert.Equal(0.9, verdict.SecondsAfterCommit, 3);
        Assert.Equal(new TurnStats(2, 0, 1, 0, 2.0, 1.5), m.Snapshot());
    }

    [Fact]
    public void Resuming_3_s_after_a_commit_is_not_a_cut_off()
    {
        var m = new TurnMetrics();
        m.Onset(1.0);
        m.Committed(4.0);
        m.Onset(7.0);
        Assert.Null(m.Committed(9.0));
        Assert.Equal(0, m.Snapshot().ProbableCutOffs);
    }

    [Fact]
    public void Resuming_over_an_agent_that_started_soon_after_the_commit_is_a_barge_in_not_a_cut_off()
    {
        var m = new TurnMetrics();
        m.Onset(1.0);
        m.Committed(4.0);
        m.AgentStarted(4.6);
        m.Onset(4.9); // within 2 s of the commit, but an agent is already speaking
        m.AgentStopped(4.9);
        var verdict = m.Committed(7.0);

        Assert.Equal(TurnVerdictKind.ProbableTalkedOver, verdict!.Kind);
        Assert.Equal(0.6, verdict.SecondsAfterCommit, 3);
        var stats = m.Snapshot();
        Assert.Equal(0, stats.ProbableCutOffs);
        Assert.Equal(1, stats.BargeIns);
        Assert.Equal(1, stats.ProbableTalkedOver);
    }

    [Fact]
    public void A_barge_in_on_an_agent_that_started_late_is_only_a_barge_in()
    {
        var m = new TurnMetrics();
        m.Committed(4.0);
        m.AgentStarted(6.0);
        m.Onset(8.0);
        m.AgentStopped(8.0);
        Assert.Null(m.Committed(9.0));
        Assert.Equal(new TurnStats(2, 1, 0, 0, 2.0, 1.5), m.Snapshot());
    }

    [Fact]
    public void Resuming_after_an_agent_spoke_and_finished_is_neither()
    {
        var m = new TurnMetrics();
        m.Committed(4.0);
        m.AgentStarted(4.5);
        m.AgentStopped(5.2);
        m.Onset(5.5);
        Assert.Null(m.Committed(7.0));
        var stats = m.Snapshot();
        Assert.Equal(0, stats.ProbableCutOffs);
        Assert.Equal(0, stats.BargeIns);
    }

    [Fact]
    public void A_resumption_that_is_abandoned_as_noise_does_not_count()
    {
        var m = new TurnMetrics();
        m.Committed(4.0);
        m.Onset(4.5);
        m.Abandoned(4.9);
        Assert.Equal(0, m.Snapshot().ProbableCutOffs);

        // A real resumption after the cough, still inside the window, does.
        m.Onset(5.5);
        Assert.Equal(TurnVerdictKind.ProbableCutOff, m.Committed(8.0)!.Kind);
    }

    [Fact]
    public void The_first_turn_of_a_session_is_never_a_cut_off()
    {
        var m = new TurnMetrics();
        m.Onset(0.2);
        Assert.Null(m.Committed(2.0));
        Assert.Equal(1, m.Snapshot().Commits);
    }

    [Fact]
    public void A_barge_in_dropped_as_noise_is_counted_apart()
    {
        var m = new TurnMetrics();
        m.Committed(4.0);
        m.AgentStarted(10.0);
        m.Onset(12.0);          // a cough while the agent plays
        m.Abandoned(12.8);      // ducked, and the agent carried on
        m.Onset(20.0);          // the owner really interrupts
        m.AgentStopped(20.2);
        m.Committed(22.0);
        m.Onset(30.0);          // noise with nothing playing is no barge-in
        m.Abandoned(30.8);

        var stats = m.Snapshot();
        Assert.Equal(2, stats.BargeIns);
        Assert.Equal(1, stats.NoiseBargeIns);
    }
}
