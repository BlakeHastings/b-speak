using BSpeak.Domain;

namespace BSpeak.Application;

/// <summary>
/// The host's application core. Every adapter (CLI over HTTP, MCP later) and every infrastructure
/// callback (voice detection, speech to text, playback) goes through here.
/// </summary>
/// <remarks>
/// Commands run one at a time under a lock. After each command the events it produced are appended
/// to the log and the deterministic policies run, which may issue further commands. Side effects on
/// the audio devices (play, stop, earcon) are collected and run after the lock is released.
/// </remarks>
public sealed class RoomService
{
    private readonly object _gate = new();
    private readonly Room _room;
    private readonly SpeechRules _rules;
    private readonly IClock _clock;
    private readonly IEventLog _log;
    private readonly IPlayback _playback;
    private readonly Dictionary<string, Speech> _speeches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _openWaits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Handoff> _handoffs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _grantedVoices = new(StringComparer.Ordinal);
    private readonly TimeSpan? _shutdownWhenEmpty;
    private bool _everOccupied;
    private DateTimeOffset? _emptyAndQuietSince;
    private List<Action> _effects = [];
    private int _announcementCounter;
    private string? _announcing;
    private int _speechCounter;
    private int _handoffCounter;
    private int? _onsetPending;
    private int? _provisional;
    private bool _ducked;

    /// <param name="shutdownWhenEmpty">
    /// How long the room must stay empty and quiet, after someone has been in it, before <see cref="ShouldShutDown"/>
    /// turns true. Null never shuts down.
    /// </param>
    public RoomService(RoomSettings settings, SpeechRules rules, IClock clock, IEventLog log, IPlayback playback, TimeSpan? shutdownWhenEmpty = null)
    {
        _shutdownWhenEmpty = shutdownWhenEmpty;
        _room = new Room(settings);
        _rules = rules;
        _clock = clock;
        _log = log;
        _playback = playback;
    }

    public IEventLog Log => _log;

    /// <summary>How many granted speeches still have their voice remembered. For tests: it must not grow without bound.</summary>
    internal int GrantedVoiceCount
    {
        get { lock (_gate) return _grantedVoices.Count; }
    }

    /// <summary>
    /// True once the room has had someone in it, then stayed empty with nothing playing or waiting to play for the
    /// whole grace period. Checked on each <see cref="Tick"/>; the host stops when it turns true. A room nobody has
    /// joined yet never counts, so a freshly started host waits for its first agent however long that takes.
    /// </summary>
    public bool ShouldShutDown { get; private set; }

    // ================= agent commands

    /// <summary>Names handed out when an agent joins without choosing one. Chosen to sound distinct from each other.</summary>
    public static readonly IReadOnlyList<string> NamePool = ["Atlas", "Nova", "Juno", "Felix", "Iris", "Orion", "Hazel", "Milo", "Sage", "Quinn"];

    /// <param name="name">The name to join as, or null to take the first free name from <see cref="NamePool"/>.</param>
    /// <param name="preferredVoiceFor">The voice a name used before, if remembered.</param>
    public JoinResult Join(string? name, Func<string, string?>? preferredVoiceFor = null) => Run(() =>
    {
        Participant p;
        if (!string.IsNullOrWhiteSpace(name)) p = _room.Join(name, _clock.Now, preferredVoiceFor?.Invoke(name.Trim()));
        else
        {
            var free = NamePool.FirstOrDefault(n => _room.Participants.All(x => !Words.SoundsAlike(x.Name, n)))
                ?? throw new DomainViolation("name-pool-empty", "Every pooled name is taken. Join with --name.");
            p = _room.Join(free, _clock.Now, preferredVoiceFor?.Invoke(free));
        }
        return new JoinResult(p.Name, p.Voice, _room.UtteranceCount, _log.Head);
    });

    // ================= handoffs (voice agent to orchestrator)

    public HandoffView PostHandoff(string @as, string text, int? utteranceId) => Run(() =>
    {
        var p = _room.Touch(@as, _clock.Now);
        var handoff = Handoff.Post($"h{_handoffCounter + 1}", p.Name, text, utteranceId, _room);
        _handoffCounter++;
        _handoffs[handoff.Id] = handoff;
        return View(handoff);
    });

    /// <param name="by">Who is updating, for example "orchestrator". Need not be in the room.</param>
    public HandoffView UpdateHandoff(string id, string? by, HandoffStatus status, string? note) => Run(() =>
    {
        var handoff = RequireHandoff(id);
        handoff.Update(by ?? "orchestrator", status, note);
        return View(handoff);
    });

    public HandoffView GetHandoff(string id)
    {
        lock (_gate) return View(RequireHandoff(id));
    }

    public IReadOnlyList<HandoffView> ListHandoffs(HandoffStatus? status = null)
    {
        lock (_gate) return _handoffs.Values.Where(h => status is null || h.Status == status).Select(View).ToList();
    }

    /// <summary>Blocks until at least one handoff is open (unclaimed). Returns them, or an empty list on timeout.</summary>
    public async Task<IReadOnlyList<HandoffView>> WaitForOpenHandoffsAsync(TimeSpan timeout, CancellationToken ct = default) =>
        await WaitAsync(() => ListHandoffs(HandoffStatus.Open) is { Count: > 0 } open ? open : null, timeout, ct) ?? [];

    // ================= inbox (everything the voice agent needs to react to)

    /// <summary>
    /// What happened for this participant after event <paramref name="after"/>: utterances, updates on
    /// handoffs it posted, and its own speeches being interrupted or failing. Pass <see cref="InboxBatch.Next"/> back as <paramref name="after"/>.
    /// </summary>
    public InboxBatch Inbox(string @as, long after)
    {
        var name = Run(() => _room.Touch(@as, _clock.Now).Name);
        return InboxFor(name, after, timedOut: false);
    }

    public async Task<InboxBatch> WaitForInboxAsync(string @as, long after, TimeSpan timeout, CancellationToken ct = default)
    {
        var name = Run(() => _room.Touch(@as, _clock.Now).Name);
        lock (_gate) _openWaits[name] = _openWaits.GetValueOrDefault(name) + 1;
        try
        {
            var found = await WaitAsync(() => InboxFor(name, after, false) is { Items.Count: > 0 } b ? b : null, timeout, ct);
            return found ?? InboxFor(name, after, timedOut: true);
        }
        finally
        {
            lock (_gate)
            {
                if (--_openWaits[name] == 0) _openWaits.Remove(name);
                if (_room.Find(name) is not null) _room.Touch(name, _clock.Now);
            }
        }
    }

    /// <summary>
    /// Who was heard last and how long ago, from the whole retained log, so an agent can tell whether to open
    /// with a micro introduction ("Rovo, a follow-up on ...") or just carry on.
    /// </summary>
    private RoomContext ContextFor(string name)
    {
        var now = _clock.Now;
        string? lastHeard = null;
        DateTimeOffset? lastHeardAt = null, youLastSpoke = null, lastToYou = null;
        foreach (var e in _log.After(0, int.MaxValue))
        {
            switch (e.Event)
            {
                case UserSpoke u:
                    (lastHeard, lastHeardAt) = ("user", e.At);
                    if (IsForYou(u, name)) lastToYou = e.At;
                    break;
                case PlaybackStarted s:
                    (lastHeard, lastHeardAt) = (s.Participant, e.At);
                    break;
                case PlaybackFinished f:
                    (lastHeard, lastHeardAt) = (f.Participant, e.At);
                    if (f.Participant == name) youLastSpoke = e.At;
                    break;
                case SpeechInterrupted i:
                    (lastHeard, lastHeardAt) = (i.Participant, e.At);
                    if (i.Participant == name) youLastSpoke = e.At;
                    break;
            }
        }
        static int? Ago(DateTimeOffset? at, DateTimeOffset now) => at is { } t ? (int)Math.Max(0, (now - t).TotalSeconds) : null;
        return new RoomContext(lastHeard, Ago(lastHeardAt, now), Ago(youLastSpoke, now), Ago(lastToYou, now),
            _room.TurnMode, _room.Hands.FirstOrDefault(h => h.Participant == name)?.SpeechId);
    }

    /// <summary>The sentences of an interrupted speech the user never heard.</summary>
    private string? Unheard(SpeechInterrupted s) =>
        _speeches.GetValueOrDefault(s.SpeechId) is { } speech ? string.Join(" ", speech.Sentences.Skip(s.HeardThrough + 1)) : null;

    private InboxBatch InboxFor(string name, long after, bool timedOut)
    {
        var events = _log.After(after, int.MaxValue);
        var items = new List<InboxItem>();
        foreach (var e in events)
        {
            switch (e.Event)
            {
                case UserSpoke u:
                    items.Add(new InboxItem(e.Seq, "utterance", e.At) { UtteranceId = u.UtteranceId, Text = u.Text, AddressedTo = u.AddressedTo, Focus = u.Focus, ForYou = IsForYou(u, name), Continues = u.Continues });
                    break;
                case HandoffUpdated h when h.From == name:
                    items.Add(new InboxItem(e.Seq, "handoff", e.At) { HandoffId = h.HandoffId, Status = h.Status, Text = h.Note, By = h.By });
                    break;
                case SpeechInterrupted s when s.Participant == name:
                    items.Add(new InboxItem(e.Seq, "speech-interrupted", e.At) { SpeechId = s.SpeechId, Text = s.HeardText, Unheard = Unheard(s) });
                    break;
                case SpeechWithdrawn w when w.Participant == name && w.Reason == WithdrawReason.PlaybackFailed:
                    items.Add(new InboxItem(e.Seq, "speech-failed", e.At) { SpeechId = w.SpeechId, Text = _speeches.GetValueOrDefault(w.SpeechId)?.Text });
                    break;
                case SpeechWithdrawn w when w.Participant == name && w.Reason is WithdrawReason.Interrupted or WithdrawReason.UserSpoke:
                    items.Add(new InboxItem(e.Seq, "speech-withdrawn", e.At) { SpeechId = w.SpeechId, Text = _speeches.GetValueOrDefault(w.SpeechId)?.Text, Reason = w.Reason == WithdrawReason.Interrupted ? "interrupted" : "user-spoke" });
                    break;
            }
        }
        var next = events.Count > 0 ? events[^1].Seq : after;
        return new InboxBatch(items, next, timedOut, ContextFor(name));
    }

    public void Leave(string name) => Run(() => _room.Leave(name));

    /// <summary>Changes a participant's voice. Speech already playing keeps the old one.</summary>
    /// <param name="available">The voices the speaking engine has, or null when not known yet.</param>
    public ParticipantView ChangeVoice(string name, string voice, IReadOnlyCollection<string>? available) => Run(() =>
    {
        _room.Touch(name, _clock.Now);
        _room.ChangeVoice(name, voice, available);
        var p = _room.Find(name)!;
        return new ParticipantView(p.Name, p.Voice, p.LastSeen, _openWaits.ContainsKey(p.Name));
    });

    /// <param name="by">Who asked: a participant name, or null for the user at the CLI.</param>
    public void SetListening(bool on, string? by) => Run(() =>
    {
        var who = by is null ? "cli" : $"cli:{_room.Touch(by, _clock.Now).Name}";
        if (on) _room.ResumeListening(who); else _room.PauseListening(who);
    });

    public void SetMode(ListeningMode mode, string? wakeWord) => Run(() => _room.SetMode(mode, wakeWord));

    public SpeechView PostSpeech(string @as, string text, int? replyTo) => Run(() =>
    {
        var p = _room.Touch(@as, _clock.Now);
        var speech = Speech.Queue($"s{_speechCounter + 1}", p.Name, text, replyTo, _room, _rules);
        var asHand = _room.RaisesHand(p.Name, replyTo); // throws hand-already-up before the speech is kept
        _speechCounter++;
        _speeches[speech.Id] = speech;
        _room.RequestFloor(speech.Id, p.Name, asHand);
        return View(speech);
    });

    /// <summary>
    /// Changes what a waiting speech will say, keeping its place in line (and its raised hand). Too late once
    /// it has been granted the floor, because synthesis has started.
    /// </summary>
    public SpeechView ReviseSpeech(string @as, string speechId, string text) => Run(() =>
    {
        var p = _room.Touch(@as, _clock.Now);
        var speech = RequireSpeech(speechId);
        if (_room.IsGranted(speechId) && speech.State == SpeechState.Queued)
            throw new DomainViolation("speech-starting", $"Speech {speechId} is about to play and can no longer be changed.");
        speech.Revise(p.Name, text, _rules);
        return View(speech);
    });

    // ================= taking turns

    /// <param name="by">Who switched: "voice", "cli", or a participant.</param>
    public TurnsView SetTurnMode(TurnMode mode, string by) => Run(() =>
    {
        _room.SetTurnMode(mode, by);
        return TurnsNow();
    });

    /// <summary>Calls on a raised hand: the named participant's, or the first one up.</summary>
    public SpeechView CallOn(string? participant, string by) => Run(() => View(_speeches[_room.CallOn(participant, by).SpeechId]));

    public TurnsView Turns()
    {
        lock (_gate) return TurnsNow();
    }

    private TurnsView TurnsNow() =>
        new(_room.TurnMode, _room.Hands.Select(h => new HandView(h.SpeechId, h.Participant, _speeches[h.SpeechId].Text)).ToList());

    public void WithdrawSpeech(string @as, string speechId) => Run(() =>
    {
        var p = _room.Touch(@as, _clock.Now);
        var speech = RequireSpeech(speechId);
        var wasGranted = _room.FloorHolder?.SpeechId == speechId;
        speech.Withdraw(p.Name, WithdrawReason.Withdrawn);
        _room.ReleaseFloor(speechId, _clock.Now);
        if (wasGranted) _effects.Add(() => _playback.Stop(speechId));
    });

    // ================= queries

    public SpeechView GetSpeech(string speechId)
    {
        lock (_gate) return View(RequireSpeech(speechId));
    }

    public IReadOnlyList<SpeechView> ListSpeech(string? participant = null)
    {
        lock (_gate)
            return _speeches.Values
                .Where(s => participant is null || s.Participant == _room.CanonicalName(participant))
                .Select(View).ToList();
    }

    public RoomStatus Status()
    {
        lock (_gate)
            return new RoomStatus(
                _room.Participants.Select(p => new ParticipantView(p.Name, p.Voice, p.LastSeen, _openWaits.ContainsKey(p.Name))).ToList(),
                _room.Listening, _room.Mode, _room.WakeWord, _room.Focus, _room.UserSpeaking,
                _room.FloorHolder, _room.FloorQueue.ToList(), _room.UtteranceCount, _room.TurnMode, _room.Hands.ToList());
    }

    /// <summary>Utterances after <paramref name="after"/> (an utterance id), without waiting.</summary>
    public IReadOnlyList<UtteranceView> ListUtterances(string @as, int after, bool forYouOnly = false)
    {
        var name = Run(() => _room.Touch(@as, _clock.Now).Name);
        return Utterances(name, after, forYouOnly);
    }

    /// <summary>
    /// Blocks until at least one utterance after <paramref name="after"/> arrives, or the timeout passes.
    /// While the wait is open the participant counts as present and never times out.
    /// </summary>
    public async Task<UtteranceBatch> WaitForUtterancesAsync(string @as, int after, bool forYouOnly, TimeSpan timeout, CancellationToken ct = default)
    {
        var name = Run(() => _room.Touch(@as, _clock.Now).Name);
        lock (_gate) _openWaits[name] = _openWaits.GetValueOrDefault(name) + 1;
        try
        {
            var found = await WaitAsync(() => Utterances(name, after, forYouOnly) is { Count: > 0 } u ? u : null, timeout, ct);
            return new UtteranceBatch(found ?? [], TimedOut: found is null);
        }
        finally
        {
            lock (_gate)
            {
                if (--_openWaits[name] == 0) _openWaits.Remove(name);
                if (_room.Find(name) is not null) _room.Touch(name, _clock.Now);
            }
        }
    }

    /// <summary>Blocks until the speech is finished, interrupted or withdrawn. Returns null on timeout.</summary>
    public Task<SpeechView?> WaitForSpeechAsync(string speechId, TimeSpan timeout, CancellationToken ct = default)
    {
        GetSpeech(speechId);
        return WaitAsync(() => { lock (_gate) { var s = _speeches[speechId]; return s.IsDone ? View(s) : null; } }, timeout, ct);
    }

    // ================= audio pipeline (capture side)

    /// <summary>
    /// You started speaking. You count as speaking from here (the floor stays shut), and whoever is playing is stopped
    /// (barge-in). A <paramref name="provisional"/> onset is a sound that may still turn out to be noise: playback is
    /// only ducked, and is stopped by <see cref="SpeechConfirmed"/> or brought back by the empty <see cref="Utterance"/>
    /// that drops the onset. Nothing is interrupted, and so nothing reaches an inbox, until then.
    /// </summary>
    /// <param name="seq">The capture side's number for this onset, carried again by its transcript. Null when typed.</param>
    /// <param name="provisional">Duck rather than stop until the onset is confirmed or dropped. Needs a <paramref name="seq"/>.</param>
    public void SpeechOnset(int? seq = null, bool provisional = false) => Run(() =>
    {
        // Read by the barge-in policy when the events commit, at the end of this command; Run clears it after.
        _onsetPending = provisional ? seq : null;
        _room.BeginUserTurn(_clock.Now, seq);
    });

    /// <summary>
    /// The provisional onset <paramref name="seq"/> lasted long enough to be speech: stop whoever is playing, as a
    /// barge-in at the onset would have. Ignored for any other onset.
    /// </summary>
    public void SpeechConfirmed(int seq) => Run(() =>
    {
        if (_provisional != seq) return;
        _provisional = null;
        BargeIn();
        Unduck();
    });

    /// <summary>A finished transcript (empty when the turn was abandoned or held no words).</summary>
    /// <param name="seq">
    /// The number its onset carried. With one (the mic), the floor waits for <see cref="ReleaseUserFloor"/>; without one
    /// (typed), it opens the room's user gap later. An empty transcript for a provisional onset that was never confirmed
    /// is a noise: ducked playback comes back to full level and the agent carries on.
    /// </param>
    public void Utterance(string transcript, int? seq = null) => Run(() =>
    {
        if (seq is not null && seq == _provisional)
        {
            _provisional = null;
            if (!string.IsNullOrWhiteSpace(transcript)) BargeIn();
            Unduck();
        }
        _room.RecordUtterance(transcript, _clock.Now, seq);
    });

    /// <summary>
    /// The capture side decided an agent may have the floor after every mic utterance up to <paramref name="through"/>
    /// (Smart Turn heard you finish, or the silence reached the cap or the fixed gap). Grants it at once if a speech is
    /// waiting and you are not speaking.
    /// </summary>
    public void ReleaseUserFloor(int through) => Run(() =>
    {
        _room.ReleaseUserFloor(through, _clock.Now);
        _room.TryGrantFloor(_clock.Now);
    });

    // ================= audio pipeline (render side)

    public void PlaybackStarted(string speechId) => Run(() =>
    {
        if (!_speeches.TryGetValue(speechId, out var speech)) return;
        if (speech.State != SpeechState.Queued || _room.FloorHolder?.SpeechId != speechId) return;
        speech.Start(_grantedVoices.GetValueOrDefault(speechId) ?? VoiceOf(speech.Participant));
        // Counts even for a goodbye from an agent that already left: the user heard an agent speak, so what they say next is a new thought.
        _room.AgentStartedSpeaking();
    });

    public void SentencePlayed(string speechId, int index) => Run(() =>
    {
        if (_speeches.TryGetValue(speechId, out var speech)) speech.SentencePlayed(index);
    });

    /// <summary>The render side played the last sample of the speech.</summary>
    public void PlaybackDrained(string speechId) => Run(() =>
    {
        if (_announcing == speechId) _announcing = null;
        if (!_speeches.TryGetValue(speechId, out var speech) || speech.State != SpeechState.Playing) return;
        speech.Finish();
        _room.ReleaseFloor(speechId, _clock.Now);
    });

    /// <summary>
    /// Text to speech or the device failed. A speech that never started is withdrawn; one that was playing
    /// counts as interrupted, so the agent learns how much was heard. Either way the floor is released.
    /// </summary>
    public void PlaybackFailed(string speechId) => Run(() =>
    {
        if (_announcing == speechId) _announcing = null;
        if (!_speeches.TryGetValue(speechId, out var speech)) return;
        if (speech.State == SpeechState.Queued) speech.Withdraw(speech.Participant, WithdrawReason.PlaybackFailed);
        else if (speech.State == SpeechState.Playing) speech.Interrupt();
        else return;
        _room.ReleaseFloor(speechId, _clock.Now);
    });

    /// <summary>
    /// Clock-driven policies: idle timeout, granting the floor once the gap after you has passed, and noticing that
    /// the room has been empty long enough to shut down (<see cref="ShouldShutDown"/>).
    /// </summary>
    public void Tick() => Run(() =>
    {
        _room.ExpireIdle(_clock.Now, name => _openWaits.ContainsKey(name));
        _room.TryGrantFloor(_clock.Now);
        // The room gave up on an onset the capture side never closed: do not leave playback ducked for good.
        if (_provisional is not null && !_room.UserSpeaking)
        {
            _provisional = null;
            Unduck();
        }
        CheckEmpty();
    });

    /// <summary>
    /// The grace period starts once the room is empty and quiet: nobody in it, no speech holding or waiting for the
    /// floor, and no room announcement playing. Anyone joining, or anything still playing, starts it over.
    /// </summary>
    private void CheckEmpty()
    {
        var quiet = _room.FloorHolder is null && _room.FloorQueue.Count == 0 && _announcing is null;
        if (_shutdownWhenEmpty is not { } grace || !_everOccupied || _room.Participants.Count > 0 || !quiet)
        {
            _emptyAndQuietSince = null;
            return;
        }
        _emptyAndQuietSince ??= _clock.Now;
        if (_clock.Now - _emptyAndQuietSince >= grace) ShouldShutDown = true;
    }

    // ================= policies

    private void React(DomainEvent e)
    {
        switch (e)
        {
            case UserStartedSpeaking:
                if (_onsetPending is { } provisional) Duck(provisional);
                else BargeIn();
                break;
            case UserSpoke:
                WithdrawStaleSpeech();
                break;
            case ParticipantJoined:
                _everOccupied = true;
                break;
            case ParticipantLeft left:
                foreach (var s in _speeches.Values.Where(s => s.Participant == left.Name && s.State == SpeechState.Queued).ToList())
                {
                    var wasGranted = _room.FloorHolder?.SpeechId == s.Id;
                    // An agent that says goodbye and leaves straight away still gets to say it, if it already has the floor.
                    if (wasGranted && left.Reason == LeaveReason.Left) continue;
                    s.Withdraw(left.Name, WithdrawReason.ParticipantLeft);
                    _room.ReleaseFloor(s.Id, _clock.Now);
                    if (wasGranted) _effects.Add(() => _playback.Stop(s.Id));
                }
                break;
            case ListeningPaused:
                _effects.Add(() => _playback.PlayEarcon(Earcon.ListeningPaused));
                break;
            case ListeningResumed:
                _effects.Add(() => _playback.PlayEarcon(Earcon.ListeningResumed));
                break;
            case FloorGranted granted:
                var speech = _speeches[granted.SpeechId];
                var request = new PlaybackRequest(speech.Id, VoiceOf(speech.Participant), speech.Sentences);
                _grantedVoices[speech.Id] = request.Voice;
                _effects.Add(() => _playback.Play(request));
                break;
            case HandRaised:
                _effects.Add(() => _playback.PlayEarcon(Earcon.HandRaised));
                break;
            case HandsAsked:
                Announce(HandsSentence());
                break;
            case TurnModeChanged changed:
                Announce(changed.Mode == TurnMode.HandsUp ? "Hands up." : _room.FloorQueue.Count > 0 ? "Open floor. Raised hands go in order." : "Open floor.");
                _room.TryGrantFloor(_clock.Now);
                break;
            case PlaybackFinished or SpeechInterrupted or SpeechWithdrawn:
                // The speech is over (played out, cut off, failed, or withdrawn), so the voice it was granted with is
                // no longer needed. Not pruned on leave: a goodbye that holds the floor still plays in this voice.
                _grantedVoices.Remove(SpeechIdOf(e));
                _room.TryGrantFloor(_clock.Now);
                break;
            case SpeechQueued or HandCalledOn:
                _room.TryGrantFloor(_clock.Now);
                break;
        }
    }

    /// <summary>The room's spoken answer to "who has their hand up?".</summary>
    private string HandsSentence()
    {
        var names = _room.Hands.Select(h => h.Participant).ToList();
        return names.Count switch
        {
            0 => _room.TurnMode == TurnMode.HandsUp ? "No hands are up." : "No hands are up. The floor is open.",
            1 => $"{names[0]} has a hand up.",
            _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} have hands up. {names[0]} was first.",
        };
    }

    /// <summary>
    /// The room speaking for itself, in a voice no agent is using. It does not take the floor; the render side
    /// plays it in turn and the room ignores its progress reports, since no speech has its id.
    /// </summary>
    private void Announce(string text)
    {
        var id = $"room{++_announcementCounter}";
        _announcing = id;
        var voice = _room.Settings.Voices.FirstOrDefault(v => _room.Participants.All(p => p.Voice != v)) ?? _room.Settings.Voices.LastOrDefault() ?? "default";
        var request = new PlaybackRequest(id, voice, SpokenText.Sentences(text));
        _effects.Add(() => _playback.Play(request));
    }

    /// <summary>
    /// You may have started speaking, but the sound is still too short to tell from noise: lower whatever is playing
    /// (or about to) and wait for <see cref="SpeechConfirmed"/> or the onset being dropped. The speech keeps the floor
    /// and keeps playing underneath, so nothing is interrupted that might have to be undone.
    /// </summary>
    private void Duck(int seq)
    {
        _provisional = seq;
        if (_ducked || (_room.FloorHolder is null && _announcing is null)) return;
        _ducked = true;
        _effects.Add(() => _playback.Duck(true));
    }

    /// <summary>Brings ducked playback back to full level. Runs after any stop added before it.</summary>
    private void Unduck()
    {
        if (!_ducked) return;
        _ducked = false;
        _effects.Add(() => _playback.Duck(false));
    }

    /// <summary>
    /// You started speaking: stop whoever holds the floor at once. A speech that had not started yet is
    /// withdrawn rather than put back, so the agent decides whether it still wants to say it.
    /// </summary>
    private void BargeIn()
    {
        if (_announcing is { } announcement)
        {
            _announcing = null;
            _effects.Add(() => _playback.Stop(announcement));
        }
        if (_room.FloorHolder is not { } holder) return;
        var speech = _speeches[holder.SpeechId];
        if (speech.State == SpeechState.Playing) speech.Interrupt();
        else speech.Withdraw(speech.Participant, WithdrawReason.Interrupted);
        _room.ReleaseFloor(holder.SpeechId, _clock.Now);
        _effects.Add(() => _playback.Stop(holder.SpeechId));
    }

    /// <summary>
    /// You said something new: every speech still waiting was written before it, so withdraw them all and let
    /// each agent decide whether to say it again. Noise and coughs (no utterance) leave the queue alone.
    /// Raised hands stay up: the agent sees the utterance in its inbox and keeps its hand current instead.
    /// </summary>
    private void WithdrawStaleSpeech()
    {
        foreach (var s in _speeches.Values.Where(s => s.State == SpeechState.Queued && !_room.IsHand(s.Id)).ToList())
        {
            s.Withdraw(s.Participant, WithdrawReason.UserSpoke);
            _room.ReleaseFloor(s.Id, _clock.Now);
        }
    }

    // ================= plumbing

    private void Run(Action command) => Run(() => { command(); return 0; });

    private T Run<T>(Func<T> command)
    {
        List<Action> effects;
        T result;
        lock (_gate)
        {
            _effects = [];
            try { result = command(); }
            finally
            {
                try { Commit(); }
                finally { _onsetPending = null; }
            }
            effects = _effects;
        }
        foreach (var effect in effects) effect();
        return result;
    }

    /// <summary>Appends pending events in order and runs policies until nothing new happens.</summary>
    private void Commit()
    {
        while (true)
        {
            var pending = _room.TakeEvents()
                .Concat(_speeches.Values.Where(s => s.PendingEvents.Count > 0).SelectMany(s => s.TakeEvents()))
                .Concat(_handoffs.Values.Where(h => h.PendingEvents.Count > 0).SelectMany(h => h.TakeEvents()))
                .ToList();
            if (pending.Count == 0) return;
            foreach (var e in pending)
            {
                _log.Append(e, _clock.Now);
                React(e);
            }
        }
    }

    private IReadOnlyList<UtteranceView> Utterances(string name, int after, bool forYouOnly) =>
        _log.After(0, int.MaxValue)
            .Where(s => s.Event is UserSpoke u && u.UtteranceId > after)
            .Select(s => (Stored: s, Spoke: (UserSpoke)s.Event))
            .Select(x => new UtteranceView(x.Spoke.UtteranceId, x.Spoke.Text, x.Spoke.AddressedTo, x.Spoke.Focus, IsForYou(x.Spoke, name), x.Stored.At, x.Spoke.Continues))
            .Where(u => !forYouOnly || u.ForYou)
            .ToList();

    private static bool IsForYou(UserSpoke u, string name) =>
        u.AddressedTo == name || u.AddressedTo == AddressResolver.Everyone || (u.AddressedTo is null && u.Focus == name);

    private async Task<T?> WaitAsync<T>(Func<T?> probe, TimeSpan timeout, CancellationToken ct) where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var changed = _log.Changed;
            if (probe() is { } found) return found;
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return null;
            await Task.WhenAny(changed, Task.Delay(remaining, ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    private Speech RequireSpeech(string id) =>
        _speeches.TryGetValue(id, out var s) ? s : throw new NotFoundException("speech-unknown", $"There is no speech {id}.");

    private static string SpeechIdOf(DomainEvent e) => e switch
    {
        PlaybackFinished f => f.SpeechId,
        SpeechInterrupted i => i.SpeechId,
        SpeechWithdrawn w => w.SpeechId,
        _ => throw new ArgumentException($"{e.GetType().Name} does not end a speech.", nameof(e)),
    };

    private string VoiceOf(string participant) => _room.Find(participant)?.Voice ?? _room.Settings.Voices.FirstOrDefault() ?? "default";

    private Handoff RequireHandoff(string id) =>
        _handoffs.TryGetValue(id, out var h) ? h : throw new NotFoundException("handoff-unknown", $"There is no handoff {id}.");

    private static HandoffView View(Handoff h) => new(h.Id, h.From, h.Text, h.UtteranceId, h.Status, h.Notes.ToList());

    private SpeechView View(Speech s) => new(s.Id, s.Participant, s.Text, s.State, s.ReplyTo, s.HeardThrough, s.HeardText, _room.IsHand(s.Id));
}
