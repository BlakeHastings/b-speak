using BSpeak.Host;

namespace BSpeak.Cli.Ui;

/// <summary>Who runs a command: you, or your agents.</summary>
public enum Audience { You, Agents }

/// <param name="Text">The command line, as typed, from <c>bspeak</c> on.</param>
/// <param name="What">One sentence on what it does.</param>
public sealed record Usage(string Text, string? What = null);

/// <param name="Name">The resource, the first word after <c>bspeak</c>.</param>
/// <param name="Hidden">An old name that still works and has its own page, but is left out of the root help.</param>
public sealed record CommandDoc(string Name, Audience Who, string Summary, Usage[] Usages, string[] Examples, string[]? Notes = null, bool Hidden = false);

/// <summary>
/// The help: grouped by who runs each command, readable at 80 columns, styled from <see cref="Theme"/> on a
/// terminal and plain text otherwise. <c>bspeak help</c>, <c>bspeak help &lt;command&gt;</c> and
/// <c>bspeak &lt;command&gt; --help</c> all land here.
/// </summary>
public static class Help
{
    public const int MaxWidth = 80;

    public static readonly IReadOnlyList<CommandDoc> Commands =
    [
        new("setup", Audience.You, "First run: download the models, then check that b-speak can speak and hear.",
            [
                new("bspeak setup [--play] [--yes] [--json]", "--play also plays the test sentence, so you hear the voice. --yes keeps the models that are set, without asking."),
                new("bspeak setup --demo [--fail]", "Plays a scripted setup with fake downloads, touching nothing. --fail shows a failed download."),
            ],
            ["bspeak setup", "bspeak setup --demo"],
            ["At a terminal it first asks which models to use (Enter keeps what is set, and bspeak model patch changes it later), then shows each model, the self-test and whether b-speak is ready. Piped, or with --json, it prints JSON for agents and scripts: the model list, then the self-test result."]),
        new("room", Audience.You, "Watch the room live, or find rooms on the local network.",
            [
                new("bspeak room tui [--once] [--demo]", "A live view: who is here, who is talking, the floor, what was said. --once prints one plain-text frame. --demo plays a scripted room with no host and no audio."),
                new("bspeak room list [--timeout <seconds>] [--discovery-port <n>]", "Rooms in network mode on the local network: name, address, port. --discovery-port matches a host's host.discoveryPort."),
            ],
            ["bspeak room tui", "bspeak room tui --demo", "bspeak --room Studio room tui"],
            ["Keys in the live view: q quits, space pauses or resumes listening, + and - change the volume, h switches between open floor and hands up, 1 to 9 call on a raised hand, n calls the next."]),
        new("serve", Audience.You, "The old name for bspeak host post --foreground: run the host live in this terminal.",
            [new("bspeak serve [--no-audio] [--port <n>] [--network]", "Takes the same options as host post, and still works.")],
            ["bspeak serve --network"],
            ["See bspeak help host for starting the host and sharing the room."],
            Hidden: true),
        new("update", Audience.You, "Check for a newer release on your update channel, or install it now.",
            [
                new("bspeak update [--yes] [--json]", "Download, verify and install the latest release on the channel. Stops the host; with agents in the room it asks first, unless --yes."),
                new("bspeak update check [--json]", "Is a newer release out on the channel, and what changed in it?"),
                new("bspeak update --demo [--fail]", "Plays a scripted update with a fake release, touching nothing. --fail shows a failed one."),
            ],
            ["bspeak update check", "bspeak update --demo"],
            ["The channel is updates.channel in config.json: stable (tagged releases, the default), edge (a build of every merge to main) or nightly (a build of main, once a night). Set updates.auto to false to be asked before updating. Switching channel never installs an older version, nor the same version again: edge and nightly built from the same commit are the same version.",
             "At a terminal both show what changed and each step. Piped, or with --json, they print JSON for agents and scripts."]),
        new("config", Audience.You, "Where config.json is, and what it says.",
            [new("bspeak config get")],
            ["bspeak config get"],
            ["Settings are described in the README. Edit the file, then restart the host (bspeak host delete)."]),
        new("device", Audience.You, "Audio devices on this machine.",
            [new("bspeak device list", "Set audio.inputDevice and audio.outputDevice in config.json to pick one.")],
            ["bspeak device list"]),
        new("selftest", Audience.You, "Speak a sentence and transcribe it back through the real engines, no microphone needed.",
            [new("bspeak selftest [--play] [--json] [--provider phonon|kokoro|openai]", "--play also plays it, so you hear the voice. --provider tests one speaking engine only.")],
            ["bspeak selftest --play"],
            ["At a terminal it shows each step and a short result. Piped, or with --json, it prints the result as JSON."]),
        new("volume", Audience.You, "Playback volume.",
            [new("bspeak volume get"), new("bspeak volume put <0-100|up|down>")],
            ["bspeak volume put 60"]),
        new("listening", Audience.You, "Pause or resume listening, or listen for a wake word.",
            [
                new("bspeak listening get"),
                new("bspeak listening put on|off [--as <name>]", "Same as saying \"start listening\" or \"stop listening\"."),
                new("bspeak listening patch --mode always|wake-word [--wake-word \"<phrase>\"]"),
            ],
            ["bspeak listening put off"]),
        new("turns", Audience.You, "Open floor or hands up, and calling on raised hands.",
            [
                new("bspeak turns get", "The turn mode and the raised hands, in order."),
                new("bspeak turns put open|hands-up", "Same as saying \"open floor\" or \"hands up\"."),
                new("bspeak turns call [<name>]", "Call on a raised hand: the first one up when no name is given."),
            ],
            ["bspeak turns put hands-up", "bspeak turns call Nova"]),
        new("model", Audience.You, "Choose the speech models and whether they use the GPU, and download them.",
            [
                new("bspeak model get", "The choices: speech to text model, where it runs and voice engines, with what is in use and what needs a download."),
                new("bspeak model patch [--stt <model>] [--backend auto|vulkan|cpu] [--tts <engine,engine>]", "Change them in config.json and leave the rest of it alone. At a terminal, with no options, it asks."),
                new("bspeak model list", "The files: here, or missing."),
                new("bspeak model pull", "Download whatever is missing, the GPU backend included."),
            ],
            ["bspeak model patch", "bspeak model patch --stt base.en --backend cpu", "bspeak model patch --tts kokoro,phonon"],
            ["--backend auto, the default, uses the GPU through Vulkan when there is one. cpu never does. vulkan also downloads the GPU backend when no GPU was found. Whichever it is, speech to text falls back to the CPU rather than not start.",
             "--tts lists the engines to try, in order: phonon-server, phonon, kokoro, openai.",
             "A change applies when the host next starts. bspeak host delete stops a running one."]),
        new("version", Audience.You, "This build: version, platform, install method.",
            [new("bspeak version")],
            ["bspeak version"]),
        new("host", Audience.You, "The host owns the microphone, speakers and room, which stays on this machine until you share it.",
            [
                new("bspeak host post [--network] [--no-audio] [--port <n>] [--foreground]", "Start the host in the background and print its status, or run it live in this terminal with --foreground."),
                new("bspeak host patch --network on|off [--port <n>]", "Share the running room on the network, or stop sharing it."),
                new("bspeak host get", "Status: audio, devices, models, the room, and whether it is shared. At a terminal it does not start a host that is not running."),
                new("bspeak host delete", "Stop it."),
            ],
            ["bspeak host post --network", "bspeak host patch --network off"],
            [$"--network lets agents on other machines join, with NO authentication, on port {RoomNetwork.DefaultPort} unless --port says otherwise. When you stop sharing, their commands fail with exit 5.",
             "If the host is already running, host post prints its status and --network shares it. A --no-audio or --port the running host cannot honor is refused with exit 1.",
             "Only the machine running the host can share it, stop sharing it or stop it. Any command starts the host in the background when it is not running, so you rarely need host post.",
             "bspeak serve is the old name for host post --foreground, and still works."]),
        new("voice", Audience.You, "Voices the speaking engine has, and who uses which.",
            [new("bspeak voice list")],
            ["bspeak voice list"],
            ["Change an agent's voice with bspeak participant patch <name> --voice <voice>."]),
        new("skill", Audience.You, "Copy the b-speak skill to where your agent harness loads skills.",
            [new("bspeak skill install --claude | --dir <skills folder>")],
            ["bspeak skill install --claude"]),

        new("brief", Audience.Agents, "Instructions for agents, plus who is in the room. Plain text.",
            [new("bspeak brief get [--as <name>]")],
            ["bspeak brief get --as Atlas"]),
        new("participant", Audience.Agents, "Join and leave the room.",
            [
                new("bspeak participant post [--name <name>]", "Join. Prints your name, voice and where your inbox starts."),
                new("bspeak participant list"),
                new("bspeak participant patch <name> --voice <voice>", "Change an agent's voice (see voice list)."),
                new("bspeak participant delete <name>", "Leave the room."),
            ],
            ["bspeak participant post --name Atlas"]),
        new("utterance", Audience.Agents, "What the user said.",
            [
                new("bspeak utterance list --as <name> [--after <id>] [--for-you] [--wait] [--timeout <seconds>]", "What was said after utterance <id>. --wait blocks until they speak."),
                new("bspeak utterance post \"<text>\"", "Type as if you had said it: for testing, or without a microphone."),
            ],
            ["bspeak utterance post \"Atlas, run the tests.\""]),
        new("inbox", Audience.Agents, "A voice agent's wait: utterances, handoff updates and interruptions.",
            [new("bspeak inbox list --as <name> [--after <seq>] [--wait] [--timeout <seconds>]", "Pass the \"next\" it prints back as --after.")],
            ["bspeak inbox list --as Atlas --after 0 --wait"]),
        new("handoff", Audience.Agents, "Pass work from the voice agent to an orchestrator, and report back.",
            [
                new("bspeak handoff post \"<task>\" --as <name> [--utterance <id>]", "The voice agent passes work on."),
                new("bspeak handoff list [--status open|working|done|failed] [--wait]", "The orchestrator's wait: --wait blocks until a handoff is open."),
                new("bspeak handoff get <id>"),
                new("bspeak handoff patch <id> --status working|done|failed [--note \"<spoken result>\"] [--by <who>]"),
            ],
            ["bspeak handoff patch h1 --status done --note \"Fixed and pushed.\""]),
        new("speech", Audience.Agents, "Say something out loud, and follow what happened to it.",
            [
                new("bspeak speech post \"<text>\" --as <name> [--reply-to <id>] [--wait] [--timeout <seconds>]", "--wait blocks until it played or was interrupted."),
                new("bspeak speech get <id> [--wait]"),
                new("bspeak speech list [--as <name>]"),
                new("bspeak speech patch <id> \"<text>\" --as <name>", "Change what a waiting speech or raised hand will say. Keeps its place."),
                new("bspeak speech delete <id> --as <name>", "Withdraw a speech that has not played yet, or lower your hand."),
            ],
            ["bspeak speech post \"Tests pass.\" --as Atlas --reply-to 3 --wait"]),
        new("event", Audience.Agents, "The raw event log.",
            [new("bspeak event list [--after <seq>] [--wait]")],
            ["bspeak event list --after 0"]),
    ];

    /// <summary>The commands the root help lists for you, in order, with the verb where it matters.</summary>
    private static readonly (string Label, string Summary)[] ForYou =
    [
        ("setup", "First run: download the models and check they work"),
        ("room tui", "Watch the room live (try --demo)"),
        ("room list", "Find rooms on the local network"),
        ("host post", "Start the host; --network shares the room on the network"),
        ("update", "Install a newer release (stable, edge or nightly channel)"),
        ("config get", "Where config.json is, and what it says"),
        ("device list", "Audio devices to choose from"),
        ("selftest", "Speak a sentence and transcribe it back"),
        ("volume", "Playback volume"),
        ("listening", "Pause or resume listening; the wake word"),
        ("turns", "Open floor or hands up; call on a raised hand"),
    ];

    public static CommandDoc? Find(string name) => Commands.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static int WidthOf(Caps caps) => Math.Min(MaxWidth, caps.Width);

    /// <summary><c>bspeak help</c>: every command, grouped by who runs it.</summary>
    public static List<Line> Root(Caps caps, string version, int? seed = null)
    {
        var width = WidthOf(caps);
        var rows = new List<Line>();
        if (caps.Live && seed is { } s)
        {
            var mark = Mark.Render(s, caps);
            rows.Add(new Line(new Seg("  ")).Add(mark[0]).Add("  ").Add("b-speak", Theme.Bold).Add($" {version}", Theme.Muted));
            rows.Add(new Line(new Seg("  ")).Add(mark[1]).Add("  ").Add("Talk with your coding agents by voice."));
        }
        else
        {
            rows.Add(new Line(new Seg("b-speak", Theme.Bold), new Seg($" {version}", Theme.Muted)));
            rows.Add(new Line(new Seg("Talk with your coding agents by voice.")));
        }
        rows.Add(new Line());
        rows.Add(new Line(new Seg("Usage  ", Theme.Heading), new Seg("bspeak ", Theme.Muted), new Seg("<command>", Theme.Placeholder), new Seg(" [options]", Theme.Muted)));
        rows.Add(new Line());

        rows.Add(Heading("Commands you run"));
        var labelWidth = ForYou.Max(f => f.Label.Length) + 2;
        foreach (var (label, summary) in ForYou)
            rows.AddRange(Hanging(new Line(new Seg("  "), new Seg(label.PadRight(labelWidth), Theme.Command)), summary, width));
        var more = Commands.Where(c => c.Who == Audience.You && !c.Hidden && !ForYou.Any(f => f.Label.Split(' ')[0] == c.Name)).Select(c => c.Name);
        rows.AddRange(Joined(new Line(new Seg("  also  ", Theme.Muted)), more, Theme.Command, width));
        rows.Add(new Line());

        rows.Add(Heading("Commands your agents run"));
        rows.AddRange(Joined(new Line(new Seg("  ")), Commands.Where(c => c.Who == Audience.Agents).Select(c => c.Name), Theme.Command, width));
        rows.AddRange(Hanging(new Line(new Seg("  ")), "Agents learn these from the b-speak skill and from bspeak brief get.", width, Theme.Muted));
        rows.Add(new Line());

        rows.Add(Heading("Options for any command"));
        rows.AddRange(Hanging(new Line(new Seg("  "), new Seg("--room ", Theme.Option), new Seg("<room>", Theme.Placeholder), new Seg("  ")),
            "Use a room on another machine: a room name, machine name or host:port. Also BSPEAK_ROOM, or client.room in config.json.", width));
        rows.AddRange(Hanging(new Line(new Seg("  "), new Seg("--help", Theme.Option), new Seg("         ")),
            "Help for one command, as in bspeak speech --help.", width));
        rows.Add(new Line());

        rows.Add(Heading("Exit codes"));
        rows.Add(new Line(new Seg("  ")).Add(ExitCode(0, "ok")).Add(ExitCode(1, "refused by a rule")).Add(ExitCode(2, "usage")).Add(ExitCode(3, "wait timed out")));
        rows.Add(new Line(new Seg("  ")).Add(ExitCode(4, "not found")).Add(ExitCode(5, "host unavailable")));
        rows.Add(new Line());
        foreach (var line in Wrap.Lines("Commands print JSON. At a terminal, the commands you run show a readable screen instead; add --json for the JSON. Any command starts the host in the background when it is not running. A room stays on this machine until you share it with bspeak host post --network.", width))
            rows.Add(new Line(new Seg(line, Theme.Muted)));
        rows.Add(new Line(new Seg("More on one command: ", Theme.Muted), new Seg("bspeak help ", Theme.Command), new Seg("<command>", Theme.Placeholder)));
        return rows;
    }

    /// <summary><c>bspeak help &lt;command&gt;</c>: its verbs and options, and an example.</summary>
    public static List<Line> Page(CommandDoc doc, Caps caps)
    {
        var width = WidthOf(caps);
        var rows = new List<Line>
        {
            new(new Seg("bspeak ", Theme.Muted), new Seg(doc.Name, Theme.Command), new Seg(doc.Who == Audience.Agents ? "  for agents" : "", Theme.Muted)),
        };
        rows.AddRange(Wrap.Lines(doc.Summary, width).Select(l => new Line(new Seg(l))));
        rows.Add(new Line());
        rows.Add(Heading("Usage"));
        foreach (var usage in doc.Usages)
        {
            rows.AddRange(UsageLines(usage.Text, width));
            if (usage.What is { } what) rows.AddRange(Wrap.Lines(what, width - 6).Select(l => new Line(new Seg("      "), new Seg(l, Theme.Muted))));
        }
        rows.Add(new Line());
        rows.Add(Heading(doc.Examples.Length == 1 ? "Example" : "Examples"));
        foreach (var example in doc.Examples) rows.AddRange(UsageLines(example, width));
        foreach (var note in doc.Notes ?? [])
        {
            rows.Add(new Line());
            rows.AddRange(Wrap.Lines(note, width).Select(l => new Line(new Seg(l))));
        }
        if (doc.Who == Audience.Agents)
        {
            rows.Add(new Line());
            rows.AddRange(Wrap.Lines("Agents learn when to use this from the b-speak skill and from bspeak brief get.", width).Select(l => new Line(new Seg(l, Theme.Muted))));
        }
        return rows;
    }

    /// <summary>A command line, styled and wrapped at whole options with a hanging indent.</summary>
    public static List<Line> UsageLines(string text, int width)
    {
        var lines = new List<Line>();
        var current = new Line(new Seg("  "));
        var empty = true;
        var commandWords = true;
        foreach (var token in Wrap.Tokens(text))
        {
            if (commandWords && token != "bspeak" && token[0] is '[' or '<' or '-' or '"') commandWords = false;
            if (!empty && current.Width + 1 + token.Length > width)
            {
                lines.Add(current);
                current = new Line(new Seg("      "));
                empty = true;
            }
            if (!empty) current.Add(" ");
            empty = false;
            current.Add(token == "bspeak" ? new Line(new Seg(token, Theme.Muted)) : commandWords ? new Line(new Seg(token, Theme.Command)) : Styled(token));
        }
        lines.Add(current);
        return lines;
    }

    /// <summary>Options in teal, placeholders and brackets muted, everything else as is.</summary>
    private static Line Styled(string token)
    {
        var line = new Line();
        var i = 0;
        while (i < token.Length)
        {
            var ch = token[i];
            if (ch == '<')
            {
                var end = token.IndexOf('>', i);
                end = end < 0 ? token.Length - 1 : end;
                line.Add(token[i..(end + 1)], Theme.Placeholder);
                i = end + 1;
            }
            else if (ch == '-' && i + 1 < token.Length && token[i + 1] == '-')
            {
                var end = i + 2;
                while (end < token.Length && (char.IsLetterOrDigit(token[end]) || token[end] == '-')) end++;
                line.Add(token[i..end], Theme.Option);
                i = end;
            }
            else if (ch is '[' or ']' or '|')
            {
                line.Add(ch.ToString(), Theme.Muted);
                i++;
            }
            else
            {
                var end = i;
                while (end < token.Length && token[end] is not ('<' or '[' or ']' or '|') && !(token[end] == '-' && end + 1 < token.Length && token[end + 1] == '-')) end++;
                line.Add(token[i..end]);
                i = end;
            }
        }
        return line;
    }

    private static Line Heading(string text) => new(new Seg(text, Theme.Heading));

    private static Line ExitCode(int code, string what) => new(new Seg(code.ToString(), Theme.Option), new Seg($" {what}   "));

    /// <summary>Names in a row after a label, two spaces apart, wrapping under the first name.</summary>
    private static List<Line> Joined(Line label, IEnumerable<string> names, Style style, int width)
    {
        var indent = label.Width;
        var lines = new List<Line> { label };
        foreach (var name in names)
        {
            var line = lines[^1];
            if (line.Width > indent && line.Width + 2 + name.Length > width) lines.Add(line = new Line(new Seg(new string(' ', indent))));
            if (line.Width > indent) line.Add("  ");
            line.Add(name, style);
        }
        return lines;
    }

    /// <summary>A label followed by text that wraps under itself, not under the label.</summary>
    private static List<Line> Hanging(Line label, string text, int width, Style? style = null)
    {
        var indent = label.Width;
        var wrapped = Wrap.Lines(text, Math.Max(20, width - indent));
        var lines = new List<Line> { label.Add(wrapped[0], style) };
        lines.AddRange(wrapped.Skip(1).Select(l => new Line(new Seg(new string(' ', indent)), new Seg(l, style))));
        return lines;
    }
}
