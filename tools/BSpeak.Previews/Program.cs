using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BSpeak.Cli;
using BSpeak.Cli.Tui;
using BSpeak.Host;
using BSpeak.Cli.Ui;
using BSpeak.Infrastructure.Speech;

// Renders the CLI's human-facing surfaces to SVG, on a dark and a light terminal background, so the look can be
// reviewed without a terminal. Each surface goes through the same ANSI writer the terminal gets, and the SVG is drawn
// from those escape codes. Everything is seeded and clocked, so a rerun draws the same pictures.
//   dotnet run --project tools/BSpeak.Previews -- docs/cli-previews
// A captured run (BSPEAK_TERMINAL=1 bspeak ... > out.txt 2>&1) can be drawn the same way, from its final screen:
//   dotnet run --project tools/BSpeak.Previews -- docs/cli-previews --capture out.txt update-e2e
var dir = args.Length > 0 ? args[0] : "docs/cli-previews";
Directory.CreateDirectory(dir);
if (args.Length > 3 && args[1] == "--capture")
{
    var screen = Capture.FinalScreen(File.ReadAllText(args[2]));
    foreach (var (bg, theme) in new[] { ("dark", Palette.Dark), ("light", Palette.Light) })
        File.WriteAllText(Path.Combine(dir, $"{args[3]}-{bg}.svg"), Svg.Render(screen, 80, theme));
    Console.WriteLine($"Wrote {args[3]} to {Path.GetFullPath(dir)}");
    return;
}

var color = new Caps(ColorDepth.TrueColor, Unicode: true, Live: true, Width: 80);
var ascii = color with { Unicode = false };
const int Seed = 20261215;
const string Version = "0.4.0";

var progress = new List<Line>
{
    Progress.Finished(color, "Silero VAD", "2 MB  0.4s", ok: true),
    Progress.Finished(color, "Smart Turn v3.2", "8 MB  1.1s", ok: true),
    Progress.Frame(color, "Downloading Kokoro fp32", null, 132L << 20, 310L << 20, frame: 9),
    new(),
    Progress.Finished(color, "Loading the speech engines", "2.3s", ok: true),
    Progress.Frame(color, "Speaking a test sentence", "kokoro", 0, null, frame: 4),
};

// The update, at four moments of bspeak update --demo, and update check.
var demo = UpdateCommand.DemoStatus;
var notes = UpdateCommand.DemoNotes;
List<Line> UpdateTop()
{
    var top = UpdateScreen.Header(color, "Updating b-speak", demo.Current, demo.Latest!, demo.Channel);
    top.Add(new Line());
    top.AddRange(UpdateScreen.Notes(color, notes, null));
    top.Add(new Line());
    var question = UpdateScreen.Question(color, ["Atlas", "Nova"]);
    question[^1].Add("y");
    top.AddRange(question);
    top.Add(new Line());
    return top;
}
Line Tick(string label, string note) => Progress.Finished(color, UpdateScreen.Pad(label), note, ok: true);
var downloaded = Tick("Downloaded", "112 MB  5.0s");
var verified = Tick("Checksum verified", "sha256 3f2a9c81d0b4");
var updating = UpdateTop();
updating.Add(Progress.Frame(color, "Downloading", null, 61L << 20, 112L << 20, frame: 7, perSecond: 21.4 * (1 << 20)));
var done = UpdateTop();
done.AddRange([downloaded, verified, Tick("Unpacked", "214 files"), Tick("Stopped the host", "Atlas and Nova were in the room"), Tick("Installed 0.5.0", "0.9s"),
    Tick("Skill refreshed", "1 folder"), Tick("Cleaned up old files", "3 files the new build no longer has"), new Line()]);
done.AddRange(UpdateScreen.Done(color, "0.5.0", ["Atlas", "Nova"]));
var failed = UpdateTop();
failed.AddRange([downloaded, Progress.Finished(color, UpdateScreen.Pad("Checksum did not match"), "", ok: false), new Line()]);
failed.AddRange(UpdateScreen.Failed(color, "The download did not match its checksum, so nothing was installed.", UpdateCommand.DemoChecksumError, demo.Current, demo.Current, hostStopped: false));
var upToDate = UpdateScreen.UpToDate(color, demo with { Available = false, Current = "0.2.1-alpha.0.12", Latest = "0.2.0",
    Note = "This build (0.2.1-alpha.0.12) is newer than the latest stable release (0.2.0). It stays until a stable release newer than it ships; b-speak never moves back to an older version." });
var source = UpdateScreen.SourceInstall(color, demo with { Current = "0.2.1-alpha.0.15", Latest = "0.2.0", Method = "source" }, "BlakeHastings/b-speak", @"C:\Users\you\.bspeak\config.json", windows: true);
var updatedWelcome = Welcome.Render(color, "0.5.0", Seed, new RoomSummary(true, Agents: ["Atlas", "Nova"]), new UpdateNews("0.4.0", UpdateNews.LinkFor("0.5.0", "BlakeHastings/b-speak")));

// The setup, at the moments bspeak setup --demo and the self-test reach.
var setupModels = SetupCommand.DemoModels.Select(m => (Name: SetupScreen.PlainName(m.Name), m.Bytes)).ToList();
List<Line> SetupTop(int downloaded)
{
    var top = SetupScreen.Header(color, play: false);
    top.Add(new Line());
    for (var i = 0; i < downloaded; i++)
        top.Add(SetupCommand.DemoModels[i].Present
            ? SetupScreen.Present(color, setupModels[i].Name, setupModels[i].Bytes)
            : SetupScreen.Downloaded(color, setupModels[i].Name, setupModels[i].Bytes, TimeSpan.FromSeconds(new[] { 0, 0, 2.6, 3.8, 2.9, 21.6, 0.7 }[i])));
    return top;
}
List<Line> SelfTestSteps(bool heard) =>
[
    SetupScreen.SelfTestHeading(),
    Progress.Finished(color, SetupScreen.Loaded, "3.1s", ok: true),
    Progress.Finished(color, SetupScreen.Spoke, "5.8s", ok: true),
    heard ? Progress.Finished(color, SetupScreen.Heard, "1.2s", ok: true) : Progress.Finished(color, SetupScreen.HeardWrong, "1.3s", ok: false),
    new(),
];
List<Line> ReadyAfterSetup(SelfTestResult result) =>
    SetupScreen.Ready(color, SetupScreen.Using([.. SetupCommand.DemoModels.Select(m => new ModelFile(m.Name, "", "", true, m.Bytes))], result));
var setupReady = SetupTop(7);
setupReady.AddRange([SetupScreen.Total(7, 7, 913L << 20), new Line()]);
setupReady.AddRange(SelfTestSteps(heard: true));
setupReady.AddRange([.. SetupScreen.Result(color, SetupCommand.DemoResult), new Line(), .. ReadyAfterSetup(SetupCommand.DemoResult)]);
var setupDownloading = SetupTop(5);
setupDownloading.Add(Progress.Frame(color, setupModels[5].Name, null, 131L << 20, setupModels[5].Bytes, frame: 6, perSecond: 14.6 * (1 << 20), barWidth: 12));
var setupFailed = SetupTop(5);
setupFailed.AddRange([SetupScreen.DownloadFailed(color, setupModels[5].Name), new Line()]);
setupFailed.AddRange(SetupScreen.DownloadFailure(color, setupModels[5].Name, SetupCommand.DemoDownloadError));
var heardWrong = SetupCommand.DemoResult with { Ok = false, Heard = " Alice, please run the test and tell me what breaks." };
var selftestDone = SetupScreen.SelfTestHeader(color, play: true);
selftestDone.Add(new Line());
selftestDone.AddRange([.. SelfTestSteps(heard: true).Skip(1).SkipLast(1), Progress.Finished(color, SetupScreen.Played, "3.6s", ok: true), new Line()]);
selftestDone.AddRange([.. SetupScreen.Result(color, SetupCommand.DemoResult with { Played = true }), new Line(), .. SetupScreen.Ready(color)]);
var selftestFailed = SetupScreen.SelfTestHeader(color, play: false);
selftestFailed.Add(new Line());
selftestFailed.AddRange(SelfTestSteps(heard: false).Skip(1));
selftestFailed.AddRange([.. SetupScreen.Result(color, heardWrong), new Line(), .. SetupScreen.HeardFailure(color, heardWrong)]);

// The choice of models and backend, and the warning when the CPU is in use and nobody chose it.
var onGpu = SetupCommand.DemoResult.SttBackend!;
var noBackend = SttBackend.OnCpu(SttBackend.Auto, SttBackend.NotDownloaded);
// The choices on a machine with a GPU and without Docker.
ModelChoices DemoChoices(bool backendHere) => new("whisper", "small.en",
    [
        new("tiny.en", "fastest, gets the most words wrong", false, false, "download", 74),
        new("base.en", "quick even on a CPU, some words wrong", false, false, "download", 141),
        new("small.en", "good; quick on a GPU, seconds on a CPU", true, true, null, 465),
        new("medium.en", "better with accents and noise, for a GPU", false, false, "download", 1462),
        new("large-v3-turbo", "nearly the best, for a GPU", false, true, null, 1549),
        new("large-v3", "the best and the slowest, for a strong GPU", false, false, "download", 2951),
    ],
    SttBackend.Auto, backendHere ? SetupCommand.DemoResult.SttBackend : SttBackend.OnCpu(SttBackend.Auto, SttBackend.NotDownloaded), false,
    [
        new(SttBackend.Auto, "the GPU when there is one, else the CPU", true, true),
        new(SttBackend.Vulkan, "as auto, but downloads the backend even with no GPU", false, backendHere, backendHere ? null : "download", 35),
        new(SttBackend.Cpu, "never the GPU, which leaves it to other programs", false, true),
    ],
    ["phonon-server", "phonon", "kokoro"],
    [
        new("phonon-server", "Phonon in Docker, starts speaking soonest", true, false, "Docker"),
        new("phonon", "Phonon without Docker, a little slower to start", true, backendHere, backendHere ? null : "download"),
        new("kokoro", "runs on any machine, slowest to start speaking", true, backendHere, backendHere ? null : "download"),
        new("openai", "an OpenAI-compatible speech server of yours", false, false, "tts.openAi.endpoint"),
    ]);
ModelChoices ChoicesWith(SttBackendStatus status, bool backendHere) => DemoChoices(backendHere) with { Now = status, Running = true };
var modelGet = ModelScreen.Choices(color, ChoicesWith(onGpu, backendHere: true));
var modelGetCpu = ModelScreen.Choices(color, ChoicesWith(noBackend, backendHere: false));
List<Line> Questions(params string[] answers)
{
    var c = ChoicesWith(onGpu, backendHere: true);
    var rows = new List<Line>();
    void Ask(string title, string about, IReadOnlyList<Choice> choices, string current, string answer, IReadOnlyList<string>? order = null)
    {
        rows.AddRange([new Line(), .. ModelScreen.Question(color, title, about, choices, current, order)]);
        rows.Add(ModelScreen.Prompt(choices.Count, current).Add(answer));
    }
    Ask("Speech to text model", "Bigger models get more words right and take longer.", c.Models, c.Model, answers[0]);
    Ask("Where it runs", ModelScreen.NowText(onGpu, running: false), c.Backends, c.Backend, answers[1]);
    Ask("Voice", "The first engine that works speaks. Which one goes first?", c.Engines, c.Voices[0], answers[2], c.Voices);
    return rows;
}
var modelPatch = new List<Line> { new(new Seg("$ bspeak model patch", Theme.Muted)) };
modelPatch.AddRange([.. Questions("5", "", "3"), new Line(), .. ModelScreen.Patched(color, new ModelPatched(
    [new("stt.model", "small.en", "large-v3-turbo"), new("tts.providers", "phonon-server, phonon, kokoro", "kokoro, phonon-server, phonon")], true, [],
    "The running host keeps its old settings until it restarts: `bspeak host delete`.", ChoicesWith(onGpu, true)))]);
var onCpu = SetupCommand.DemoResult with { WhisperRuntime = "Cpu", SttMs = 3660, SttBackend = SttBackend.OnCpu(SttBackend.Auto, SttBackend.DownloadFailed, "No such host is known. (api.nuget.org:443)") };
var setupCpu = SetupTop(2);
setupCpu.AddRange([SetupScreen.DownloadFailed(color, setupModels[2].Name), .. SetupTop(7).Skip(setupCpu.Count + 1), SetupScreen.Total(7, 6, 878L << 20), new Line(), .. SelfTestSteps(heard: true)]);
setupCpu.AddRange([.. SetupScreen.Result(color, onCpu), .. SetupScreen.Backend(color, onCpu), new Line(), .. ReadyAfterSetup(onCpu)]);

// The commands a person runs, as they look at a terminal, with their empty and error cases.
var now = DateTimeOffset.Parse("2026-12-18T10:42:00-06:00");
JsonNode HostJson(bool shared, string audio, string? error, string listening, params string[] people) => HostOn(onGpu, shared, audio, error, listening, people);
JsonNode HostOn(SttBackendStatus stt, bool shared, string audio, string? error, string listening, params string[] people) => JsonNode.Parse($$"""
    {
      "version": "0.4.0", "pid": 4242, "startedAt": "2026-12-18T10:30:00-06:00", "profile": "/home/you/.bspeak", "update": null,
      "audio": { "state": "{{audio}}", "error": {{(error is null ? "null" : JsonValue.Create(error)!.ToJsonString())}}, "input": {{(audio == "ready" ? "\"Microphone (Yeti Classic)\"" : "null")}},
                 "output": {{(audio == "ready" ? "\"Headset Earphone (CORSAIR VIRTUOSO Wireless Gaming Headset)\"" : "null")}},
                 "stt": "whisper small.en", "tts": {{(audio == "ready" ? "\"phonon\"" : "\"not started (will try phonon-server, then phonon, then kokoro)\"")}}, "ttsSkipped": [], "recording": null, "floor": null,
                 "sttBackend": {{(audio == "off" ? "null" : Profile.ToJson(stt))}} },
      "room": { "participants": [{{string.Join(",", people.Select(p => $$"""{ "name": "{{p}}", "voice": "Miles", "lastSeen": "2026-12-18T16:41:00Z", "waiting": true }"""))}}],
                "listening": {{listening}}, "mode": "always", "wakeWord": null, "turns": "open", "hands": [] },
      "network": { "enabled": {{(shared ? "true" : "false")}}, "name": "Studio", "port": {{(shared ? 47474 : 0)}}, "addresses": [{{(shared ? "\"192.168.1.20\", \"10.0.0.5\"" : "")}}] }
    }
    """)!;
var hostShared = Screens.Host(color, HostJson(true, "ready", null, "true", "Atlas", "Nova", "Orion"), null, now);
var hostLocal = Screens.Host(color, HostJson(false, "off", null, "true", "Atlas"), null, now);
var hostFailed = Screens.Host(color, HostJson(false, "failed", "No input device matches 'Blue Yeti'. Run: bspeak device list", "true"), null, now);
var hostCpu = Screens.Host(color, HostOn(noBackend, false, "ready", null, "true", "Atlas"), null, now);
var hostPatched = new List<Line> { new(new Seg("$ bspeak host patch --network on", Theme.Muted)) };
hostPatched.AddRange(Screens.HostPatched(color, HostJson(true, "ready", null, "true")));
hostPatched.AddRange([new Line(), new(new Seg("$ bspeak host patch --network off", Theme.Muted))]);
hostPatched.AddRange(Screens.HostPatched(color, HostJson(false, "ready", null, "true")));
hostPatched.AddRange([new Line(), new(new Seg("$ bspeak host delete", Theme.Muted))]);
hostPatched.AddRange(Screens.HostStopped(color, true, 4242));
var hostNone = new List<Line> { new(new Seg("$ bspeak host get", Theme.Muted)) };
hostNone.AddRange(Screens.HostNotRunning(color));
hostNone.AddRange([new Line(), new(new Seg("$ bspeak host delete", Theme.Muted))]);
hostNone.AddRange(Screens.HostStopped(color, false, null));

var rooms = Screens.Rooms(color,
[
    new DiscoveredRoom("Studio", "192.168.1.20", 47474, "0.4.0", 3) { OtherAddresses = ["10.0.0.5"] },
    new DiscoveredRoom("Desk", "192.168.1.31", 47474, "0.3.2", 0),
], 2, 47474);
var noRooms = Screens.Rooms(color, [], 2, 47474);
var version = Screens.Version(color, "0.4.0", "stable", true, "release", "linux-x64", "/home/you/.local/share/bspeak/bin/", "0.5.0");
var config = Screens.Config(color, "/home/you/.bspeak/config.json",
[
    ("host.network", "true"), ("room.name", "\"Studio\""), ("audio.inputDevice", "\"Yeti\""), ("audio.endOfTurnSilenceMs", "900"),
    ("stt.provider", "\"openai\""), ("stt.apiKey", "(set, not shown)"), ("updates.channel", "\"edge\""),
]);
Screens.Device[] deviceList =
[
    new(1, "Microphone (Yeti Classic)", true, false, true, false),
    new(2, "Headset Microphone (CORSAIR VIRTUOSO Wireless Gaming Headset)", true, false, false, false),
    new(3, "Microphone (Steam Streaming Microphone)", true, false, false, false),
    new(5, "Headset Earphone (CORSAIR VIRTUOSO Wireless Gaming Headset)", false, true, false, true),
    new(6, "LG ULTRAGEAR (NVIDIA High Definition Audio)", false, true, false, false),
    new(7, "Speakers (Yeti Classic)", false, true, false, false),
];
var devices = Screens.Devices(color, deviceList, true, "Yeti", 1, "default", 5);
var devicesMissing = Screens.Devices(color, deviceList, true, "Blue Snowball", null, "default", 5);
var models = Screens.Models(color,
[
    new("voice activity (Silero)", true, 2_327_524), new("speech to text (Whisper small.en)", true, 487_601_967), new("GPU backend (Whisper Vulkan 1.9.1)", true, 59_985_408),
    new("text to speech runner (Gradium ptts 0.7.1)", false, 0), new("text to speech (Phonon 31M English)", false, 0),
    new("text to speech (Kokoro fp32)", true, 325_532_232), new("end of turn (Smart Turn v3.2)", true, 8_757_193),
], "/home/you/.bspeak/models", onGpu);
var voices = Screens.Voices(color, JsonNode.Parse("""
    { "provider": "phonon", "voices": [ { "name": "Miles", "usedBy": "Atlas" }, { "name": "Harper", "usedBy": "Nova" }, { "name": "Easton", "usedBy": null },
      { "name": "Maeve", "usedBy": null }, { "name": "Preston", "usedBy": null }, { "name": "Hadley", "usedBy": null } ] }
    """)!);
var states = new List<Line>();
void Run(string command, List<Line> lines) { states.Add(new Line(new Seg($"$ {command}", Theme.Muted))); states.AddRange(lines); states.Add(new Line()); }
Run("bspeak volume put 60", Screens.Volume(color, JsonNode.Parse("""{ "volume": 60 }""")!, changed: true));
Run("bspeak listening get", Screens.Listening(color, JsonNode.Parse("""{ "listening": true, "mode": "always", "wakeWord": null }""")!, changed: false));
Run("bspeak listening patch --mode wake-word --wake-word atlas", Screens.Listening(color, JsonNode.Parse("""{ "listening": true, "mode": "wake-word", "wakeWord": "atlas" }""")!, changed: true));
Run("bspeak listening put off", Screens.Listening(color, JsonNode.Parse("""{ "listening": false, "mode": "always", "wakeWord": null }""")!, changed: true));
Run("bspeak turns get", Screens.Turns(color, JsonNode.Parse("""
    { "mode": "hands-up", "hands": [ { "speechId": "s3", "participant": "Nova", "text": "One thing on the schema before you merge." },
                                     { "speechId": "s4", "participant": "Orion", "text": "The build is green on my side." } ] }
    """)!, changed: false));
Run("bspeak turns call", Screens.Called(color, JsonNode.Parse("""{ "id": "s3", "participant": "Nova", "text": "One thing on the schema before you merge." }""")!));
states.RemoveAt(states.Count - 1);
var skill = Screens.SkillInstalled(color, "/home/you/.claude/skills/b-speak", claude: true);
var errors = new List<Line>();
void Err(string command, List<Line> lines) { errors.Add(new Line(new Seg($"$ {command}", Theme.Muted))); errors.AddRange(lines); errors.Add(new Line()); }
Err("bspeak volume put 200", Screens.UsageError(color, "Volume is a number from 0 to 100, or up or down.", "volume"));
Err("bspeak turns call", Screens.HostError(color, JsonNode.Parse("""{ "error": { "code": "no-hands", "message": "Nobody has a hand up." } }""")));
Err("bspeak host post --no-audio", Layout.Failed(color, "The host is already running with audio on, and --no-audio applies only when a host starts. To restart it without audio: bspeak host delete, then bspeak host post --no-audio."));
Err("bspeak --room Studio host get", Layout.Failed(color, "No b-speak room answered for 'Studio'. Tried: discovery: no rooms answered within 2 s. Check that the room is shared on the network (on that machine: bspeak host patch --network on) and that its firewall allows TCP 47474 (and UDP 47474 for discovery)."));
Err("bspeak skill install --claude", Screens.SkillFailed(color, "This build has no bundled skill (/home/you/src/b-speak/bin/skill/b-speak)."));
errors.RemoveAt(errors.Count - 1);

var surfaces = new (string Name, List<Line> Lines, int Columns)[]
{
    ("host-get", hostShared, 80),
    ("host-get-local", hostLocal, 80),
    ("host-get-audio-failed", hostFailed, 80),
    ("host-get-cpu", hostCpu, 80),
    ("host-patch", hostPatched, 80),
    ("host-not-running", hostNone, 80),
    ("room-list", rooms, 80),
    ("room-list-empty", noRooms, 80),
    ("version", version, 80),
    ("config-get", config, 80),
    ("device-list", devices, 80),
    ("device-list-missing", devicesMissing, 80),
    ("model-list", models, 80),
    ("model-get", modelGet, 80),
    ("model-get-cpu", modelGetCpu, 80),
    ("model-patch", modelPatch, 80),
    ("voice-list", voices, 80),
    ("settings", states, 80),
    ("skill-install", skill, 80),
    ("errors", errors, 80),
    ("setup-ready", setupReady, 80),
    ("setup-cpu", setupCpu, 80),
    ("setup-downloading", setupDownloading, 80),
    ("setup-download-failed", setupFailed, 80),
    ("selftest-done", selftestDone, 80),
    ("selftest-failed", selftestFailed, 80),
    ("update-progress", updating, 80),
    ("update-done", done, 80),
    ("update-failed", failed, 80),
    ("update-check-available", UpdateScreen.Available(color, demo, notes), 80),
    ("update-check-up-to-date", upToDate, 80),
    ("update-source", source, 84),
    ("welcome-updated", updatedWelcome, 80),
    ("welcome", Welcome.Render(color, Version, Seed, new RoomSummary(true, Agents: ["Atlas", "Nova", "Orion"])), 80),
    ("help", Help.Root(color, Version, Seed), 80),
    ("help-speech", Help.Page(Help.Find("speech")!, color), 80),
    ("room-tui", Frame(38, 100, 30), 100),
    ("room-tui-interrupted", Frame(17.4, 100, 24), 100),
    ("room-tui-remote", Frame(61, 100, 24), 100),
    ("room-tui-cpu", RoomOnCpu(), 100),
    ("room-tui-narrow", Frame(36, 60, 24), 60),
    ("progress", progress, 80),
};

foreach (var (name, lines, columns) in surfaces)
    foreach (var (bg, theme) in new[] { ("dark", Palette.Dark), ("light", Palette.Light) })
        File.WriteAllText(Path.Combine(dir, $"{name}-{bg}.svg"), Svg.Render(lines.Select(l => Ansi.Render(l, color)), columns, theme));

// The ASCII fallback, as the classic Windows console shows it.
File.WriteAllText(Path.Combine(dir, "room-tui-ascii-dark.svg"), Svg.Render(Frame(38, 100, 30, Glyphs.Ascii).Select(l => Ansi.Render(l, ascii)), 100, Palette.Dark));
Console.WriteLine($"Wrote previews to {Path.GetFullPath(dir)}");

static List<Line> RoomOnCpu()
{
    var screen = RoomDemo.At(38, TimeZoneInfo.Utc);
    var status = new JsonObject { ["audio"] = new JsonObject { ["state"] = "ready", ["sttBackend"] = JsonNode.Parse(Profile.ToJson(SttBackend.OnCpu(SttBackend.Auto, SttBackend.NotDownloaded))) } };
    using var doc = JsonDocument.Parse(status.ToJsonString());
    screen.Sync(doc.RootElement);
    return screen.Render(RoomDemo.Start.AddSeconds(38), 100, 24, Glyphs.Unicode);
}

static List<Line> Frame(double at, int width, int height, Glyphs? glyphs = null) =>
    RoomDemo.At(at, TimeZoneInfo.Utc).Render(RoomDemo.Start.AddSeconds(at), width, height, glyphs ?? Glyphs.Unicode);

/// <summary>What a captured terminal run leaves on screen: each row keeps what follows its last carriage return.</summary>
static class Capture
{
    public static IEnumerable<string> FinalScreen(string stream) =>
        stream.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
            .Select(row => row.Split('\r')[^1].Replace("\x1b[K", ""));
}

sealed record Palette(string Background, string Foreground)
{
    public static readonly Palette Dark = new("#15191d", "#d5dbe1");
    public static readonly Palette Light = new("#fbfbf8", "#1f2328");
}

/// <summary>
/// Draws ANSI text as an SVG terminal: it reads the escape codes (24-bit color and bold), puts text in fixed cells,
/// and draws the level glyphs (the mark, meters and bars) as exact rectangles, so they look as they do in a
/// terminal whatever font the viewer has.
/// </summary>
static class Svg
{
    private const double Cell = 8.4, Row = 18, Pad = 14, FontSize = 14;

    public static string Render(IEnumerable<string> ansiLines, int columns, Palette palette)
    {
        var lines = ansiLines.ToList();
        var width = columns * Cell + 2 * Pad;
        var height = lines.Count * Row + 2 * Pad;
        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width:0}\" height=\"{height:0}\" viewBox=\"0 0 {width:0.#} {height:0.#}\">\n");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"100%\" height=\"100%\" rx=\"8\" fill=\"{palette.Background}\"/>\n");
        svg.Append(CultureInfo.InvariantCulture, $"<g font-family=\"Cascadia Mono, Consolas, Menlo, monospace\" font-size=\"{FontSize}\" xml:space=\"preserve\">\n");
        for (var r = 0; r < lines.Count; r++)
        {
            var top = Pad + r * Row;
            var col = 0;
            var runStart = 0;
            string? fg = null;
            var bold = false;
            var run = new StringBuilder();

            void Flush()
            {
                var text = run.ToString();
                // Padding is left out and each stretch of words is pinned to its cells, so neither the font's own width
                // nor a viewer that collapses spaces can move it.
                foreach (System.Text.RegularExpressions.Match words in System.Text.RegularExpressions.Regex.Matches(text, @"\S+( \S+)*"))
                    svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{Pad + (runStart + words.Index) * Cell:0.##}\" y=\"{top + Row * 0.75:0.##}\" textLength=\"{words.Length * Cell:0.##}\" lengthAdjust=\"spacingAndGlyphs\" fill=\"{fg ?? palette.Foreground}\"{(bold ? " font-weight=\"700\"" : "")}>{SecurityElement.Escape(words.Value)}</text>\n");
                run.Clear();
                runStart = col;
            }

            var line = lines[r];
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '\x1b' && i + 1 < line.Length && line[i + 1] == '[')
                {
                    var end = line.IndexOf('m', i);
                    Flush();
                    var codes = line[(i + 2)..end].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                    for (var c = 0; c < codes.Length; c++)
                    {
                        if (codes[c] == 0) { fg = null; bold = false; }
                        else if (codes[c] == 1) bold = true;
                        else if (codes[c] == 38 && codes[c + 1] == 2) { fg = $"#{codes[c + 2]:x2}{codes[c + 3]:x2}{codes[c + 4]:x2}"; c += 4; }
                    }
                    i = end;
                    continue;
                }
                var ch = line[i];
                var level = ch is >= '▁' and <= '█' ? ch - '▀' : 0;
                if (level > 0)
                {
                    Flush();
                    var h = Row * level / 8.0;
                    svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{Pad + col * Cell:0.##}\" y=\"{top + Row - h:0.##}\" width=\"{Cell + 0.05:0.##}\" height=\"{h + 0.05:0.##}\" fill=\"{fg ?? palette.Foreground}\"/>\n");
                    col++;
                    runStart = col;
                    continue;
                }
                if (run.Length == 0) runStart = col;
                run.Append(ch);
                col++;
            }
            Flush();
        }
        svg.Append("</g>\n</svg>\n");
        return svg.ToString();
    }
}
