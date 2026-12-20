using System.Text.Json;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli.Tui;

/// <summary>What an agent is doing, as the room sees it.</summary>
public enum AgentActivity { Idle, HandUp, Waiting, UpNext, Talking }

/// <summary>What kind of line the transcript shows, which decides how it looks.</summary>
public enum LogKind { Said, Note, CutOff, Handoff, Paused, Resumed, Turns }

/// <summary>
/// The room as the TUI shows it, built from the host's event log plus a periodic status snapshot.
/// Pure: no terminal or network access, so it can be driven by tests and by the demo.
/// </summary>
public sealed class RoomScreen
{
    public sealed class Agent(string name, string voice)
    {
        public string Name { get; } = name;
        public string Voice { get; set; } = voice;

        /// <summary>The agent has an inbox or utterance wait open, so it hears you right away.</summary>
        public bool Listening { get; set; }

        /// <summary>Speeches posted and not yet played, oldest first.</summary>
        public List<string> Pending { get; } = [];
        public string? UpNext { get; set; }
        /// <summary>The speech id of this agent's raised hand, if it is up.</summary>
        public string? Hand { get; set; }
        public DateTimeOffset? HandSince { get; set; }
        public string? Talking { get; set; }
        public DateTimeOffset? TalkingSince { get; set; }

        public AgentActivity Activity =>
            Talking is not null ? AgentActivity.Talking
            : UpNext is not null ? AgentActivity.UpNext
            : Pending.Any(id => id != Hand) ? AgentActivity.Waiting
            : Hand is not null ? AgentActivity.HandUp
            : AgentActivity.Idle;
    }

    private sealed record Speech(string Id, string Participant, string Text, DateTimeOffset QueuedAt);

    /// <param name="Utterance">The utterance id, for what you said, so a continuation can replace the part it continues.</param>
    /// <param name="To">Who you addressed, for what you said.</param>
    public sealed record LogEntry(DateTimeOffset At, string Who, string Text, LogKind Kind = LogKind.Said, int? Utterance = null, string? To = null);

    private const int MaxLog = 200;
    private readonly List<Agent> _agents = [];
    private readonly Dictionary<string, Speech> _speeches = new();
    private readonly List<LogEntry> _log = [];
    private readonly Dictionary<string, int> _colors = new(StringComparer.OrdinalIgnoreCase);

    public long Cursor { get; private set; }
    public IReadOnlyList<Agent> Agents => _agents;
    public IReadOnlyList<LogEntry> Log => _log;
    public bool Listening { get; private set; } = true;
    public string Mode { get; private set; } = "always";
    public string Turns { get; private set; } = "open";
    private readonly List<string> _hands = [];

    /// <summary>Who has a hand up, first up first. Number keys call on them in this order.</summary>
    public IReadOnlyList<string> HandOrder => _hands.Select(id => _speeches.GetValueOrDefault(id)?.Participant ?? _agents.FirstOrDefault(a => a.Hand == id)?.Name).OfType<string>().ToList();
    public string? WakeWord { get; private set; }
    public bool UserSpeaking { get; private set; }
    public DateTimeOffset? UserSpeakingSince { get; private set; }
    public int? Volume { get; set; }
    public string? Version { get; private set; }

    /// <summary>Where the host's speech to text runs, once it has loaded and when it is local.</summary>
    public SttBackendStatus? Hearing { get; private set; }

    /// <summary>The audio side's state from the host: starting, ready, off or failed.</summary>
    public string? Audio { get; private set; }

    /// <summary>This machine's room is shared on the network under this name and port.</summary>
    public (string Name, int Port)? Shared { get; private set; }

    /// <summary>A room on another machine, as the user named it; null for this machine's own host.</summary>
    public string? Remote { get; set; }

    /// <summary>Set while the host cannot be reached; shown instead of the room.</summary>
    public string? Disconnected { get; set; }

    /// <summary>The time zone clocks are shown in. Tests fix it.</summary>
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    /// <summary>Forgets everything, for a fresh replay after the host restarted.</summary>
    public void Clear()
    {
        _agents.Clear();
        _speeches.Clear();
        _log.Clear();
        _hands.Clear();
        Cursor = 0;
        UserSpeaking = false;
        UserSpeakingSince = null;
    }

    public Agent? Find(string name) => _agents.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Applies one event from <c>GET /api/events</c>.</summary>
    public void Apply(long seq, DateTimeOffset at, string type, JsonElement data)
    {
        if (seq <= Cursor) return;
        Cursor = seq;
        string? S(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        switch (type)
        {
            case "ParticipantJoined":
            {
                var name = S("name")!;
                if (Find(name) is { } existing) existing.Voice = S("voice") ?? existing.Voice;
                else Join(name, S("voice") ?? "");
                Add(at, name, "joined the room", LogKind.Note);
                break;
            }
            case "ParticipantLeft":
            {
                var name = S("name")!;
                _agents.RemoveAll(a => a.Name == name);
                Add(at, name, S("reason") == "timed-out" ? "dropped out (stopped checking in)" : "left the room", LogKind.Note);
                break;
            }
            case "VoiceChanged":
                if (Find(S("name")!) is { } changed) changed.Voice = S("voice") ?? changed.Voice;
                Add(at, S("name")!, $"now speaks as {S("voice")}", LogKind.Note);
                break;
            case "ListeningPaused":
                Listening = false;
                Add(at, "room", "stopped listening", LogKind.Paused);
                break;
            case "ListeningResumed":
                Listening = true;
                Add(at, "room", "listening again", LogKind.Resumed);
                break;
            case "ListeningModeChanged":
                Mode = S("mode") ?? Mode;
                WakeWord = S("wakeWord");
                break;
            case "UserStartedSpeaking":
                UserSpeaking = true;
                UserSpeakingSince = at;
                break;
            case "UserSpoke":
            {
                UserSpeaking = false;
                UserSpeakingSince = null;
                int? I(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
                // A continuation carries the whole thought: it replaces the line for the part it continues.
                if (I("continues") is { } earlier) _log.RemoveAll(e => e.Utterance == earlier);
                Add(at, "you", S("text") ?? "", LogKind.Said, I("utteranceId"), S("addressedTo"));
                break;
            }
            case "UtteranceDiscarded":
                UserSpeaking = false;
                break;
            case "SpeechQueued":
            {
                var speech = new Speech(S("speechId")!, S("participant")!, S("text") ?? "", at);
                _speeches[speech.Id] = speech;
                Find(speech.Participant)?.Pending.Add(speech.Id);
                break;
            }
            case "FloorGranted":
                if (Find(S("participant")!) is { } next) next.UpNext = S("speechId");
                break;
            case "PlaybackStarted":
                if (Find(S("participant")!) is { } talker)
                {
                    var id = S("speechId")!;
                    talker.Talking = id;
                    talker.TalkingSince = at;
                    talker.Pending.Remove(id);
                    if (talker.UpNext == id) talker.UpNext = null;
                }
                break;
            case "PlaybackFinished":
            {
                var id = S("speechId")!;
                Add(at, S("participant")!, TextOf(id));
                Done(S("participant")!, id);
                break;
            }
            case "SpeechInterrupted":
            {
                var heard = S("heardText");
                Add(at, S("participant")!, string.IsNullOrWhiteSpace(heard) ? "" : heard, LogKind.CutOff);
                Done(S("participant")!, S("speechId")!);
                break;
            }
            case "SpeechWithdrawn":
            {
                var id = S("speechId")!;
                var why = S("reason") switch
                {
                    "interrupted" => "dropped it, you started talking",
                    "user-spoke" => "dropped it, you said something new",
                    "playback-failed" => "could not be played",
                    "participant-left" => null,
                    _ => "took it back",
                };
                if (why is not null) Add(at, S("participant")!, $"{why}: {Preview(TextOf(id), 60)}", LogKind.Note);
                Done(S("participant")!, id);
                break;
            }
            case "TurnModeChanged":
                Turns = S("mode") ?? Turns;
                Add(at, "room", Turns == "hands-up" ? "hands up: agents raise a hand and wait to be called on" : "open floor", LogKind.Turns);
                if (Turns == "open")
                    foreach (var id in _hands.ToList()) LowerHand(id); // they join the line in order
                break;
            case "HandRaised":
                if (Find(S("participant")!) is { } raiser)
                {
                    raiser.Hand = S("speechId");
                    raiser.HandSince = at;
                    _hands.Add(raiser.Hand!);
                }
                Add(at, S("participant")!, "raised a hand", LogKind.Note);
                break;
            case "HandCalledOn":
                LowerHand(S("speechId")!);
                Add(at, S("by") == "voice" ? "you" : "room", $"called on {S("participant")}", LogKind.Turns);
                break;
            case "SpeechRevised":
                if (_speeches.TryGetValue(S("speechId")!, out var revised)) _speeches[revised.Id] = revised with { Text = S("text") ?? revised.Text };
                break;
            case "HandsAsked":
                Add(at, "you", "who has a hand up?");
                break;
            case "HandoffPosted":
                Add(at, S("from")!, $"handed off: {S("text")}", LogKind.Handoff);
                break;
            case "HandoffUpdated":
            {
                var note = S("note");
                Add(at, S("by") ?? "worker", $"{S("handoffId")} {S("status")}{(note is null ? "" : $": {note}")}", LogKind.Handoff);
                break;
            }
        }
    }

    /// <summary>Reconciles with <c>GET /api/host</c>: who is present and listening, and the room's switches.</summary>
    public void Sync(JsonElement host)
    {
        Version = host.TryGetProperty("version", out var v) ? v.GetString() : Version;
        if (host.TryGetProperty("audio", out var audio) && audio.TryGetProperty("state", out var state))
        {
            Audio = state.GetString();
            Hearing = audio.TryGetProperty("sttBackend", out var backend) ? backend.Deserialize(Json.Options.Info<SttBackendStatus>()) : null;
        }
        if (host.TryGetProperty("network", out var network) && network.TryGetProperty("enabled", out var enabled))
            Shared = enabled.GetBoolean() ? (network.GetProperty("name").GetString() ?? "", network.GetProperty("port").GetInt32()) : null;
        if (!host.TryGetProperty("room", out var room)) return;
        if (room.TryGetProperty("listening", out var listening)) Listening = listening.GetBoolean();
        if (room.TryGetProperty("mode", out var mode)) Mode = mode.GetString() ?? Mode;
        if (room.TryGetProperty("wakeWord", out var wake)) WakeWord = wake.ValueKind == JsonValueKind.String ? wake.GetString() : null;
        if (room.TryGetProperty("turns", out var turns)) Turns = turns.GetString() ?? Turns;
        if (room.TryGetProperty("hands", out var hands))
        {
            // The host's order is the truth; events only fill in the text and timing.
            var slots = hands.EnumerateArray().Select(h => (Id: h.GetProperty("speechId").GetString()!, Who: h.GetProperty("participant").GetString()!)).ToList();
            foreach (var gone in _hands.Except(slots.Select(s => s.Id)).ToList()) LowerHand(gone);
            _hands.Clear();
            _hands.AddRange(slots.Select(s => s.Id));
            foreach (var (id, who) in slots)
                if (Find(who) is { } agent && agent.Hand != id) { agent.Hand = id; agent.HandSince ??= DateTimeOffset.Now; }
        }
        if (room.TryGetProperty("userSpeaking", out var speaking))
        {
            var now = speaking.GetBoolean();
            if (!now) UserSpeakingSince = null;
            else if (!UserSpeaking) UserSpeakingSince ??= DateTimeOffset.Now;
            UserSpeaking = now;
        }
        if (!room.TryGetProperty("participants", out var participants)) return;

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in participants.EnumerateArray())
        {
            var name = p.GetProperty("name").GetString()!;
            present.Add(name);
            var agent = Find(name) ?? Join(name, "");
            agent.Voice = p.GetProperty("voice").GetString() ?? agent.Voice;
            agent.Listening = p.TryGetProperty("waiting", out var w) && w.GetBoolean();
        }
        _agents.RemoveAll(a => !present.Contains(a.Name));
    }

    private Agent Join(string name, string voice)
    {
        var agent = new Agent(name, voice);
        _agents.Add(agent);
        if (!_colors.ContainsKey(name))
        {
            // The first color nobody here is using, so a newcomer never looks like someone already talking.
            var taken = _agents.Where(a => _colors.ContainsKey(a.Name)).Select(a => _colors[a.Name]).ToHashSet();
            var slot = Enumerable.Range(0, Theme.Agents.Count).FirstOrDefault(i => !taken.Contains(i), _colors.Count);
            _colors[name] = slot;
        }
        return agent;
    }

    private void Done(string participant, string speechId)
    {
        if (Find(participant) is { } agent)
        {
            agent.Pending.Remove(speechId);
            if (agent.UpNext == speechId) agent.UpNext = null;
            if (agent.Talking == speechId) { agent.Talking = null; agent.TalkingSince = null; }
        }
        LowerHand(speechId);
        _speeches.Remove(speechId);
    }

    private void LowerHand(string speechId)
    {
        _hands.Remove(speechId);
        foreach (var a in _agents.Where(a => a.Hand == speechId)) { a.Hand = null; a.HandSince = null; }
    }

    private string TextOf(string speechId) => _speeches.TryGetValue(speechId, out var s) ? s.Text : "";

    private void Add(DateTimeOffset at, string who, string text, LogKind kind = LogKind.Said, int? utterance = null, string? to = null)
    {
        _log.Add(new LogEntry(at, who, text, kind, utterance, to));
        if (_log.Count > MaxLog) _log.RemoveRange(0, _log.Count - MaxLog);
    }

    private static string Preview(string text, int max) => text.Length <= max ? text : text[..(max - 3)].TrimEnd() + "...";

    private static string Seconds(DateTimeOffset since, DateTimeOffset now)
    {
        var s = Math.Max(0, (int)(now - since).TotalSeconds);
        return s < 60 ? $"{s}s" : $"{s / 60}m{s % 60:00}s";
    }

    /// <summary>An agent's color: given when they first joined, kept while they are here and in the transcript after.</summary>
    public Style ColorOf(string name) =>
        name.Equals("you", StringComparison.OrdinalIgnoreCase) ? Theme.You
        : _colors.TryGetValue(name, out var slot) ? Theme.Agent(slot)
        : Theme.Room;

    private string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Zone).ToString("HH:mm:ss");

    // ---- rendering ----

    // The meters move about seven times a second; the frame comes from the clock, so a fixed clock draws a fixed frame.
    private static long FrameOf(DateTimeOffset now) => now.ToUnixTimeMilliseconds() / 140;

    /// <summary>
    /// Renders the screen as exactly <paramref name="height"/> rows of at most <paramref name="width"/> columns.
    /// Animations come from <paramref name="now"/>, so the view moves between the host's updates without asking it anything.
    /// </summary>
    public List<Line> Render(DateTimeOffset now, int width, int height, Glyphs? glyphs = null)
    {
        var g = glyphs ?? Glyphs.Unicode;
        width = Math.Max(20, width);
        height = Math.Max(4, height);
        var rows = new List<Line> { Header(now, width, g), Connection(width, g) };
        // Why it is slow, and where the fix is: gone as soon as the CPU is chosen or the GPU is in use.
        // An error in parentheses is left to host get, so the line fits.
        if (Disconnected is null && Hearing is { Unexpected: true, Detail: { } reason })
            rows.Add(new Line(new Seg($"       {g.Warn} ", Theme.Warn), new Seg(reason.Split(" (")[0].TrimEnd('.') + ".", Theme.Warn), new Seg(" What to do: ", Theme.Muted), new Seg("bspeak host get", Theme.Command)));
        rows.Add(new());

        if (Disconnected is { } why)
        {
            var wait = new Line(new Seg("  "), new Seg(Mark.Meter(7, FrameOf(now), 4, g), Theme.Accent), new Seg("  "));
            var lines = Wrap.Lines(why, Math.Max(10, width - 8));
            rows.Add(wait.Add(lines[0], Theme.Text));
            rows.AddRange(lines.Skip(1).Select(l => new Line(new Seg("        "), new Seg(l, Theme.Text))));
            return Finish(rows, width, height, g);
        }

        var nameWidth = Math.Max(5, _agents.Count == 0 ? 0 : _agents.Max(a => a.Name.Length)) + 2;
        const int stateWidth = 18;
        var textAt = 2 + nameWidth + stateWidth + 1;
        var showText = width - textAt >= 16;

        rows.Add(YouRow(now, nameWidth, g));
        if (_agents.Count == 0) rows.Add(new Line(new Seg("  "), new Seg("No agents yet. They appear here when they join.", Theme.Muted)));
        foreach (var agent in _agents)
        {
            var (marker, state, text) = AgentState(agent, now, g);
            var color = ColorOf(agent.Name);
            var row = new Line(new Seg(marker, color.Strong), new Seg(agent.Name.PadRight(nameWidth), agent.Activity == AgentActivity.Talking ? color.Strong : color));
            row.Add(state.PadTo(stateWidth));
            if (showText && text is not null) row.Add(" ").Add(text);
            rows.Add(row.Fit(width, g));
        }

        rows.Add(new Line());
        rows.Add(Rule("transcript", width, g));
        var room = Math.Max(0, height - rows.Count - 2);
        rows.AddRange(Transcript(width, room, g));
        return Finish(rows, width, height, g);
    }

    private List<Line> Finish(List<Line> rows, int width, int height, Glyphs g)
    {
        // A blank row keeps the keys apart from the transcript.
        if (rows.Count > height - 2) rows.RemoveRange(height - 2, rows.Count - (height - 2));
        while (rows.Count < height - 1) rows.Add(new Line());
        rows.Add(Footer(width, g));
        return rows.Select(r => r.Fit(width, g)).ToList();
    }

    private Line Header(DateTimeOffset now, int width, Glyphs g)
    {
        var live = UserSpeaking || _agents.Any(a => a.Activity == AgentActivity.Talking);
        var left = new Line(new Seg(" "), new Seg(live ? Mark.Meter(3, FrameOf(now), 4, g) : Mark.Flat(4, g), Theme.Accent), new Seg(" "), new Seg("b-speak", Theme.Bold));
        var mode = Turns == "hands-up"
            ? new Line(new Seg("hands up", Theme.Warn.Strong), new Seg(_hands.Count == 0 ? "" : $" {g.Dot} {_hands.Count} raised", Theme.Warn))
            : new Line(new Seg("open floor", Theme.Muted));
        var optional = new List<Line> { mode };
        if (Volume is { } volume) optional.Add(new Line(new Seg($"vol {volume}%", Theme.Muted)));
        optional.Add(new Line(new Seg($"{_agents.Count} {(_agents.Count == 1 ? "agent" : "agents")}", Theme.Muted)));
        var right = new Line(new Seg(Clock(now), Theme.Muted), new Seg(" "));

        // Drop the least useful items first when the terminal is narrow.
        while (optional.Count > 0 && left.Width + optional.Sum(o => o.Width + 3) + right.Width + 2 > width) optional.RemoveAt(optional.Count - 1);
        foreach (var item in optional) left.Add("   ").Add(item);
        if (left.Width + right.Width + 1 <= width) left.PadTo(width - right.Width).Add(right);
        return left;
    }

    private Line Connection(int width, Glyphs g)
    {
        var line = new Line(new Seg("       "));
        if (Remote is { } remote) line.Add("remote room ", Theme.Muted).Add(remote, Theme.Accent);
        else line.Add("this machine", Theme.Muted);
        if (Remote is null && Shared is { } shared)
            line.Add($" {g.Dot} shared as ", Theme.Muted).Add(shared.Name, Theme.Accent).Add($" on port {shared.Port}, no authentication", Theme.Warn);
        if (Audio is { } audio)
            line.Add($" {g.Dot} ", Theme.Muted).Add(audio switch
            {
                "ready" => "audio on",
                "off" => "audio off",
                "starting" => "audio starting",
                _ => $"audio {audio}",
            }, audio is "failed" ? Theme.Fail : Theme.Muted);
        if (Version is { } version) line.Add($" {g.Dot} v{version}", Theme.Muted);
        if (Hearing is { } hearing) line.Add($" {g.Dot} ", Theme.Muted).Add(hearing.OnCpu ? "hearing on the CPU" : "hearing on the GPU", hearing.Unexpected ? Theme.Warn : Theme.Muted);
        return line.Fit(width, g);
    }

    private Line YouRow(DateTimeOffset now, int nameWidth, Glyphs g)
    {
        var row = new Line(new Seg("  "), new Seg("you".PadRight(nameWidth), Theme.You));
        if (!Listening)
            return row.Add($"{g.Off} not listening", Theme.Fail.Strong).Add("  say \"start listening\" or press space", Theme.Muted);
        if (UserSpeaking)
            return row.Add(Mark.Meter(1, FrameOf(now), 5, g), Theme.Accent).Add(" speaking", Theme.You)
                .Add(UserSpeakingSince is { } since ? $" {Seconds(since, now)}" : "", Theme.Muted);
        row.Add($"{g.On} ", Theme.Accent);
        return Mode == "wake-word"
            ? row.Add("listening for ", Theme.Muted).Add($"\"{WakeWord}\"", Theme.Text)
            : row.Add("listening", Theme.Muted);
    }

    /// <summary>The marker before the name, the state cell, and the text after it.</summary>
    private (string Marker, Line State, Line? Text) AgentState(Agent agent, DateTimeOffset now, Glyphs g)
    {
        var color = ColorOf(agent.Name);
        switch (agent.Activity)
        {
            case AgentActivity.Talking:
                return ($"{g.Talking} ",
                    new Line(new Seg(Mark.Meter(Mark.SeedOf(agent.Name), FrameOf(now), 5, g), color), new Seg(" talking", color.Strong), new Seg($" {Seconds(agent.TalkingSince!.Value, now)}", Theme.Muted)),
                    new Line(new Seg(TextOf(agent.Talking!))));
            case AgentActivity.UpNext:
                return ("  ", new Line(new Seg($"{g.UpNext} up next", Theme.Warn.Strong)), new Line(new Seg(TextOf(agent.UpNext!), Theme.Muted)));
            case AgentActivity.Waiting:
            {
                var first = _speeches.GetValueOrDefault(agent.Pending[0]);
                var more = agent.Pending.Count > 1 ? $" +{agent.Pending.Count - 1}" : "";
                return ("  ", new Line(new Seg($"{g.Waiting} waiting", Theme.Warn), new Seg(first is null ? more : $" {Seconds(first.QueuedAt, now)}{more}", Theme.Muted)),
                    first is null ? null : new Line(new Seg(first.Text, Theme.Muted)));
            }
            case AgentActivity.HandUp:
            {
                var place = _hands.IndexOf(agent.Hand!) + 1;
                return ("  ", new Line(new Seg($"{g.Hand}{place} hand up", Theme.Warn.Strong), new Seg(agent.HandSince is { } hs ? $" {Seconds(hs, now)}" : "", Theme.Muted)),
                    new Line(new Seg(TextOf(agent.Hand!))));
            }
            default:
                return ("  ", new Line(new Seg(agent.Listening ? "listening" : "busy", Theme.Muted)), null);
        }
    }

    private static Line Rule(string title, int width, Glyphs g) =>
        new(new Seg("  "), new Seg(title, Theme.Muted), new Seg(" " + string.Concat(Enumerable.Repeat(g.Rule, Math.Max(0, Math.Min(width, 100) - title.Length - 5))), Theme.Muted));

    /// <summary>The newest transcript lines that fit in <paramref name="room"/> rows, long ones wrapped under their text.</summary>
    private List<Line> Transcript(int width, int room, Glyphs g)
    {
        if (room == 0) return [];
        var showTime = width >= 60;
        var recent = _log.TakeLast(room).ToList();
        string WhoText(LogEntry e) => e.To is { } to ? $"you {g.Arrow} {to}" : e.Who;
        var whoWidth = recent.Count == 0 ? 0 : Math.Min(18, recent.Max(e => WhoText(e).Length)) + 2;
        var textAt = 2 + (showTime ? 10 : 0) + whoWidth;
        var textWidth = Math.Max(10, width - textAt);

        // Whole entries only, newest at the bottom: a wrapped line is never shown without its start.
        var blocks = new List<List<Line>>();
        var used = 0;
        foreach (var entry in Enumerable.Reverse(recent))
        {
            var lines = new List<Line>();
            var who = new Line();
            if (entry.To is { } to) who.Add("you", Theme.You).Add($" {g.Arrow} ", Theme.Muted).Add(to, ColorOf(to));
            else who.Add(entry.Who.Length > whoWidth - 2 ? entry.Who[..(whoWidth - 2)] : entry.Who, entry.Who == "room" ? Theme.Room : ColorOf(entry.Who));
            var style = entry.Kind switch
            {
                LogKind.Note => Theme.Muted,
                LogKind.Paused => Theme.Fail,
                LogKind.Resumed => Theme.Ok,
                LogKind.Turns => Theme.Warn,
                _ => Theme.Text,
            };
            const string cutOff = "(cut off)";
            var full = entry.Kind != LogKind.CutOff ? entry.Text : entry.Text.Length == 0 ? "cut off before a full sentence" : $"{entry.Text} {cutOff}";
            var wrapped = Wrap.Lines(full, textWidth);
            for (var i = 0; i < wrapped.Count; i++)
            {
                var line = new Line(new Seg("  "));
                if (showTime) line.Add(i == 0 ? $"{Clock(entry.At)}  " : new string(' ', 10), Theme.Muted);
                line.Add(i == 0 ? who.PadTo(whoWidth) : new Line(new Seg(new string(' ', whoWidth))));
                var part = wrapped[i];
                // What was heard reads as speech; the cut off mark stands apart.
                var cut = entry.Kind != LogKind.CutOff ? part.Length
                    : entry.Text.Length == 0 ? 0
                    : i == wrapped.Count - 1 && part.EndsWith(cutOff) ? part.Length - cutOff.Length
                    : part.Length;
                line.Add(part[..cut], style).Add(part[cut..], Theme.Warn);
                lines.Add(line);
            }
            if (used + lines.Count > room)
            {
                if (blocks.Count == 0) blocks.Add(lines.TakeLast(room).ToList()); // one entry taller than the space: its end
                break;
            }
            used += lines.Count;
            blocks.Insert(0, lines);
        }
        return blocks.SelectMany(b => b).ToList();
    }

    private Line Footer(int width, Glyphs g)
    {
        // Short labels when the full ones would not fit.
        var full = Keys(compact: false);
        return full.Width <= width ? full : Keys(compact: true).Fit(width, g);

        Line Keys(bool compact)
        {
            var footer = new Line(new Seg("  "));
            void Key(string key, string what, string brief) => footer.Add(key, Theme.Key).Add(compact ? $" {brief}  " : $" {what}   ", Theme.Muted);
            Key("q", "quit", "quit");
            Key("space", Listening ? "stop listening" : "listen", Listening ? "mute" : "listen");
            Key("+ -", "volume", "vol");
            if (Turns == "hands-up")
            {
                Key("h", "open floor", "floor");
                if (_hands.Count > 0)
                {
                    Key(_hands.Count == 1 ? "1" : $"1-{Math.Min(9, _hands.Count)}", "call on", "call");
                    Key("n", "next", "next");
                }
            }
            else Key("h", "hands up", "hands");
            return footer;
        }
    }
}
