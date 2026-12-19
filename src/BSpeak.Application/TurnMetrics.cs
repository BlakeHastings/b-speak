namespace BSpeak.Application;

/// <summary>What <see cref="TurnMetrics"/> concluded about the turn that just committed.</summary>
public enum TurnVerdictKind
{
    /// <summary>You started again soon after your last turn ended, before any agent began speaking.</summary>
    ProbableCutOff,

    /// <summary>An agent began speaking soon after your last turn ended, and you talked over it to go on.</summary>
    ProbableTalkedOver,
}

/// <param name="SecondsAfterCommit">
/// For a cut-off: how long after the previous commit you started again. For talked-over: how long after the previous
/// commit the agent began speaking.
/// </param>
public sealed record TurnVerdict(TurnVerdictKind Kind, double SecondsAfterCommit);

/// <param name="Commits">Turns the endpointer ended and sent to speech to text.</param>
/// <param name="BargeIns">Times you started speaking while an agent was playing (an onset), counting the ones later dropped as noise (<see cref="NoiseBargeIns"/>).</param>
/// <param name="ProbableCutOffs">
/// Commits followed, within <paramref name="CutOffWindowSeconds"/> and before any agent speech began, by you speaking
/// again (that turn itself committed). The endpointer probably ended your turn in the middle of a thought.
/// </param>
/// <param name="ProbableTalkedOver">
/// Barge-ins on agent speech that began within <paramref name="TalkedOverWindowSeconds"/> of a commit (that turn itself
/// committed): the agent probably started over the rest of your thought.
/// </param>
public sealed record TurnStats(int Commits, int BargeIns, int ProbableCutOffs, int ProbableTalkedOver,
    double CutOffWindowSeconds, double TalkedOverWindowSeconds)
{
    /// <summary>Times the capture side let an agent have the floor after you stopped, by why.</summary>
    public FloorReleaseCounts FloorReleases { get; init; } = new(0, 0, 0);

    /// <summary>
    /// Barge-ins the endpointer then dropped as too short to be speech (a cough, a click). With
    /// <c>audio.bargeInDuckDb</c> set the agent was only ducked for them and carried on; without it they stopped it.
    /// </summary>
    public int NoiseBargeIns { get; init; }

    /// <summary>Commits that did not wait for the whole end-of-turn silence, because Smart Turn and the transcript agreed you had finished.</summary>
    public int EarlyEnds { get; init; }
}

/// <summary>Why the capture side let an agent have the floor after a turn of yours.</summary>
public enum FloorReleaseReason
{
    /// <summary>Smart Turn heard you finish, after the minimum silence.</summary>
    SmartTurn,

    /// <summary>Smart Turn kept hearing "not done", and the silence reached the cap.</summary>
    Cap,

    /// <summary>No Smart Turn (off, missing or failing): a fixed gap after you stopped.</summary>
    Fallback,
}

/// <param name="SmartTurn">Released because Smart Turn heard you finish.</param>
/// <param name="Cap">Released at the cap while Smart Turn still heard "not done".</param>
/// <param name="Fallback">Released by the fixed gap, without Smart Turn.</param>
public sealed record FloorReleaseCounts(int SmartTurn, int Cap, int Fallback);

/// <summary>
/// Live heuristics for "how often does it cut me off", fed from the capture side in one time base (seconds of
/// audio fed to the endpointer). A resumption is judged when the endpointer reports onset and is only counted
/// once that new turn commits, so a cough that is abandoned as noise does not count. Thread safe.
/// </summary>
public sealed class TurnMetrics(double cutOffWindowSeconds = TurnMetrics.DefaultCutOffWindowSeconds, double talkedOverWindowSeconds = TurnMetrics.DefaultTalkedOverWindowSeconds)
{
    public const double DefaultCutOffWindowSeconds = 2.0;
    public const double DefaultTalkedOverWindowSeconds = 1.5;

    private readonly object _gate = new();
    private double? _lastCommit;
    private double? _agentStartedAfterCommit;
    private bool _agentPlaying;
    private TurnVerdict? _pending;
    private int _commits, _bargeIns, _cutOffs, _talkedOver, _noiseBargeIns, _earlyEnds;
    private bool _bargeInOpen;
    private readonly int[] _releases = new int[3];

    public TurnStats Snapshot()
    {
        lock (_gate)
            return new TurnStats(_commits, _bargeIns, _cutOffs, _talkedOver, cutOffWindowSeconds, talkedOverWindowSeconds)
            {
                FloorReleases = new FloorReleaseCounts(_releases[0], _releases[1], _releases[2]),
                NoiseBargeIns = _noiseBargeIns,
                EarlyEnds = _earlyEnds,
            };
    }

    /// <summary>The capture side let an agent have the floor after your turn.</summary>
    public void FloorReleased(FloorReleaseReason reason)
    {
        lock (_gate) _releases[(int)reason]++;
    }

    /// <summary>The endpointer heard you start speaking.</summary>
    public void Onset(double seconds)
    {
        lock (_gate)
        {
            _pending = null;
            _bargeInOpen = _agentPlaying;
            if (_agentPlaying)
            {
                _bargeIns++;
                if (_lastCommit is { } c && _agentStartedAfterCommit is { } s && s - c <= talkedOverWindowSeconds)
                    _pending = new TurnVerdict(TurnVerdictKind.ProbableTalkedOver, s - c);
            }
            else if (_lastCommit is { } c && _agentStartedAfterCommit is null && seconds - c <= cutOffWindowSeconds)
                _pending = new TurnVerdict(TurnVerdictKind.ProbableCutOff, seconds - c);
        }
    }

    /// <summary>The endpointer ended your turn. Returns the verdict on how this turn began, if it counts as one.</summary>
    /// <param name="early">It ended before the whole end-of-turn silence.</param>
    public TurnVerdict? Committed(double seconds, bool early = false)
    {
        lock (_gate)
        {
            _commits++;
            if (early) _earlyEnds++;
            var verdict = _pending;
            _pending = null;
            _bargeInOpen = false;
            if (verdict?.Kind == TurnVerdictKind.ProbableCutOff) _cutOffs++;
            else if (verdict?.Kind == TurnVerdictKind.ProbableTalkedOver) _talkedOver++;
            _lastCommit = seconds;
            _agentStartedAfterCommit = null;
            return verdict;
        }
    }

    /// <summary>The endpointer dropped the turn as noise: whatever it began does not count, and a barge-in it began was noise.</summary>
    public void Abandoned(double seconds)
    {
        lock (_gate)
        {
            _pending = null;
            if (_bargeInOpen) _noiseBargeIns++;
            _bargeInOpen = false;
        }
    }

    /// <summary>An agent's speech began playing.</summary>
    public void AgentStarted(double seconds)
    {
        lock (_gate)
        {
            _agentPlaying = true;
            if (_lastCommit is not null) _agentStartedAfterCommit ??= seconds;
        }
    }

    /// <summary>An agent's speech finished or was interrupted.</summary>
    public void AgentStopped(double seconds)
    {
        lock (_gate) _agentPlaying = false;
    }
}
