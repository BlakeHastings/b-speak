using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using BSpeak.Host;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;

namespace BSpeak.Cli;

public static class ExitCodes
{
    public const int Ok = 0, Rule = 1, Usage = 2, TimedOut = 3, NotFound = 4, HostUnavailable = 5;
}

public sealed class UsageException(string message) : Exception(message);
public sealed class HostUnavailableException(string message) : Exception(message);

public static class Json
{
    /// <summary><see cref="Profile.Json"/>, knowing the CLI's own types (<see cref="CliJson"/>) as well as the host's.</summary>
    internal static readonly JsonSerializerOptions Options = new(Profile.Json)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(CliJson.Default, Profile.Json.TypeInfoResolver!),
    };

    public static string Pretty(string body)
    {
        try { return JsonNode.Parse(body)?.ToJsonString(Profile.Json) ?? body; }
        catch (JsonException) { return body; }
    }

    /// <summary>Prints <paramref name="value"/> as the CLI prints JSON. Its type must be in <see cref="CliJson"/> or the host's metadata.</summary>
    public static string Of<T>(T value) => JsonSerializer.Serialize(value, Json.Options.Info<T>());

    public static string Error(string code, string message) => Of(new ErrorResponse(new ErrorBody(code, message)));
}

/// <summary>Parsed command line: <c>bspeak &lt;resource&gt; &lt;verb&gt; [positional...] [--option value] [--flag]</c>.</summary>
public sealed class Args
{
    private static readonly HashSet<string> Flags = ["wait", "for-you", "no-audio", "background", "help", "play", "claude", "version", "once", "network", "demo", "json", "yes", "fail", "foreground"];

    public List<string> Positional { get; } = [];
    public Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static Args Parse(string[] args)
    {
        var result = new Args();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--"))
            {
                var name = a[2..];
                var eq = name.IndexOf('=');
                if (eq >= 0) result.Options[name[..eq]] = name[(eq + 1)..];
                else if (Flags.Contains(name)) result.Options[name] = "true";
                else if (i + 1 < args.Length) result.Options[name] = args[++i];
                else throw new UsageException($"--{name} needs a value.");
            }
            else result.Positional.Add(a);
        }
        return result;
    }

    public string? Get(string name) => Options.GetValueOrDefault(name);
    public bool Has(string name) => Options.ContainsKey(name);

    public int? Int(string name) => Get(name) is { } v
        ? int.TryParse(v, out var n) ? n : throw new UsageException($"--{name} must be a number.")
        : null;

    public string Require(int index, string what) =>
        Positional.Count > index ? Positional[index] : throw new UsageException($"Missing {what}.");

    /// <summary>The participant this command acts as: --as, or the BSPEAK_AS environment variable.</summary>
    public string As => Get("as") ?? Environment.GetEnvironmentVariable("BSPEAK_AS")
        ?? throw new UsageException("Say who you are with --as <Name> (the name participant post gave you).");
}

/// <summary>
/// Every command this build has: each resource and the verbs it takes. A command line is checked against it before
/// anything runs, so a typo or a command from a newer release never starts the host.
/// </summary>
public static class Commands
{
    /// <summary>Resources whose first word is the whole command: whatever follows is not a verb.</summary>
    private static readonly HashSet<string> NoVerb = ["serve", "setup", "selftest", "version"];

    /// <summary>The verbs each resource takes, in the order the help lists them. An empty verb means none at all.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Verbs = new Dictionary<string, string[]>
    {
        ["host"] = ["post", "patch", "get", "delete"],
        ["room"] = ["tui", "list"],
        ["update"] = ["", "check"],
        ["config"] = ["get"],
        ["device"] = ["list"],
        ["volume"] = ["get", "put"],
        ["listening"] = ["get", "put", "patch"],
        ["turns"] = ["get", "put", "call"],
        ["model"] = ["list", "get", "patch", "pull"],
        ["voice"] = ["list"],
        ["skill"] = ["install"],
        ["brief"] = ["get"],
        ["participant"] = ["post", "list", "patch", "delete"],
        ["utterance"] = ["list", "post"],
        ["inbox"] = ["list"],
        ["handoff"] = ["post", "list", "get", "patch"],
        ["speech"] = ["post", "get", "list", "patch", "delete"],
        ["event"] = ["list"],
    };

    public static bool Exists(string resource) => NoVerb.Contains(resource) || Verbs.ContainsKey(resource);

    /// <summary>Throws a <see cref="UsageException"/> unless this build has the command.</summary>
    public static void Check(string resource, string verb)
    {
        if (NoVerb.Contains(resource)) return;
        const string newer = "If it is from a newer b-speak, bspeak update check says whether one is out.";
        if (!Verbs.TryGetValue(resource, out var verbs))
        {
            if (Closest(resource, NoVerb.Concat(Verbs.Keys)) is not { } meant)
                throw new UsageException($"Unknown command '{resource}'.\n{newer}");
            var typed = verb == "" ? resource : $"{resource} {verb}";
            throw new UsageException($"Unknown command '{typed}'. Did you mean 'bspeak {Suggest(meant, verb)}'?");
        }
        if (verbs.Contains(verb)) return;
        var named = verbs.Where(v => v != "").ToArray();
        var list = named.Length == 1 ? named[0] : $"{string.Join(", ", named[..^1])} or {named[^1]}";
        var takes = verbs.Contains("") ? $"{resource} takes {list}, or nothing after it." : $"{resource} takes {list}.";
        if (verb == "") throw new UsageException($"'{resource}' needs one more word. {takes}");
        if (Closest(verb, named) is { } close)
            throw new UsageException($"Unknown command '{resource} {verb}'. Did you mean 'bspeak {resource} {close}'?");
        throw new UsageException($"Unknown command '{resource} {verb}'. {takes}\n{newer}");
    }

    /// <summary>The command to suggest for a resource that was mistyped: with the verb as typed, or its closest match.</summary>
    private static string Suggest(string resource, string verb)
    {
        if (NoVerb.Contains(resource) || verb == "") return resource;
        var verbs = Verbs[resource];
        if (verbs.Contains(verb)) return $"{resource} {verb}";
        return Closest(verb, verbs.Where(v => v != "")) is { } close ? $"{resource} {close}" : resource;
    }

    /// <summary>The one candidate within a typo of <paramref name="word"/>, or null when none is, or two are equally close.</summary>
    internal static string? Closest(string word, IEnumerable<string> candidates)
    {
        var lower = word.ToLowerInvariant();
        var allowed = lower.Length <= 4 ? 1 : 2;
        var ranked = candidates.Select(c => (Name: c, Distance: Distance(lower, c))).Where(c => c.Distance <= allowed).OrderBy(c => c.Distance).ToList();
        if (ranked.Count == 0 || (ranked.Count > 1 && ranked[1].Distance == ranked[0].Distance)) return null;
        return ranked[0].Name;
    }

    /// <summary>Edits between two words: insertions, deletions, substitutions, and swapping two neighbors.</summary>
    internal static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}

public static class Cli
{
    public static async Task<int> RunAsync(string[] argv)
    {
        Updates.CleanUpOldFiles();
        var args = Args.Parse(argv);
        if (args.Positional.Count == 0 && args.Has("version")) args.Positional.Add("version");
        if (await Ui.HelpCommand.TryRunAsync(args) is { } shown) return shown;

        var resource = args.Positional[0];
        var verb = args.Positional.Count > 1 ? args.Positional[1] : "";
        Commands.Check(resource, verb); // before anything can start the host
        var person = Ui.Screens.ForPerson(args); // a screen instead of JSON
        Ui.HostScreen? Show(Ui.HostScreen screen) => person ? screen : null;
        switch (resource)
        {
            case "serve": // the old name for host post --foreground, kept so habits and scripts keep working
                return await HostPostAsync(args, foreground: true);
            case "host" when verb == "post":
                return await HostPostAsync(args, foreground: args.Has("foreground"), person ? PersonOutput.Host : null);
            case "model":
                return await ModelAsync(verb, args, person);
            case "version" when person:
                return PersonOutput.Version();
            case "version":
                Console.WriteLine(Json.Of(new VersionOutput(Updates.CurrentVersion, Updates.Platform, Updates.InstallMethod, AppContext.BaseDirectory)));
                return ExitCodes.Ok;
            case "update" when args.Has("demo"):
                return await UpdateCommand.DemoAsync(args.Has("fail"), args.Has("yes"));
            case "update" when UpdateCommand.ForPerson(args) && verb is "" or "check":
                return verb == "check" ? await UpdateCommand.ForThisMachine().CheckAsync() : await UpdateCommand.ForThisMachine().RunAsync(args.Has("yes"));
            case "update":
                return await UpdateJsonAsync(verb);
            case "skill" when verb == "install":
                return SkillInstall(args, person);
            case "setup" when args.Has("demo"):
                return await SetupCommand.DemoAsync(args.Has("fail"));
            case "setup" when SetupCommand.ForPerson(args):
                return await SetupCommand.ForThisMachine(args.Has("play"), ask: Picker.CanAsk(args)).SetupAsync();
            case "setup":
                return await SetupAsync(args);
            case "selftest" when args.Get("dump") is null && SetupCommand.ForPerson(args):
                return await SetupCommand.ForThisMachine(args.Has("play"), args.Get("provider")).SelfTestAsync();
            case "selftest":
                return await SelfTest.ReportFailuresAsync(() => args.Get("dump") is { } dumpDir ? SelfTest.DumpAsync(dumpDir, args.Get("provider")) : SelfTest.RunAsync(args.Has("play"), args.Get("provider")));
            case "device" when verb == "list" && person:
                return PersonOutput.Devices();
            case "device" when verb == "list":
                Console.WriteLine(Json.Of(PortAudioSystem.List()));
                return ExitCodes.Ok;
            case "config" when verb == "get" && person:
                return PersonOutput.Config();
            case "config" when verb == "get":
                Console.WriteLine(Json.Of(new ConfigOutput(Profile.ConfigPath, Profile.LoadConfig())));
                return ExitCodes.Ok;
            case "room" when verb == "list":
                return await RoomListAsync(args, person);
            case "room" when verb == "tui" && args.Has("demo"):
                return args.Has("once") ? Tui.RoomTui.DemoOnce(double.TryParse(args.Get("at"), out var at) ? at : 38) : await Tui.RoomTui.DemoAsync();
        }

        HostClient.Target = TargetOf(args);
        switch (resource)
        {
            case "host" when verb == "delete" && HostClient.Target is not null:
                return await (await HostClient.ConnectAsync()).SendAsync(HttpMethod.Delete, "/api/host", null, Show((caps, _) => Ui.Screens.HostStopped(caps, true, null)));
            case "host" when verb == "delete":
                return await StopHostAsync(person);
            case "host" when verb == "get" && person && HostClient.Target is null && await HostClient.TryExistingAsync() is null:
                return PersonOutput.HostNotRunning(); // a person asking for the status does not start a host
            case "room" when verb == "tui":
                return args.Has("once") ? await Tui.RoomTui.OnceAsync() : await Tui.RoomTui.RunAsync();
        }

        // Every argument is read and checked here, before anything can start the host: a value the command cannot use
        // (volume put 200, turns put sideways, a missing --as) is refused with no host left running.
        HostCall call = (resource, verb) switch
        {
            ("brief", "get") => c => c.TextAsync($"/api/brief{Query(("as", args.Get("as") ?? Environment.GetEnvironmentVariable("BSPEAK_AS")), ("client", Updates.CurrentVersion))}"),
            ("participant", "post") => Send(HttpMethod.Post, "/api/participants", new JoinRequest(args.Get("name") ?? (args.Positional.Count > 2 ? args.Positional[2] : null))),
            ("participant", "patch") => Send(HttpMethod.Patch, $"/api/participants/{Uri.EscapeDataString(args.Require(2, "participant name"))}", new ParticipantPatch(args.Get("voice") ?? throw new UsageException("Pass --voice <voice>. List them with: bspeak voice list"))),
            ("voice", "list") => Send(HttpMethod.Get, "/api/voices", null, Show(Ui.Screens.Voices)),
            ("volume", "get") => Send(HttpMethod.Get, "/api/volume", null, Show((c, b) => Ui.Screens.Volume(c, b, changed: false))),
            ("volume", "put") => Send(HttpMethod.Put, "/api/volume", VolumeBody(args.Require(2, "a volume from 0 to 100, or up or down")), Show((c, b) => Ui.Screens.Volume(c, b, changed: true))),
            ("participant", "list") => Send(HttpMethod.Get, "/api/participants"),
            ("participant", "delete") => Send(HttpMethod.Delete, $"/api/participants/{Uri.EscapeDataString(args.Require(2, "participant name"))}"),
            ("utterance", "list") => Utterances(args),
            ("utterance", "post") => Send(HttpMethod.Post, "/api/utterances", new UtteranceRequest(args.Require(2, "what to say, in quotes"))),
            ("speech", "post") => Speak(args),
            ("speech", "get") => SpeechGet(args.Require(2, "speech id"), args),
            ("speech", "list") => Send(HttpMethod.Get, $"/api/speech{Query(("as", args.Get("as")))}"),
            ("speech", "patch") => Send(HttpMethod.Patch, $"/api/speech/{Uri.EscapeDataString(args.Require(2, "speech id"))}", new SpeechPatch(args.As, args.Require(3, "what to say instead, in quotes"))),
            ("turns", "get") => Send(HttpMethod.Get, "/api/turns", null, Show((c, b) => Ui.Screens.Turns(c, b, changed: false))),
            ("turns", "put") => Send(HttpMethod.Put, "/api/turns", new TurnsBody(TurnMode(args.Require(2, "open or hands-up")), args.Get("as")), Show((c, b) => Ui.Screens.Turns(c, b, changed: true))),
            ("turns", "call") => Send(HttpMethod.Post, "/api/turns/call", new CallOnRequest(args.Positional.Count > 2 ? args.Positional[2] : null, args.Get("as")), Show(Ui.Screens.Called)),
            ("speech", "delete") => Send(HttpMethod.Delete, $"/api/speech/{Uri.EscapeDataString(args.Require(2, "speech id"))}{Query(("as", args.As))}"),
            ("listening", "get") => Send(HttpMethod.Get, "/api/listening", null, Show((c, b) => Ui.Screens.Listening(c, b, changed: false))),
            ("listening", "put") => Send(HttpMethod.Put, "/api/listening", new ListeningRequest(OnOff(args.Require(2, "on or off")), args.Get("as")), Show((c, b) => Ui.Screens.Listening(c, b, changed: true))),
            ("listening", "patch") => Send(HttpMethod.Patch, "/api/listening", new ListeningModeBody(ListenMode(args.Get("mode") ?? throw new UsageException("--mode is required.")), args.Get("wake-word")), Show((c, b) => Ui.Screens.Listening(c, b, changed: true))),
            ("event", "list") => Events(args),
            ("inbox", "list") => Inbox(args),
            ("handoff", "post") => Send(HttpMethod.Post, "/api/handoffs", new HandoffRequest(args.As, args.Require(2, "what needs doing, in quotes"), args.Int("utterance"))),
            ("handoff", "list") => Handoffs(args),
            ("handoff", "get") => Send(HttpMethod.Get, $"/api/handoffs/{Uri.EscapeDataString(args.Require(2, "handoff id"))}"),
            ("handoff", "patch") => Send(HttpMethod.Patch, $"/api/handoffs/{Uri.EscapeDataString(args.Require(2, "handoff id"))}",
                new HandoffPatchBody(args.Get("status") ?? throw new UsageException("--status working|done|failed is required."), args.Get("note"), args.Get("by"))),
            ("host", "get") => Send(HttpMethod.Get, "/api/host", null, Show(PersonOutput.Host)),
            ("host", "patch") => Send(HttpMethod.Patch, "/api/host", HostPatchBody(args), Show(Ui.Screens.HostPatched)),
            _ => throw new UsageException($"Unknown command '{resource} {verb}'."),
        };
        return await call(await HostClient.ConnectAsync());
    }

    /// <summary>A command for the host with its arguments already checked: all it needs is a host to send them to.</summary>
    private delegate Task<int> HostCall(HostClient client);

    private static HostCall Send(HttpMethod method, string path, object? body = null, Ui.HostScreen? screen = null) =>
        client => client.SendAsync(method, path, body, screen);

    /// <summary>
    /// The room this command goes to: <c>--room</c>, then <c>BSPEAK_ROOM</c>, then <c>client.room</c> in config.json.
    /// Null means this machine's own host. <c>local</c> (or an empty value) overrides a room set further down the list.
    /// </summary>
    public static RoomTarget? TargetOf(Args args) => TargetOf(args.Get("room"), Environment.GetEnvironmentVariable("BSPEAK_ROOM"), ConfiguredRoom);

    // A config.json that does not parse is reported by the host when it starts; it should not block reaching it.
    private static string? ConfiguredRoom()
    {
        try { return Profile.LoadConfig().Client.Room; }
        catch (JsonException) { return null; }
    }

    public static RoomTarget? TargetOf(string? flag, string? env, Func<string?> config)
    {
        var value = flag ?? env ?? config();
        try { return RoomTarget.Parse(value); }
        catch (FormatException ex)
        {
            var from = flag is not null ? "--room" : env is not null ? "BSPEAK_ROOM" : "client.room in config.json";
            throw new UsageException($"{from}: {ex.Message}");
        }
    }

    private static async Task<int> RoomListAsync(Args args, bool person)
    {
        var seconds = args.Int("timeout") ?? 2;
        if (seconds is < 1 or > 30) throw new UsageException("--timeout is in seconds, from 1 to 30.");
        var discoveryPort = DiscoveryPortOf(args.Int("discovery-port"), ConfiguredDiscoveryPort);
        var rooms = await Discovery.QueryAsync(TimeSpan.FromSeconds(seconds), port: discoveryPort);
        if (person) return PersonOutput.Rooms(rooms, seconds, discoveryPort);
        Console.WriteLine(Json.Of(rooms));
        return ExitCodes.Ok;
    }

    internal static int ConfiguredDiscoveryPort()
    {
        try { return Profile.LoadConfig().Client.DiscoveryPort; }
        catch (JsonException) { return RoomNetwork.DiscoveryPort; }
    }

    /// <summary>
    /// The UDP port discovery queries go to: <c>--discovery-port</c>, then <c>client.discoveryPort</c> in
    /// config.json, which defaults to <see cref="RoomNetwork.DiscoveryPort"/>.
    /// </summary>
    public static int DiscoveryPortOf(int? flag, Func<int> config)
    {
        var port = flag ?? config();
        return RoomNetwork.IsPort(port)
            ? port
            : throw new UsageException($"{(flag is not null ? "--discovery-port" : "client.discoveryPort in config.json")} is {port}; it must be a UDP port from 1 to 65535.");
    }

    private static object VolumeBody(string value) => value.ToLowerInvariant() switch
    {
        "up" or "down" => new VolumeStepBody(value.ToLowerInvariant()),
        _ => int.TryParse(value.TrimEnd('%'), out var n) && n is >= 0 and <= 100 ? new VolumeLevelBody(n) : throw new UsageException("Volume is a number from 0 to 100, or up or down."),
    };

    private static string TurnMode(string value) => value.ToLowerInvariant() switch
    {
        "open" or "open-floor" => "open",
        "hands-up" or "hands" or "handsup" => "hands-up",
        _ => throw new UsageException("Use 'open' or 'hands-up'."),
    };

    private static string ListenMode(string value) => value.ToLowerInvariant() switch
    {
        "always" => "always",
        "wake-word" => "wake-word",
        _ => throw new UsageException("Use --mode always or --mode wake-word."),
    };

    private static bool OnOff(string value) => value.ToLowerInvariant() switch
    {
        "on" or "true" or "start" => true,
        "off" or "false" or "stop" => false,
        _ => throw new UsageException("Use 'on' or 'off'."),
    };

    /// <summary>
    /// <c>host post</c>: starts this machine's host, in the background unless <c>--foreground</c>, and prints its status
    /// as <c>host get</c> does. A host that is already running is left running: <c>--network</c> shares it, and an
    /// option it can no longer honor is refused rather than ignored. <c>serve</c> is the same with <c>--foreground</c>.
    /// </summary>
    private static async Task<int> HostPostAsync(Args args, bool foreground, Ui.HostScreen? screen = null)
    {
        var network = args.Get("network") is { } n && OnOff(n);
        var noAudio = args.Has("no-audio");
        var port = PortOf(args);
        if (Profile.ReadHostInfo() is { } info && await HostApp.IsAliveAsync(info.Port))
            return await HostAlreadyRunningAsync(HostClient.Local(info.Port), info.Port, network, noAudio, port, screen);
        if (foreground) return await HostApp.RunAsync(noAudio, port, quiet: args.Has("background"), forceNetwork: network);

        var client = await HostClient.StartAsync(noAudio, port, network);
        var (status, body) = await client.RawAsync(HttpMethod.Get, "/api/host");
        // Two starts at once: the other one may have won, without --network.
        if (status == HttpStatusCode.OK && network && JsonNode.Parse(body)?["network"]?["enabled"]?.GetValue<bool>() != true)
            return await client.SendAsync(HttpMethod.Patch, "/api/host", new NetworkPatchBody(true, port), screen);
        return client.Print(status, body, screen);
    }

    private static async Task<int> HostAlreadyRunningAsync(HostClient client, int localPort, bool network, bool noAudio, int? port, Ui.HostScreen? screen)
    {
        var (status, body) = await client.RawAsync(HttpMethod.Get, "/api/host");
        if (status != HttpStatusCode.OK) return client.Print(status, body, screen);
        var host = JsonNode.Parse(body)!;
        var shared = host["network"]?["enabled"]?.GetValue<bool>() == true;
        var sharedPort = host["network"]?["port"]?.GetValue<int>() ?? 0;
        var audioOff = host["audio"]?["state"]?.GetValue<string>() == "off";
        if (RunningHostConflict(audioOff, shared, sharedPort, localPort, network, noAudio, port) is { } conflict)
        {
            if (screen is not null) return PersonOutput.Refused(conflict);
            Console.WriteLine(Json.Error("host-already-running", conflict));
            return ExitCodes.Rule;
        }
        if (network && !shared) return await client.SendAsync(HttpMethod.Patch, "/api/host", new NetworkPatchBody(true, port), screen);
        return client.Print(status, body, screen);
    }

    /// <summary>
    /// Why <c>host post</c> cannot give a running host what it asked for, or null when it can. <c>--no-audio</c> and
    /// <c>--port</c> apply only when a host starts; <c>--network</c> can be honored at any time.
    /// </summary>
    internal static string? RunningHostConflict(bool audioOff, bool shared, int sharedPort, int localPort, bool network, bool noAudio, int? port)
    {
        if (noAudio && !audioOff)
            return "The host is already running with audio on, and --no-audio applies only when a host starts. To restart it without audio: bspeak host delete, then bspeak host post --no-audio.";
        if (port is not { } p || p == 0) return null;
        if (shared && p != sharedPort && p != localPort)
            return $"The host is already running, shared on port {sharedPort}. To share it on port {p} instead: bspeak host patch --network off, then bspeak host patch --network on --port {p}.";
        if (!shared && !network && p != localPort)
            return $"The host is already running on port {localPort}, and --port applies only when a host starts. To share it on port {p}: bspeak host patch --network on --port {p}. To restart it on port {p}: bspeak host delete, then bspeak host post --port {p}.";
        return null;
    }

    /// <summary><c>host patch --network on|off [--port &lt;n&gt;]</c>. A bare <c>--network</c> means on, as for host post.</summary>
    internal static NetworkPatchBody HostPatchBody(Args args)
    {
        if (!args.Has("network")) throw new UsageException("Say what to change: --network on or --network off.");
        var on = OnOff(args.Positional.Count > 2 ? args.Positional[2] : args.Get("network")!);
        var port = PortOf(args);
        if (!on && port is not null) throw new UsageException("--port goes with --network on.");
        return new NetworkPatchBody(on, port);
    }

    private static int? PortOf(Args args) => args.Int("port") is { } p
        ? p is >= 0 and <= 65535 ? p : throw new UsageException("--port must be a TCP port from 1 to 65535 (0 picks a free one).")
        : null;

    private static string Query(params (string Key, object? Value)[] pairs)
    {
        var parts = pairs.Where(p => p.Value is not null).Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value is bool b ? (b ? "true" : "false") : p.Value!.ToString()!)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }

    /// <summary>How long a <c>--wait</c> may take, in seconds: <c>--timeout</c>, read only when the command waits.</summary>
    private static int WaitSeconds(Args args, int fallback) => args.Has("wait") ? args.Int("timeout") ?? fallback : fallback;

    private static HostCall Utterances(Args args)
    {
        var who = args.As;
        var after = args.Int("after") ?? 0;
        var forYou = args.Has("for-you") ? true : (bool?)null;
        if (!args.Has("wait")) return Send(HttpMethod.Get, $"/api/utterances{Query(("as", who), ("after", after), ("forYou", forYou))}");
        var seconds = WaitSeconds(args, 1800);
        return async client =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var remaining = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
                var (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/utterances{Query(("as", who), ("after", after), ("forYou", forYou), ("wait", Math.Min(remaining, HostApp.MaxWait.TotalSeconds)))}");
                if (status != HttpStatusCode.OK) return client.Print(status, body);
                var batch = JsonNode.Parse(body)!;
                if (batch["utterances"]!.AsArray().Count > 0) return client.Print(status, body);
                if (DateTime.UtcNow >= deadline) { client.Print(status, body); return ExitCodes.TimedOut; }
            }
        };
    }

    private static HostCall Speak(Args args)
    {
        var body = new SpeechRequest(args.As, args.Require(2, "what to say, in quotes"), args.Int("reply-to"));
        if (!args.Has("wait")) return Send(HttpMethod.Post, "/api/speech", body);
        var seconds = WaitSeconds(args, 300);
        return async client =>
        {
            var (status, response) = await client.RawAsync(HttpMethod.Post, "/api/speech", body);
            if (status != HttpStatusCode.OK) return client.Print(status, response);
            // A raised hand waits for the user, maybe for minutes: return now rather than block the agent.
            if (JsonNode.Parse(response)?["handUp"]?.GetValue<bool>() == true) return client.Print(status, response);
            return await SpeechWaitAsync(client, JsonNode.Parse(response)!["id"]!.GetValue<string>(), seconds, response);
        };
    }

    private static HostCall SpeechGet(string id, Args args)
    {
        if (!args.Has("wait")) return Send(HttpMethod.Get, $"/api/speech/{Uri.EscapeDataString(id)}");
        var seconds = WaitSeconds(args, 300);
        return client => SpeechWaitAsync(client, id, seconds);
    }

    private static async Task<int> SpeechWaitAsync(HostClient client, string id, int seconds, string? first = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var body = first;
        var status = HttpStatusCode.OK;
        while (true)
        {
            if (body is not null && JsonNode.Parse(body)?["state"]?.GetValue<string>() is "finished" or "interrupted" or "withdrawn")
                return client.Print(status, body);
            if (DateTime.UtcNow >= deadline) { client.Print(status, body ?? "{}"); return ExitCodes.TimedOut; }
            (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/speech/{Uri.EscapeDataString(id)}?wait={HostApp.MaxWait.TotalSeconds}");
            if (status != HttpStatusCode.OK) return client.Print(status, body);
        }
    }

    private static HostCall Inbox(Args args)
    {
        var who = args.As;
        var start = args.Get("after") is { } a ? long.TryParse(a, out var n) ? n : throw new UsageException("--after must be a number.") : 0;
        if (!args.Has("wait")) return Send(HttpMethod.Get, $"/api/inbox{Query(("as", who), ("after", start))}");
        var seconds = WaitSeconds(args, 1800);
        return async client =>
        {
            var after = start;
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var remaining = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
                var (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/inbox{Query(("as", who), ("after", after), ("wait", Math.Min(remaining, HostApp.MaxWait.TotalSeconds)))}");
                if (status != HttpStatusCode.OK) return client.Print(status, body);
                var batch = JsonNode.Parse(body)!;
                if (batch["items"]!.AsArray().Count > 0) return client.Print(status, body);
                after = batch["next"]!.GetValue<long>();
                if (DateTime.UtcNow >= deadline) { client.Print(status, body); return ExitCodes.TimedOut; }
            }
        };
    }

    private static HostCall Handoffs(Args args)
    {
        if (!args.Has("wait")) return Send(HttpMethod.Get, $"/api/handoffs{Query(("status", args.Get("status")))}");
        var seconds = WaitSeconds(args, 1800);
        return async client =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var remaining = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
                var (code, body) = await client.RawAsync(HttpMethod.Get, $"/api/handoffs{Query(("status", "open"), ("wait", Math.Min(remaining, HostApp.MaxWait.TotalSeconds)))}");
                if (code != HttpStatusCode.OK || JsonNode.Parse(body)!.AsArray().Count > 0) return client.Print(code, body);
                if (DateTime.UtcNow >= deadline) { client.Print(code, body); return ExitCodes.TimedOut; }
            }
        };
    }

    private static HostCall Events(Args args)
    {
        var after = args.Int("after") ?? 0;
        if (!args.Has("wait")) return Send(HttpMethod.Get, $"/api/events{Query(("after", after))}");
        var seconds = WaitSeconds(args, 1800);
        return async client =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/events{Query(("after", after), ("wait", HostApp.MaxWait.TotalSeconds))}");
                if (status != HttpStatusCode.OK || JsonNode.Parse(body)!.AsArray().Count > 0) return client.Print(status, body);
                if (DateTime.UtcNow >= deadline) { client.Print(status, body); return ExitCodes.TimedOut; }
            }
        };
    }

    private static async Task<int> ModelAsync(string verb, Args args, bool person = false)
    {
        if (verb == "get") return await ModelCommand.GetAsync(person);
        if (verb == "patch") return await ModelCommand.PatchAsync(args, person);
        var config = Profile.LoadConfig();
        using var factory = Ui.Progress.Loggers();
        var store = new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, factory.CreateLogger("bspeak"), config.Turn);
        switch (verb)
        {
            case "list" when person:
                return PersonOutput.Models(store.List(), (await ModelCommand.RunningAsync()).Backend ?? SttBackend.Plan(config.Stt, store.Gpu));
            case "list":
                Console.WriteLine(Json.Of(store.List()));
                return ExitCodes.Ok;
            case "pull":
                await store.EnsureAsync();
                Console.WriteLine(Json.Of(store.List()));
                return ExitCodes.Ok;
            default:
                throw new UsageException("Use 'model list', 'model get', 'model patch' or 'model pull'.");
        }
    }

    /// <summary>The update for agents and scripts: piped, or with --json. Its output never changes.</summary>
    private static async Task<int> UpdateJsonAsync(string verb)
    {
        var config = Profile.LoadConfig();
        var status = await Updates.CheckAsync(config.Updates, force: true);
        if (verb == "check")
        {
            Console.WriteLine(Json.Of(status));
            return ExitCodes.Ok;
        }
        if (verb != "") throw new UsageException("Use 'update' or 'update check'.");
        if (!status.Available)
        {
            Console.WriteLine(Json.Of(new UpdateSkipped(false, status.Current, status.Latest, status.Channel, status.Latest is null ? "could not reach GitHub" : status.Note ?? "already up to date")));
            return ExitCodes.Ok;
        }
        if (status.Method == "source")
        {
            Console.WriteLine(Json.Error("installed-from-source", "This copy was built from source. Update the clone (git pull) and rerun scripts/install-from-source.sh."));
            return ExitCodes.Rule;
        }
        using var factory = Ui.Progress.Loggers();
        Release release;
        try { release = await Updates.ApplyAsync(config.Updates, factory.CreateLogger("bspeak"), async () => await StopHostQuietlyAsync()); }
        catch (Exception ex)
        {
            Console.WriteLine(Json.Error("update-failed", $"{ex.Message} b-speak is unchanged unless the message says otherwise; rerunning the install line also updates."));
            return ExitCodes.HostUnavailable;
        }
        Console.WriteLine(Json.Of(new UpdateDone(
            true,
            status.Current,
            release.Version,
            status.Channel,
            release.NotesUrl(config.Updates.Repo),
            "The host stopped for the update. Join the room again (bspeak participant post) and carry on.")));
        return ExitCodes.Ok;
    }

    private static int SkillInstall(Args args, bool person)
    {
        var dir = args.Get("dir") ?? (args.Has("claude")
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills")
            : throw new UsageException("Say where your harness loads skills: --dir <skills folder>, or --claude for Claude Code."));
        if (person) return PersonOutput.Skill(dir, args.Get("dir") is null);
        var installed = Updates.InstallSkill(dir);
        Console.WriteLine(Json.Of(new SkillInstalled(installed, "bspeak update")));
        return ExitCodes.Ok;
    }

    /// <summary>First-run setup: download the models, then prove the engines work.</summary>
    private static async Task<int> SetupAsync(Args args)
    {
        var play = args.Has("play");
        var model = await ModelAsync("pull", args);
        if (model != ExitCodes.Ok) return model;
        return await SelfTest.ReportFailuresAsync(() => SelfTest.RunAsync(play));
    }

    internal static async Task StopHostQuietlyAsync()
    {
        if (Profile.ReadHostInfo() is not { } info || !await HostApp.IsAliveAsync(info.Port)) return;
        using var http = new HttpClient();
        try { await http.DeleteAsync($"http://127.0.0.1:{info.Port}/api/host"); } catch { }
        for (var i = 0; i < 100 && await HostApp.IsAliveAsync(info.Port); i++) await Task.Delay(100);
        try { Process.GetProcessById(info.Pid).WaitForExit(5000); } catch { }
    }

    private static async Task<int> StopHostAsync(bool person)
    {
        if (Profile.ReadHostInfo() is not { } info || !await HostApp.IsAliveAsync(info.Port))
        {
            if (person) return PersonOutput.HostStopped(false, null);
            Console.WriteLine(Json.Of(new HostNotStopped(false, "not running")));
            return ExitCodes.Ok;
        }
        using var http = new HttpClient();
        await http.DeleteAsync($"http://127.0.0.1:{info.Port}/api/host");
        for (var i = 0; i < 50 && await HostApp.IsAliveAsync(info.Port); i++) await Task.Delay(100);
        if (person) return PersonOutput.HostStopped(true, info.Pid);
        Console.WriteLine(Json.Of(new HostStopping(true, info.Pid)));
        return ExitCodes.Ok;
    }
}

/// <summary>
/// Talks to the host: this machine's own (found through host.json, started in the background if needed), or a room
/// on another machine when <see cref="Target"/> is set. A remote target never reads or writes host.json and never
/// starts a host here.
/// </summary>
public sealed class HostClient
{
    private readonly HttpClient _http;
    private readonly string _where;

    /// <summary>A room on another machine, or null for this machine's own host.</summary>
    public static RoomTarget? Target { get; set; }

    /// <summary>True when commands go to a room on another machine.</summary>
    public bool IsRemote { get; }

    // Long polls hold a request for up to MaxWait; the margin covers a slow network as well as a busy host.
    private HostClient(Uri baseAddress, string where, bool remote)
    {
        _http = new HttpClient { BaseAddress = baseAddress, Timeout = HostApp.MaxWait + TimeSpan.FromSeconds(15) };
        _where = where;
        IsRemote = remote;
    }

    private HostClient(int port) : this(new Uri($"http://127.0.0.1:{port}"), "the b-speak host", remote: false) { }

    /// <summary>This machine's own host, at the port in host.json.</summary>
    internal static HostClient Local(int port) => new(port);

    public static async Task<HostClient> ConnectAsync()
    {
        if (Target is { } target) return await ConnectRemoteAsync(target);
        if (Profile.ReadHostInfo() is { } info && await HostApp.IsAliveAsync(info.Port)) return new HostClient(info.Port);
        return await StartAsync();
    }

    /// <summary>
    /// Starts this machine's host in the background and waits until it answers. Gives up early, with the host's own
    /// error from host.log, when the host process ends without starting (for example when its port is taken).
    /// </summary>
    internal static async Task<HostClient> StartAsync(bool noAudio = false, int? port = null, bool network = false)
    {
        await Updates.WaitForUpdateAsync(TimeSpan.FromSeconds(60)); // a stopping host may be swapping in an update
        var options = $"{(noAudio ? " --no-audio" : "")}{(port is { } p ? $" --port {p}" : "")}{(network ? " --network" : "")}";
        var pid = StartHost(options);
        using (Ui.Progress.Begin())
        {
            Ui.Progress.Step("Starting the b-speak host");
            for (var i = 0; i < 300; i++)
            {
                await Task.Delay(100);
                var ended = pid is { } id && HasEnded(id);
                if (Profile.ReadHostInfo() is { } started && await HostApp.IsAliveAsync(started.Port))
                {
                    Ui.Progress.Done("Started the b-speak host", $"pid {started.Pid}");
                    return new HostClient(started.Port);
                }
                if (ended) break;
            }
        }
        throw new HostUnavailableException(LastStartError() is { } error
            ? $"The b-speak host did not start: {error} See {Profile.LogPath}."
            : $"The b-speak host did not start. See {Profile.LogPath}.");
    }

    private static bool HasEnded(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    /// <summary>The last error the most recent host start wrote to host.log, if any.</summary>
    private static string? LastStartError()
    {
        try
        {
            var lines = File.ReadLines(Profile.LogPath).TakeLast(200).ToList();
            var start = lines.FindLastIndex(l => l.Contains("host starting ====="));
            var error = lines.Skip(Math.Max(0, start)).LastOrDefault(l => l.Contains(" ERRO "));
            if (error is null) return null;
            var message = error[(error.IndexOf(" ERRO ", StringComparison.Ordinal) + 6)..].Trim();
            if (message.StartsWith('[') && message.IndexOf("] ", StringComparison.Ordinal) is var close and > 0) message = message[(close + 2)..];
            return message.EndsWith('.') ? message : message + ".";
        }
        catch (IOException) { return null; }
    }

    /// <summary>Connects to a host that is already running, without starting one.</summary>
    public static async Task<HostClient?> TryExistingAsync()
    {
        if (Target is { } target)
        {
            try { return await ConnectRemoteAsync(target); }
            catch (HostUnavailableException) { return null; }
        }
        return Profile.ReadHostInfo() is { } info && await HostApp.IsAliveAsync(info.Port) ? new HostClient(info.Port) : null;
    }

    private static async Task<HostClient> ConnectRemoteAsync(RoomTarget target)
    {
        try
        {
            var resolver = RoomResolver.Over(Cli.DiscoveryPortOf(null, Cli.ConfiguredDiscoveryPort));
            var endpoint = await resolver.ResolveAsync(target);
            return new HostClient(endpoint.BaseUri, $"the b-speak room at {endpoint} ({endpoint.Via})", remote: true);
        }
        catch (RoomUnreachableException ex) { throw new HostUnavailableException(ex.Message); }
    }

    /// <summary>Starts <c>serve --background</c> with <paramref name="options"/>, detached. Returns its process id when it is known.</summary>
    private static int? StartHost(string options)
    {
        var exe = Environment.ProcessPath ?? throw new HostUnavailableException("Cannot find the bspeak executable to start the host.");
        var viaDotnet = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var arguments = (viaDotnet ? $"\"{Assembly.GetEntryAssembly()!.Location}\" serve --background" : "serve --background") + options;
        Directory.CreateDirectory(Profile.Home);
        if (OperatingSystem.IsWindows())
        {
            using var started = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Profile.Home });
            return started?.Id;
        }
        // Detach fully so the host never holds the caller's output pipe open (an agent capturing output would hang).
        // The host's own output goes to /dev/null; only the shell's echo of its process id comes back here.
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = Profile.Home, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"nohup \"{exe}\" {arguments} > /dev/null 2>&1 < /dev/null & echo $!");
        using var sh = Process.Start(psi);
        if (sh is null) return null;
        var pid = sh.StandardOutput.ReadToEnd();
        sh.WaitForExit();
        return int.TryParse(pid.Trim(), out var id) ? id : null;
    }

    public async Task<(HttpStatusCode Status, string Body)> RawAsync(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body, Json.Options.GetTypeInfo(body.GetType()));
            using var response = await _http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new HostUnavailableException($"Lost {_where} ({ex.Message}). If it restarted, join again.");
        }
    }

    /// <param name="screen">For a person at a terminal: draws the answer instead of printing its JSON.</param>
    public async Task<int> SendAsync(HttpMethod method, string path, object? body = null, Ui.HostScreen? screen = null)
    {
        var (status, response) = await RawAsync(method, path, body);
        return Print(status, response, screen);
    }

    public async Task<int> TextAsync(string path)
    {
        var (status, response) = await RawAsync(HttpMethod.Get, path);
        if (status != HttpStatusCode.OK) return Print(status, response);
        Console.WriteLine(response);
        return ExitCodes.Ok;
    }

    public int Print(HttpStatusCode status, string body, Ui.HostScreen? screen = null)
    {
        if (screen is null) Console.WriteLine(Json.Pretty(body));
        else Ui.Screens.Print(PersonOutput.Answer(Ui.Term.Out, status, body, screen));
        return status switch
        {
            HttpStatusCode.OK => ExitCodes.Ok,
            HttpStatusCode.UnprocessableEntity => ExitCodes.Rule,
            HttpStatusCode.NotFound => ExitCodes.NotFound,
            HttpStatusCode.BadRequest => ExitCodes.Usage,
            _ => ExitCodes.HostUnavailable,
        };
    }
}
