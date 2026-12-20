using System.Text.Json;
using System.Text.Json.Nodes;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli.Ui;

/// <summary>Draws a host's answer for a person: what came back from the host, as the screen to show.</summary>
public delegate List<Line> HostScreen(Caps caps, JsonNode body);

/// <summary>
/// What the commands a person runs show at a terminal: the host's status, rooms on the network, this build, the
/// config, devices, models, voices, the skill, and one-line confirmations for volume, listening and turns. Pure, so
/// tests and previews can draw every screen. Agents never see any of it: piped, or with --json, every command prints
/// the JSON it always did (see <see cref="ForPerson"/>).
/// </summary>
public static class Screens
{
    /// <summary>
    /// A person is at a terminal, did not ask for JSON, and ran a command that is for people (help marks them). Only
    /// then is a screen shown instead of JSON. Agent commands keep their JSON even at a terminal.
    /// </summary>
    public static bool ForPerson(Args args) =>
        UpdateCommand.ForPerson(args) && args.Positional.Count > 0 && Help.Find(args.Positional[0]) is { Who: Audience.You };

    /// <summary>Writes a screen to stdout, styled for what stdout can show.</summary>
    public static void Print(IEnumerable<Line> lines)
    {
        var caps = Term.Out;
        foreach (var line in lines) Console.WriteLine(Ansi.Render(line, caps).TrimEnd());
    }

    // ---- errors ----

    /// <summary>An error from the host (<c>{ "error": { "code", "message" } }</c>), or any other answer that is not a success.</summary>
    public static List<Line> HostError(Caps caps, JsonNode? body, string fallback = "The host refused that.") =>
        Layout.Failed(caps, Str(body?["error"], "message") ?? Str(body, "message") ?? Str(body, "title") ?? fallback);

    /// <summary>A command line b-speak could not use, and where to read how it goes.</summary>
    public static List<Line> UsageError(Caps caps, string message, string? topic)
    {
        var rows = new List<Line>();
        var lines = message.Split('\n');
        rows.AddRange(Layout.Failed(caps, lines[0]));
        foreach (var more in lines.Skip(1)) rows.AddRange(Layout.Hint(caps, more));
        rows.AddRange(Layout.Hint(caps, topic is null ? "Every command: `bspeak help`" : $"Its options and an example: `bspeak help {topic}`"));
        return rows;
    }

    // ---- the host ----

    /// <summary>No host on this machine, and <c>host get</c> did not start one.</summary>
    public static List<Line> HostNotRunning(Caps caps) =>
    [
        Layout.Off(caps, "No room is running on this machine."),
        .. Layout.Hint(caps, "It starts by itself when an agent joins. Start it now with `bspeak host post`, or share it with `bspeak host post --network`."),
    ];

    /// <summary>The host's status: since when, audio and devices, who is here, and whether the room is shared.</summary>
    /// <param name="where">The room on another machine this went to, or null for this machine.</param>
    /// <param name="now">The time now, for how long it has run.</param>
    public static List<Line> Host(Caps caps, JsonNode host, string? where, DateTimeOffset now)
    {
        var g = caps.Glyphs;
        var audio = host["audio"];
        var room = host["room"];
        var network = host["network"];
        var state = Str(audio, "state") ?? "unknown";
        var name = Str(network, "name");

        var rows = new List<Line>
        {
            new(new Seg($"{g.On} ", state == "failed" ? Theme.Warn : Theme.Ok),
                new Seg(where is null ? "Room running on this machine" : $"Room {name ?? where} at {where}", Theme.Bold)),
        };
        var card = new Card(caps);

        if (DateTimeOffset.TryParse(Str(host, "startedAt"), out var started))
            card.Row("Running", new Line(new Seg($"for {Layout.Duration(now - started)}"), new Seg($", since {started:HH:mm}", Theme.Muted)));
        var build = new Line(new Seg($"b-speak {Str(host, "version")}"));
        if (Int(host, "pid") is { } pid) build.Add($"  {g.Dot}  pid {pid}", Theme.Muted);
        card.Row("Host", build);

        switch (state)
        {
            case "ready":
                card.Row("Audio", new Line(new Seg("on", Theme.Ok)));
                break;
            case "off":
                card.Row("Audio", new Line(new Seg("off", Theme.Text), new Seg("  started with --no-audio, or audio.enabled is false", Theme.Muted)));
                break;
            case "failed":
                card.Row("Audio", new Line(new Seg("failed", Theme.Fail)));
                if (Str(audio, "error") is { } error) card.Row("", error, Theme.Text);
                card.Note("Agents' speech is printed in the host log instead. Fix it, then restart the host: `bspeak host delete`, then `bspeak host post`.");
                break;
            default:
                card.Row("Audio", new Line(new Seg("starting", Theme.Warn), new Seg($": {state}", Theme.Muted)));
                break;
        }
        if (Str(audio, "input") is { } input) card.Row("Microphone", input, Theme.Text);
        if (Str(audio, "output") is { } output) card.Row("Speakers", output, Theme.Text);
        if (state != "off")
        {
            if (Str(audio, "stt") is { } stt)
            {
                var backend = audio?["sttBackend"]?.Deserialize(Json.Options.Info<SttBackendStatus>());
                card.Row("Hears with", backend is null ? stt : $"{stt.Split(" on ")[0]}, {ModelScreen.Where(backend)}", backend is { Unexpected: true } ? Theme.Warn : Theme.Text);
                if (backend is { Unexpected: true }) card.Note($"{backend.Detail} {backend.Fix}".Trim());
            }
            if (Str(audio, "tts") is { } tts) card.Row("Speaks with", tts, Theme.Text);
        }
        if (Str(audio, "recording") is { } recording) card.Row("Recording", recording, Theme.Text);

        card.Row("Listening", ListeningValue(caps, room));
        var hands = (room?["hands"] as JsonArray)?.Count ?? 0;
        card.Row("Turns", new Line(new Seg(Str(room, "turns") == "hands-up" ? "hands up" : "open floor"))
            .Add(hands == 0 ? "" : $"  {g.Dot}  {hands} {(hands == 1 ? "hand" : "hands")} up: bspeak turns call", Theme.Muted));

        var people = Names(room?["participants"]);
        card.Row("In the room", people.Count == 0 ? new Line(new Seg("nobody yet", Theme.Muted)) : Layout.Names(people));

        rows.AddRange(card.Lines);
        rows.AddRange(Network(caps, network, remote: where is not null));

        if (host["update"] is JsonObject update && Bool(update, "available") && Str(update, "latest") is { } latest)
        {
            var more = new Card(caps);
            more.Row("Update", new Line(new Seg(latest, Theme.Accent.Strong), new Seg(" is out. ", Theme.Text), new Seg("bspeak update", Theme.Command), new Seg(" installs it.", Theme.Text)));
            rows.AddRange(more.Lines);
        }
        return rows;
    }

    /// <summary>Whether the room is shared, and if so where and how another machine joins, with the warning.</summary>
    public static List<Line> Network(Caps caps, JsonNode? network, bool remote = false)
    {
        var card = new Card(caps);
        if (!Bool(network, "enabled"))
        {
            card.Row("Network", new Line(new Seg("not shared", Theme.Text)));
            if (!remote) card.Note("Let agents on other machines join: `bspeak host patch --network on`");
            return card.Lines;
        }
        var name = Str(network, "name") ?? "";
        var port = Int(network, "port") ?? 0;
        var addresses = (network?["addresses"] as JsonArray)?.Select(a => a?.GetValue<string>()).OfType<string>().ToList() ?? [];
        card.Row("Network", new Line(new Seg("shared as ", Theme.Text), new Seg(name, Theme.Bold), new Seg($" on port {port}", Theme.Text)));
        if (addresses.Count > 0) card.Row("Addresses", string.Join(", ", addresses), Theme.Text);
        card.Row("To join", new Line(new Seg($"BSPEAK_ROOM={name}", Theme.Command), new Seg("  on the other machine", Theme.Muted)));
        if (addresses.Count > 0) card.More(new Line(new Seg("or ", Theme.Muted), new Seg($"--room {Address(addresses[0], port)}", Theme.Command), new Seg(" on any command", Theme.Muted)));
        var rows = card.Lines;
        rows.Add(new Line());
        rows.AddRange(NoAuthentication(caps, port));
        return rows;
    }

    /// <summary>The warning a shared room always carries.</summary>
    public static List<Line> NoAuthentication(Caps caps, int port)
    {
        var lines = Wrap.Lines($"NO AUTHENTICATION. Anyone who can reach port {port} can join the room, read what is said and speak through your speakers. Share it only on a network you trust.", Layout.WidthOf(caps) - 2);
        var rows = new List<Line> { new(new Seg($"{caps.Glyphs.Warn} ", Theme.Warn), new Seg(lines[0], Theme.Warn)) };
        rows.AddRange(lines.Skip(1).Select(l => new Line(new Seg(Layout.Indent), new Seg(l, Theme.Warn))));
        return rows;
    }

    /// <summary><c>host patch</c>: the room was shared, or stopped being shared.</summary>
    public static List<Line> HostPatched(Caps caps, JsonNode host)
    {
        var network = host["network"];
        if (Bool(network, "enabled"))
            return [Layout.Done(caps, "The room is shared on the network."), .. Network(caps, network)];
        return
        [
            Layout.Done(caps, "The room is no longer shared."),
            .. Layout.Hint(caps, "It stays on this machine. Agents on other machines get exit 5 until you share it again with `bspeak host patch --network on`."),
        ];
    }

    /// <summary><c>host delete</c> on this machine: stopped, or there was nothing to stop.</summary>
    public static List<Line> HostStopped(Caps caps, bool stopped, int? pid) => stopped
        ? [Layout.Done(caps, pid is { } p ? $"Stopped the host (pid {p})." : "Stopped the host."),
           .. Layout.Hint(caps, "It starts again by itself the next time an agent needs it.")]
        : [Layout.Off(caps, "The host was not running."), .. Layout.Hint(caps, "Nothing to stop.")];

    // ---- rooms on the network ----

    /// <summary><c>room list</c>: the rooms that answered, or why none may have.</summary>
    public static List<Line> Rooms(Caps caps, IReadOnlyList<DiscoveredRoom> rooms, int seconds, int discoveryPort)
    {
        if (rooms.Count == 0)
        {
            var rows = new List<Line> { Layout.Off(caps, "No rooms found on the local network.") };
            rows.AddRange(Layout.Hint(caps, $"Listened for {seconds} {(seconds == 1 ? "second" : "seconds")} on UDP port {discoveryPort}. A room answers only while it is shared:"));
            rows.Add(new Line());
            foreach (var hint in new[]
            {
                "Share it, on the machine with the headset: `bspeak host post --network`",
                $"A firewall there may block discovery. Allow UDP {discoveryPort} and the room's TCP port.",
                "That host may use another discovery port (host.discoveryPort): `--discovery-port <n>`",
                "A slow network may need longer: `--timeout 5`",
                "Or skip discovery and name it: `bspeak --room <address>:<port> room tui`",
            })
            {
                var lines = Layout.Hint(caps, hint, "    ");
                lines[0].Segs[0] = new Seg($"  {caps.Glyphs.Bullet} ", Theme.Muted);
                rows.AddRange(lines);
            }
            return rows;
        }

        var result = new List<Line> { new(new Seg(rooms.Count == 1 ? "1 room" : $"{rooms.Count} rooms", Theme.Heading), new Seg(" on the local network", Theme.Bold)) };
        var cells = new List<Line[]>();
        foreach (var r in rooms)
        {
            var address = Address(r.Address, r.Port);
            cells.Add(
            [
                new Line(new Seg(r.Name, Theme.Bold)),
                new Line(new Seg(address)),
                new Line(new Seg(r.Version, Theme.Muted)),
                new Line(new Seg(r.Participants == 0 ? "nobody" : r.Participants == 1 ? "1 agent" : $"{r.Participants} agents", r.Participants == 0 ? Theme.Muted : Theme.Text)),
            ]);
            if (r.OtherAddresses is { Count: > 0 } others)
                cells.Add([new Line(), new Line(new Seg($"also {string.Join(", ", others)}", Theme.Muted)), new Line(), new Line()]);
        }
        result.AddRange(Table.Render(caps, ["Name", "Address", "Version", "In the room"], cells, flex: 0));
        result.Add(new Line());
        var first = rooms[0].Name;
        result.AddRange(Layout.Hint(caps, $"Watch one: `bspeak --room {first} room tui`. Send your agents there with `BSPEAK_ROOM={first}`."));
        return result;
    }

    // ---- this build ----

    /// <summary><c>version</c>: this build, its channel and install, and whether an update is waiting.</summary>
    /// <param name="staged">A downloaded update waiting to be swapped in, if any.</param>
    public static List<Line> Version(Caps caps, string version, string channel, bool auto, string method, string platform, string path, string? staged)
    {
        var rows = new List<Line> { new(new Seg("b-speak ", Theme.Bold), new Seg(version, Theme.Accent.Strong)) };
        var card = new Card(caps);
        card.Row("Follows", UpdateScreen.ChannelText(channel, version), Theme.Text);
        card.Row("Installed", method == "source" ? "from source, so it does not update itself" : auto ? "release install, updates itself" : "release install, updates when you run bspeak update", Theme.Text);
        card.Row("Platform", platform, Theme.Text);
        card.Whole("Folder", path, Theme.Text);
        if (method == "source")
            card.Row("Update", new Line(new Seg("bspeak update", Theme.Command), new Seg(" explains how to update a source install", Theme.Muted)));
        else if (staged is not null)
        {
            card.Row("Update", new Line(new Seg(staged, Theme.Accent.Strong), new Seg(" is downloaded and waiting", Theme.Text)));
            card.Note("It goes in the next time nobody is using b-speak, or now with `bspeak update`.");
        }
        else card.Row("Update", new Line(new Seg("none waiting  ", Theme.Text), new Seg("bspeak update check", Theme.Command), new Seg(" looks for one", Theme.Muted)));
        rows.AddRange(card.Lines);
        return rows;
    }

    // ---- the config ----

    /// <summary>Settings whose value differs from the built-in default, as dotted names. Keys are never shown.</summary>
    public static List<(string Name, string Value)> Changed(JsonNode? config, JsonNode? defaults, string prefix = "")
    {
        var changed = new List<(string, string)>();
        if (config is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                var name = prefix.Length == 0 ? key : $"{prefix}.{key}";
                var fallback = (defaults as JsonObject)?[key];
                if (value is JsonObject && fallback is JsonObject) changed.AddRange(Changed(value, fallback, name));
                else if ((value?.ToJsonString() ?? "null") != (fallback?.ToJsonString() ?? "null"))
                    changed.Add((name, Secret(key) && value is not null ? "(set, not shown)" : value?.ToJsonString() ?? "null"));
            }
        }
        return changed;

        static bool Secret(string key) => key.Contains("key", StringComparison.OrdinalIgnoreCase) || key.Contains("token", StringComparison.OrdinalIgnoreCase) || key.Contains("secret", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><c>config get</c>: where the file is, and what in it differs from the defaults.</summary>
    public static List<Line> Config(Caps caps, string path, IReadOnlyList<(string Name, string Value)> changed)
    {
        var rows = new List<Line> { new(new Seg("Config  ", Theme.Heading), new Seg(path, Theme.Accent)) };
        rows.Add(new Line());
        if (changed.Count == 0) rows.AddRange(Layout.Hint(caps, "Every setting is at its default.", "", Theme.Text));
        else
        {
            rows.Add(new Line(new Seg(changed.Count == 1 ? "1 setting differs from the default" : $"{changed.Count} settings differ from the defaults", Theme.Heading)));
            var pad = Math.Min(36, changed.Max(c => c.Name.Length) + 2);
            foreach (var (name, value) in changed)
            {
                var label = name.Length + 2 > pad ? name + "  " : name.PadRight(pad);
                var wrapped = Wrap.Lines(value, Math.Max(20, Layout.WidthOf(caps) - 2 - label.Length));
                rows.Add(new Line(new Seg(Layout.Indent), new Seg(label, Theme.Option), new Seg(wrapped[0])));
                foreach (var rest in wrapped.Skip(1)) rows.Add(new Line(new Seg(new string(' ', 2 + label.Length)), new Seg(rest)));
            }
        }
        rows.Add(new Line());
        rows.AddRange(Layout.Hint(caps, "Edit the file, then restart the host: `bspeak host delete`. Every setting with its value: `bspeak config get --json`. What each one does: docs/configuration.md.", ""));
        return rows;
    }

    /// <summary>config.json does not parse.</summary>
    public static List<Line> ConfigBroken(Caps caps, string path, string error) =>
    [
        .. Layout.Failed(caps, "config.json does not parse, so b-speak cannot read its settings."),
        .. Layout.Hint(caps, error),
        .. Layout.Hint(caps, $"Fix it in {path}, or delete it to start again from the defaults."),
    ];

    // ---- devices ----

    /// <summary>One audio device, as <c>device list</c> shows it.</summary>
    public sealed record Device(int Index, string Name, bool Input, bool Output, bool DefaultInput, bool DefaultOutput);

    /// <summary>
    /// <c>device list</c>: inputs and outputs, the one each setting picks marked, and the system default noted. A
    /// setting that matches no device is called out.
    /// </summary>
    /// <param name="input">The input device audio.inputDevice picks, or null when it matches none.</param>
    public static List<Line> Devices(Caps caps, IReadOnlyList<Device> devices, bool audioEnabled, string inputSetting, int? input, string outputSetting, int? output)
    {
        var rows = new List<Line>();
        Section("Microphones", devices.Where(d => d.Input).ToList(), input, d => d.DefaultInput, "audio.inputDevice", inputSetting, "input");
        rows.Add(new Line());
        Section("Speakers", devices.Where(d => d.Output).ToList(), output, d => d.DefaultOutput, "audio.outputDevice", outputSetting, "output");
        rows.Add(new Line());
        if (!audioEnabled) rows.AddRange(Layout.Hint(caps, "Audio is off in config.json (audio.enabled), so the host opens no device.", ""));
        rows.AddRange(Layout.Hint(caps, $"{caps.Glyphs.On} marks the device b-speak uses. Pick another with audio.inputDevice or audio.outputDevice in config.json: \"default\", a number from this list, or part of a name. Then restart the host: `bspeak host delete`.", ""));
        return rows;

        void Section(string title, List<Device> list, int? chosen, Func<Device, bool> isDefault, string setting, string value, string kind)
        {
            rows.Add(new Line(new Seg(title, Theme.Heading), new Seg($"  {setting} is \"{value}\"", Theme.Muted)));
            if (chosen is null)
                rows.AddRange(Layout.Hint(caps, $"{caps.Glyphs.Warn} No {kind} device matches \"{value}\", so the host cannot open one. Pick one below.", Layout.Indent, Theme.Warn));
            if (list.Count == 0)
            {
                rows.Add(new Line(new Seg($"{Layout.Indent}none found", Theme.Muted)));
                return;
            }
            var cells = list.Select(d => new[]
            {
                new Line(new Seg(d.Index == chosen ? caps.Glyphs.On : " ", Theme.Accent)),
                new Line(new Seg(d.Index.ToString(), Theme.Muted)),
                new Line(new Seg(d.Name, d.Index == chosen ? Theme.Bold : Theme.Text)),
                new Line(new Seg(isDefault(d) ? "default" : "", Theme.Muted)),
            }).ToList();
            rows.AddRange(Table.Render(caps, ["", "#", "Name", ""], cells, flex: 2, right: new HashSet<int> { 1 }, header: false));
        }
    }

    // ---- models ----

    /// <summary><c>model list</c>: each model file, here (with its size) or missing.</summary>
    /// <param name="backend">Where speech to text runs, or will. Null when it is remote.</param>
    public static List<Line> Models(Caps caps, IReadOnlyList<ModelFileInfo> files, string dir, SttBackendStatus? backend = null)
    {
        var g = caps.Glyphs;
        var rows = new List<Line> { new(new Seg("Models  ", Theme.Heading), new Seg(dir, Theme.Accent)) };
        var cells = files.Select(f => new[]
        {
            new Line(new Seg(f.Present ? g.Ok : g.Off, f.Present ? Theme.Ok : Theme.Muted)),
            new Line(new Seg(SetupScreen.PlainName(f.Name), f.Present ? Theme.Text : Theme.Muted)), // named as setup names them
            new Line(new Seg(f.Present ? Progress.Size(f.Bytes) : "missing", f.Present ? Theme.Muted : Theme.Warn)),
        }).ToList();
        rows.AddRange(Table.Render(caps, ["", "", ""], cells, flex: 1, right: new HashSet<int> { 2 }, header: false));
        rows.Add(new Line());
        var missing = files.Count(f => !f.Present);
        rows.AddRange(missing == 0
            ? Layout.Hint(caps, $"All {files.Count} are here.", "")
            : Layout.Hint(caps, $"{missing} {(missing == 1 ? "is" : "are")} missing. `bspeak model pull` downloads {(missing == 1 ? "it" : "them")}, and `bspeak setup` also checks they work.", ""));
        if (backend is { Unexpected: true }) rows.AddRange([new Line(), .. ModelScreen.Warning(caps, backend), new Line()]);
        else if (backend is not null) rows.AddRange(Layout.Hint(caps, $"Speech to text runs {ModelScreen.Where(backend)}.", ""));
        rows.AddRange(Layout.Hint(caps, "Choose other models: `bspeak model get`", ""));
        return rows;
    }

    /// <summary>A model file as the screen needs it.</summary>
    public sealed record ModelFileInfo(string Name, bool Present, long Bytes);

    // ---- voices ----

    /// <summary><c>voice list</c>: the voices, who uses which, and the one the next agent gets.</summary>
    public static List<Line> Voices(Caps caps, JsonNode body)
    {
        var voices = (body["voices"] as JsonArray ?? []).Select(v => (Name: Str(v, "name") ?? "", UsedBy: Str(v, "usedBy"))).ToList();
        var rows = new List<Line> { new(new Seg("Voices", Theme.Heading), new Seg($"  {Str(body, "provider") ?? "unknown"}", Theme.Muted)) };
        var next = voices.FirstOrDefault(v => v.UsedBy is null).Name;
        var users = voices.Where(v => v.UsedBy is not null).Select(v => v.UsedBy!).ToList();
        var cells = voices.Select(v => new[]
        {
            new Line(new Seg(v.Name, v.UsedBy is null ? Theme.Text : Theme.Bold)),
            v.UsedBy is { } who ? new Line(new Seg(who, Theme.Agent(users.IndexOf(who)))) : new Line(new Seg(v.Name == next ? "free, the next agent to join gets it" : "free", Theme.Muted)),
        }).ToList();
        rows.AddRange(Table.Render(caps, ["", ""], cells, flex: 1, header: false));
        rows.Add(new Line());
        rows.AddRange(Layout.Hint(caps, "Change an agent's voice: `bspeak participant patch <name> --voice <voice>`", ""));
        return rows;
    }

    // ---- one-line states ----

    /// <summary><c>volume get</c> and <c>volume put</c>: a ten-cell bar and the number.</summary>
    public static List<Line> Volume(Caps caps, JsonNode body, bool changed)
    {
        var volume = Int(body, "volume") ?? 0;
        var filled = (int)Math.Round(volume / 10.0);
        var line = Lead(caps, changed).Add("Volume  ", Theme.Bold)
            .Add(string.Concat(Enumerable.Repeat(caps.Glyphs.Level(8), filled)), Theme.Accent)
            .Add(string.Concat(Enumerable.Repeat(caps.Glyphs.Level(1), 10 - filled)), Theme.Muted)
            .Add($"  {volume}%", Theme.Bold);
        return [line];
    }

    /// <summary><c>listening get</c>, <c>put</c> and <c>patch</c>: on or off, and the wake word.</summary>
    public static List<Line> Listening(Caps caps, JsonNode body, bool changed)
    {
        var rows = new List<Line> { Lead(caps, changed).Add("Listening: ", Theme.Bold).Add(ListeningValue(caps, body)) };
        if (!Bool(body, "listening"))
            rows.AddRange(Layout.Hint(caps, "Say \"start listening\", or run `bspeak listening put on`."));
        return rows;
    }

    /// <summary><c>turns get</c> and <c>put</c>: the mode, and the raised hands in order.</summary>
    public static List<Line> Turns(Caps caps, JsonNode body, bool changed)
    {
        var g = caps.Glyphs;
        var handsUp = Str(body, "mode") == "hands-up";
        var rows = new List<Line>
        {
            Lead(caps, changed).Add("Turns: ", Theme.Bold).Add(handsUp ? "hands up" : "open floor", Theme.Bold)
                .Add(handsUp ? ", agents raise a hand and wait to be called on" : ", agents speak when the floor is free", Theme.Muted),
        };
        var hands = body["hands"] as JsonArray ?? [];
        if (hands.Count > 0)
        {
            var names = hands.Select(h => Str(h, "participant") ?? "").Distinct().ToList();
            var i = 0;
            foreach (var hand in hands)
            {
                var who = Str(hand, "participant") ?? "";
                rows.Add(new Line(new Seg($"  {g.Hand}{++i} ", Theme.Warn), new Seg(who, Theme.Agent(names.IndexOf(who))), new Seg($"  {Str(hand, "text")}", Theme.Muted)).Fit(Layout.WidthOf(caps), g));
            }
            rows.AddRange(Layout.Hint(caps, "Call on the first: `bspeak turns call`, or one by name: `bspeak turns call <name>`"));
        }
        else if (handsUp) rows.AddRange(Layout.Hint(caps, "No hands up yet."));
        return rows;
    }

    /// <summary><c>turns call</c>: who was called on, and what they will say.</summary>
    public static List<Line> Called(Caps caps, JsonNode speech)
    {
        var who = Str(speech, "participant") ?? "";
        var rows = new List<Line> { new Line(new Seg($"{caps.Glyphs.Ok} ", Theme.Ok), new Seg("Called on ", Theme.Bold), new Seg(who, Theme.Agent(0).Strong), new Seg(". They speak next.", Theme.Bold)) };
        if (Str(speech, "text") is { Length: > 0 } text) rows.AddRange(Layout.Hint(caps, $"\"{text}\""));
        return rows;
    }

    // ---- the skill ----

    /// <summary><c>skill install</c>: where it went, and what to do next.</summary>
    public static List<Line> SkillInstalled(Caps caps, string path, bool claude)
    {
        var rows = new List<Line> { Layout.Done(caps, "Installed the b-speak skill.") };
        var card = new Card(caps, labelWidth: 8);
        card.Whole("In", path, Theme.Accent);
        card.Row("Updates", new Line(new Seg("with ", Theme.Text), new Seg("bspeak update", Theme.Command), new Seg(", which refreshes it", Theme.Text)));
        rows.AddRange(card.Lines);
        rows.Add(new Line());
        rows.Add(new Line(new Seg("Next", Theme.Heading)));
        rows.AddRange(Layout.Hint(caps, claude
            ? "Start a new Claude Code session and ask, in your own words: \"Let's talk using b-speak.\" It joins the room and you hear it through your speakers."
            : "Start a new session in your agent harness and ask it to talk with you using b-speak. It joins the room and you hear it through your speakers.", Layout.Indent, Theme.Text));
        rows.AddRange(Layout.Hint(caps, "First time? `bspeak setup` downloads the models and checks they work."));
        return rows;
    }

    /// <summary>The skill could not be installed (a build without it bundled, or a folder that cannot be written).</summary>
    public static List<Line> SkillFailed(Caps caps, string error) =>
    [
        .. Layout.Failed(caps, "Could not install the b-speak skill."),
        .. Layout.Hint(caps, error),
    ];

    // ---- helpers ----

    private static Line Lead(Caps caps, bool changed) => changed ? new Line(new Seg($"{caps.Glyphs.Ok} ", Theme.Ok)) : new Line();

    private static Line ListeningValue(Caps caps, JsonNode? state)
    {
        var g = caps.Glyphs;
        var on = Bool(state, "listening");
        var line = new Line(new Seg($"{(on ? g.On : g.Off)} ", on ? Theme.Ok : Theme.Fail), new Seg(on ? "on" : "off", Theme.Bold));
        if (Str(state, "mode") == "wake-word")
            line.Add(", for the wake word ", Theme.Text).Add($"\"{Str(state, "wakeWord")}\"", Theme.Bold);
        return line;
    }

    /// <summary>An address and port as it is typed: 192.168.1.20:47474, or [fe80::1]:47474.</summary>
    private static string Address(string address, int port) =>
        System.Net.IPAddress.TryParse(address, out var ip) ? new RoomEndpoint(ip, port, "").ToString() : $"{address}:{port}";

    private static List<string> Names(JsonNode? participants) =>
        (participants as JsonArray ?? []).Select(p => Str(p, "name")).OfType<string>().ToList();

    private static string? Str(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Bool(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static int? Int(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;
}
