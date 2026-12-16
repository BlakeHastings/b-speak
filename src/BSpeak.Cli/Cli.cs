using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public static string Pretty(string body)
    {
        try { return JsonNode.Parse(body)?.ToJsonString(Profile.Json) ?? body; }
        catch (JsonException) { return body; }
    }

    public static string Of(object value) => JsonSerializer.Serialize(value, Profile.Json);

    public static string Error(string code, string message) => Of(new { error = new { code, message } });
}

/// <summary>Parsed command line: <c>bspeak &lt;resource&gt; &lt;verb&gt; [positional...] [--option value] [--flag]</c>.</summary>
public sealed class Args
{
    private static readonly HashSet<string> Flags = ["wait", "for-you", "no-audio", "background", "help", "play", "claude", "version", "once", "network"];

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

public static class Cli
{
    private static readonly string Help = $$"""
        bspeak: talk with your agents by voice.

        Commands print JSON. Exit codes: 0 ok, 1 rejected by a rule, 2 usage, 3 wait timed out, 4 not found, 5 host unavailable.
        Any command starts the host in the background if it is not running.

        A room on another machine: --room <room name | machine name | host:port>, or the BSPEAK_ROOM environment
        variable, or client.room in config.json. Commands then go there and never start a host here.
        model, update, skill, setup, selftest, serve, version, device, config and room list always run on this machine.

          brief get [--as <name>]                          Instructions for agents, plus who is in the room (text)
          participant post [--name <name>]                 Join the room; prints your name, voice and "after"
          participant list
          participant delete <name>                        Leave the room
          participant patch <name> --voice <voice>         Change an agent's voice (see voice list)
          voice list                                       Voices the speaking engine has, and who uses which
          volume get | volume put <0-100|up|down>          Playback volume
          utterance list --as <name> [--after <id>] [--for-you] [--wait] [--timeout <seconds>]
                                                           What the user said after utterance <id>; --wait blocks until they speak
          utterance post "<text>"                          Type as if you had said it (testing, or no mic)
          inbox list --as <name> [--after <seq>] [--wait]  Voice agent's wait: utterances, handoff updates, interruptions. Pass "next" back as --after
          handoff post "<task>" --as <name> [--utterance <id>]
                                                           Voice agent passes work to the orchestrator
          handoff list [--status open|working|done|failed] [--wait]
                                                           Orchestrator's wait: --wait blocks until a handoff is open
          handoff get <id>
          handoff patch <id> --status working|done|failed [--note "<spoken result>"] [--by <who>]
          speech post "<text>" --as <name> [--reply-to <id>] [--wait] [--timeout <seconds>]
                                                           Say something; --wait blocks until it played or was interrupted
          speech get <id> [--wait]
          speech list [--as <name>]
          speech patch <id> "<text>" --as <name>          Change what a waiting speech (or raised hand) will say; keeps its place
          speech delete <id> --as <name>                   Withdraw a speech that has not played yet, or lower your hand
          turns get                                        Turn mode (open or hands-up) and the raised hands, in order
          turns put open|hands-up                          Same as saying "open floor" / "hands up"
          turns call [<name>]                              Call on a raised hand (the first one up when no name is given)
          listening get
          listening put on|off [--as <name>]               Same as saying "start listening" / "stop listening"
          listening patch --mode always|wake-word [--wake-word "<phrase>"]
          event list [--after <seq>] [--wait]              The raw event log
          room tui [--once]                                Live view of the room: who is here, who is talking, what was said
                                                           --once prints a single plain-text frame
          room list [--timeout <seconds>]                  Rooms in network mode on the local network: name, address, port
          host get                                         Status: audio, devices, models, room
          host delete                                      Stop the host (only from the machine it runs on)
          device list                                      Audio devices (set audio.inputDevice / outputDevice in config.json)
          model list | model pull                          Local model files; pull downloads what is missing
          config get                                       Where config.json is, and what it says
          version                                          This build: version, platform, install method
          update check | update                            Is a newer release out on updates.channel (stable or edge)? / Install it now (stops the host)
          skill install --claude | --dir <skills folder>   Copy the b-speak skill where your harness loads skills
          setup                                            First run: download the models and check the engines
          selftest [--play] [--provider phonon|kokoro|openai] Speak a sentence and transcribe it back through the real engines
          serve [--no-audio] [--port <n>] [--network]      Run the host in the foreground. --network lets other machines join,
                                                           with NO authentication, on port {{RoomNetwork.DefaultPort}} unless --port says otherwise
        """;

    public static async Task<int> RunAsync(string[] argv)
    {
        Updates.CleanUpOldFiles();
        var args = Args.Parse(argv);
        if (args.Positional.Count == 0 && args.Has("version")) args.Positional.Add("version");
        if (args.Positional.Count == 0 || args.Positional[0] is "help" or "-h" || args.Has("help"))
        {
            Console.WriteLine(Help);
            return ExitCodes.Ok;
        }

        var resource = args.Positional[0];
        var verb = args.Positional.Count > 1 ? args.Positional[1] : "";
        switch (resource)
        {
            case "serve":
                return await HostApp.RunAsync(args.Has("no-audio"), args.Int("port"), quiet: args.Has("background"), forceNetwork: args.Has("network"));
            case "model":
                return await ModelAsync(verb);
            case "version":
                Console.WriteLine(Json.Of(new { version = Updates.CurrentVersion, platform = Updates.Platform, method = Updates.InstallMethod, path = AppContext.BaseDirectory }));
                return ExitCodes.Ok;
            case "update":
                return await UpdateAsync(verb);
            case "skill" when verb == "install":
                return SkillInstall(args);
            case "setup":
                return await SetupAsync();
            case "selftest":
                return await SelfTest.ReportFailuresAsync(() => args.Get("dump") is { } dumpDir ? SelfTest.DumpAsync(dumpDir, args.Get("provider")) : SelfTest.RunAsync(args.Has("play"), args.Get("provider")));
            case "device" when verb == "list":
                Console.WriteLine(Json.Of(PortAudioSystem.List()));
                return ExitCodes.Ok;
            case "config" when verb == "get":
                Console.WriteLine(Json.Of(new { path = Profile.ConfigPath, config = Profile.LoadConfig() }));
                return ExitCodes.Ok;
            case "room" when verb == "list":
                return await RoomListAsync(args);
        }

        HostClient.Target = TargetOf(args);
        switch (resource)
        {
            case "host" when verb == "delete" && HostClient.Target is not null:
                return await (await HostClient.ConnectAsync()).SendAsync(HttpMethod.Delete, "/api/host");
            case "host" when verb == "delete":
                return await StopHostAsync();
            case "room" when verb == "tui":
                return args.Has("once") ? await Tui.RoomTui.OnceAsync() : await Tui.RoomTui.RunAsync();
        }

        var client = await HostClient.ConnectAsync();
        return (resource, verb) switch
        {
            ("brief", "get") => await client.TextAsync($"/api/brief{Query(("as", args.Get("as") ?? Environment.GetEnvironmentVariable("BSPEAK_AS")), ("client", Updates.CurrentVersion))}"),
            ("participant", "post") => await client.SendAsync(HttpMethod.Post, "/api/participants", new { name = args.Get("name") ?? (args.Positional.Count > 2 ? args.Positional[2] : null) }),
            ("participant", "patch") => await client.SendAsync(HttpMethod.Patch, $"/api/participants/{Uri.EscapeDataString(args.Require(2, "participant name"))}", new { voice = args.Get("voice") ?? throw new UsageException("Pass --voice <voice>. List them with: bspeak voice list") }),
            ("voice", "list") => await client.SendAsync(HttpMethod.Get, "/api/voices"),
            ("volume", "get") => await client.SendAsync(HttpMethod.Get, "/api/volume"),
            ("volume", "put") => await client.SendAsync(HttpMethod.Put, "/api/volume", VolumeBody(args.Require(2, "a volume from 0 to 100, or up or down"))),
            ("participant", "list") => await client.SendAsync(HttpMethod.Get, "/api/participants"),
            ("participant", "delete") => await client.SendAsync(HttpMethod.Delete, $"/api/participants/{Uri.EscapeDataString(args.Require(2, "participant name"))}"),
            ("utterance", "list") => await UtterancesAsync(client, args),
            ("utterance", "post") => await client.SendAsync(HttpMethod.Post, "/api/utterances", new { text = args.Require(2, "what to say, in quotes") }),
            ("speech", "post") => await SpeakAsync(client, args),
            ("speech", "get") => await SpeechGetAsync(client, args.Require(2, "speech id"), args),
            ("speech", "list") => await client.SendAsync(HttpMethod.Get, $"/api/speech{Query(("as", args.Get("as")))}"),
            ("speech", "patch") => await client.SendAsync(HttpMethod.Patch, $"/api/speech/{Uri.EscapeDataString(args.Require(2, "speech id"))}", new { @as = args.As, text = args.Require(3, "what to say instead, in quotes") }),
            ("turns", "get") => await client.SendAsync(HttpMethod.Get, "/api/turns"),
            ("turns", "put") => await client.SendAsync(HttpMethod.Put, "/api/turns", new { mode = TurnMode(args.Require(2, "open or hands-up")), @as = args.Get("as") }),
            ("turns", "call") => await client.SendAsync(HttpMethod.Post, "/api/turns/call", new { name = args.Positional.Count > 2 ? args.Positional[2] : null, by = args.Get("as") }),
            ("speech", "delete") =>await client.SendAsync(HttpMethod.Delete, $"/api/speech/{Uri.EscapeDataString(args.Require(2, "speech id"))}{Query(("as", args.As))}"),
            ("listening", "get") => await client.SendAsync(HttpMethod.Get, "/api/listening"),
            ("listening", "put") => await client.SendAsync(HttpMethod.Put, "/api/listening", new { on = OnOff(args.Require(2, "on or off")), @as = args.Get("as") }),
            ("listening", "patch") => await client.SendAsync(HttpMethod.Patch, "/api/listening", new { mode = args.Get("mode") ?? throw new UsageException("--mode is required."), wakeWord = args.Get("wake-word") }),
            ("event", "list") => await EventsAsync(client, args),
            ("inbox", "list") => await InboxAsync(client, args),
            ("handoff", "post") => await client.SendAsync(HttpMethod.Post, "/api/handoffs", new { @as = args.As, text = args.Require(2, "what needs doing, in quotes"), utteranceId = args.Int("utterance") }),
            ("handoff", "list") => await HandoffsAsync(client, args),
            ("handoff", "get") => await client.SendAsync(HttpMethod.Get, $"/api/handoffs/{Uri.EscapeDataString(args.Require(2, "handoff id"))}"),
            ("handoff", "patch") => await client.SendAsync(HttpMethod.Patch, $"/api/handoffs/{Uri.EscapeDataString(args.Require(2, "handoff id"))}",
                new { status = args.Get("status") ?? throw new UsageException("--status working|done|failed is required."), note = args.Get("note"), by = args.Get("by") }),
            ("host", "get") => await client.SendAsync(HttpMethod.Get, "/api/host"),
            _ => throw new UsageException($"Unknown command '{resource} {verb}'."),
        };
    }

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

    private static async Task<int> RoomListAsync(Args args)
    {
        var seconds = args.Int("timeout") ?? 2;
        if (seconds is < 1 or > 30) throw new UsageException("--timeout is in seconds, from 1 to 30.");
        var rooms = await Discovery.QueryAsync(TimeSpan.FromSeconds(seconds));
        Console.WriteLine(Json.Of(rooms));
        return ExitCodes.Ok;
    }

    private static object VolumeBody(string value) => value.ToLowerInvariant() switch
    {
        "up" or "down" => new { step = value.ToLowerInvariant() },
        _ => int.TryParse(value.TrimEnd('%'), out var n) && n is >= 0 and <= 100 ? new { volume = (int?)n } : throw new UsageException("Volume is a number from 0 to 100, or up or down."),
    };

    private static string TurnMode(string value) => value.ToLowerInvariant() switch
    {
        "open" or "open-floor" => "open",
        "hands-up" or "hands" or "handsup" => "hands-up",
        _ => throw new UsageException("Use 'open' or 'hands-up'."),
    };

    private static bool OnOff(string value) => value.ToLowerInvariant() switch
    {
        "on" or "true" or "start" => true,
        "off" or "false" or "stop" => false,
        _ => throw new UsageException("Use 'on' or 'off'."),
    };

    private static string Query(params (string Key, object? Value)[] pairs)
    {
        var parts = pairs.Where(p => p.Value is not null).Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value is bool b ? (b ? "true" : "false") : p.Value!.ToString()!)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }

    private static async Task<int> UtterancesAsync(HostClient client, Args args)
    {
        var who = args.As;
        var after = args.Int("after") ?? 0;
        var forYou = args.Has("for-you") ? true : (bool?)null;
        if (!args.Has("wait"))
            return await client.SendAsync(HttpMethod.Get, $"/api/utterances{Query(("as", who), ("after", after), ("forYou", forYou))}");

        var deadline = DateTime.UtcNow.AddSeconds(args.Int("timeout") ?? 1800);
        while (true)
        {
            var remaining = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
            var (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/utterances{Query(("as", who), ("after", after), ("forYou", forYou), ("wait", Math.Min(remaining, HostApp.MaxWait.TotalSeconds)))}");
            if (status != HttpStatusCode.OK) return client.Print(status, body);
            var batch = JsonNode.Parse(body)!;
            if (batch["utterances"]!.AsArray().Count > 0) return client.Print(status, body);
            if (DateTime.UtcNow >= deadline) { client.Print(status, body); return ExitCodes.TimedOut; }
        }
    }

    private static async Task<int> SpeakAsync(HostClient client, Args args)
    {
        var body = new { @as = args.As, text = args.Require(2, "what to say, in quotes"), replyTo = args.Int("reply-to") };
        if (!args.Has("wait")) return await client.SendAsync(HttpMethod.Post, "/api/speech", body);
        var (status, response) = await client.RawAsync(HttpMethod.Post, "/api/speech", body);
        if (status != HttpStatusCode.OK) return client.Print(status, response);
        // A raised hand waits for the user, maybe for minutes: return now rather than block the agent.
        if (JsonNode.Parse(response)?["handUp"]?.GetValue<bool>() == true) return client.Print(status, response);
        return await SpeechGetAsync(client, JsonNode.Parse(response)!["id"]!.GetValue<string>(), args, response);
    }

    private static async Task<int> SpeechGetAsync(HostClient client, string id, Args args, string? first = null)
    {
        if (!args.Has("wait") && first is null) return await client.SendAsync(HttpMethod.Get, $"/api/speech/{Uri.EscapeDataString(id)}");
        var deadline = DateTime.UtcNow.AddSeconds(args.Int("timeout") ?? 300);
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

    private static async Task<int> InboxAsync(HostClient client, Args args)
    {
        var who = args.As;
        var after = args.Get("after") is { } a ? long.TryParse(a, out var n) ? n : throw new UsageException("--after must be a number.") : 0;
        if (!args.Has("wait")) return await client.SendAsync(HttpMethod.Get, $"/api/inbox{Query(("as", who), ("after", after))}");
        var deadline = DateTime.UtcNow.AddSeconds(args.Int("timeout") ?? 1800);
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
    }

    private static async Task<int> HandoffsAsync(HostClient client, Args args)
    {
        var status = args.Get("status");
        if (!args.Has("wait")) return await client.SendAsync(HttpMethod.Get, $"/api/handoffs{Query(("status", status))}");
        var deadline = DateTime.UtcNow.AddSeconds(args.Int("timeout") ?? 1800);
        while (true)
        {
            var remaining = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
            var (code, body) = await client.RawAsync(HttpMethod.Get, $"/api/handoffs{Query(("status", "open"), ("wait", Math.Min(remaining, HostApp.MaxWait.TotalSeconds)))}");
            if (code != HttpStatusCode.OK || JsonNode.Parse(body)!.AsArray().Count > 0) return client.Print(code, body);
            if (DateTime.UtcNow >= deadline) { client.Print(code, body); return ExitCodes.TimedOut; }
        }
    }

    private static async Task<int> EventsAsync(HostClient client, Args args)
    {
        var after = args.Int("after") ?? 0;
        if (!args.Has("wait")) return await client.SendAsync(HttpMethod.Get, $"/api/events{Query(("after", after))}");
        var deadline = DateTime.UtcNow.AddSeconds(args.Int("timeout") ?? 1800);
        while (true)
        {
            var (status, body) = await client.RawAsync(HttpMethod.Get, $"/api/events{Query(("after", after), ("wait", HostApp.MaxWait.TotalSeconds))}");
            if (status != HttpStatusCode.OK || JsonNode.Parse(body)!.AsArray().Count > 0) return client.Print(status, body);
            if (DateTime.UtcNow >= deadline) { client.Print(status, body); return ExitCodes.TimedOut; }
        }
    }

    private static async Task<int> ModelAsync(string verb)
    {
        var config = Profile.LoadConfig();
        using var factory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        var store = new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, factory.CreateLogger("bspeak"), config.Turn);
        switch (verb)
        {
            case "list":
                Console.WriteLine(Json.Of(store.List()));
                return ExitCodes.Ok;
            case "pull":
                await store.EnsureAsync();
                Console.WriteLine(Json.Of(store.List()));
                return ExitCodes.Ok;
            default:
                throw new UsageException("Use 'model list' or 'model pull'.");
        }
    }

    private static async Task<int> UpdateAsync(string verb)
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
            Console.WriteLine(Json.Of(new { updated = false, current = status.Current, latest = status.Latest, channel = status.Channel, reason = status.Latest is null ? "could not reach GitHub" : status.Note ?? "already up to date" }));
            return ExitCodes.Ok;
        }
        if (status.Method == "source")
        {
            Console.WriteLine(Json.Error("installed-from-source", "This copy was built from source. Update the clone (git pull) and rerun scripts/install-from-source.sh."));
            return ExitCodes.Rule;
        }
        using var factory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        Release release;
        try { release = await Updates.ApplyAsync(config.Updates, factory.CreateLogger("bspeak"), async () => await StopHostQuietlyAsync()); }
        catch (Exception ex)
        {
            Console.WriteLine(Json.Error("update-failed", $"{ex.Message} b-speak is unchanged unless the message says otherwise; rerunning the install line also updates."));
            return ExitCodes.HostUnavailable;
        }
        Console.WriteLine(Json.Of(new
        {
            updated = true,
            from = status.Current,
            to = release.Version,
            channel = status.Channel,
            notes = release.NotesUrl(config.Updates.Repo),
            next = "The host stopped for the update. Join the room again (bspeak participant post) and carry on.",
        }));
        return ExitCodes.Ok;
    }

    private static int SkillInstall(Args args)
    {
        var dir = args.Get("dir") ?? (args.Has("claude")
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills")
            : throw new UsageException("Say where your harness loads skills: --dir <skills folder>, or --claude for Claude Code."));
        var installed = Updates.InstallSkill(dir);
        Console.WriteLine(Json.Of(new { installed, updatesWith = "bspeak update" }));
        return ExitCodes.Ok;
    }

    /// <summary>First-run setup: download the models, then prove the engines work.</summary>
    private static async Task<int> SetupAsync()
    {
        var model = await ModelAsync("pull");
        if (model != ExitCodes.Ok) return model;
        return await SelfTest.ReportFailuresAsync(() => SelfTest.RunAsync(play: false));
    }

    private static async Task StopHostQuietlyAsync()
    {
        if (Profile.ReadHostInfo() is not { } info || !await HostApp.IsAliveAsync(info.Port)) return;
        using var http = new HttpClient();
        try { await http.DeleteAsync($"http://127.0.0.1:{info.Port}/api/host"); } catch { }
        for (var i = 0; i < 100 && await HostApp.IsAliveAsync(info.Port); i++) await Task.Delay(100);
        try { Process.GetProcessById(info.Pid).WaitForExit(5000); } catch { }
    }

    private static async Task<int> StopHostAsync()
    {
        if (Profile.ReadHostInfo() is not { } info || !await HostApp.IsAliveAsync(info.Port))
        {
            Console.WriteLine(Json.Of(new { stopping = false, reason = "not running" }));
            return ExitCodes.Ok;
        }
        using var http = new HttpClient();
        await http.DeleteAsync($"http://127.0.0.1:{info.Port}/api/host");
        for (var i = 0; i < 50 && await HostApp.IsAliveAsync(info.Port); i++) await Task.Delay(100);
        Console.WriteLine(Json.Of(new { stopping = true, pid = info.Pid }));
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

    public static async Task<HostClient> ConnectAsync()
    {
        if (Target is { } target) return await ConnectRemoteAsync(target);
        if (Profile.ReadHostInfo() is { } info && await HostApp.IsAliveAsync(info.Port)) return new HostClient(info.Port);
        await Updates.WaitForUpdateAsync(TimeSpan.FromSeconds(60)); // a stopping host may be swapping in an update
        StartHost();
        for (var i = 0; i < 300; i++)
        {
            await Task.Delay(100);
            if (Profile.ReadHostInfo() is { } started && await HostApp.IsAliveAsync(started.Port)) return new HostClient(started.Port);
        }
        throw new HostUnavailableException($"The b-speak host did not start. See {Profile.LogPath}.");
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
            var endpoint = await RoomResolver.Default.ResolveAsync(target);
            return new HostClient(endpoint.BaseUri, $"the b-speak room at {endpoint} ({endpoint.Via})", remote: true);
        }
        catch (RoomUnreachableException ex) { throw new HostUnavailableException(ex.Message); }
    }

    private static void StartHost()
    {
        var exe = Environment.ProcessPath ?? throw new HostUnavailableException("Cannot find the bspeak executable to start the host.");
        var viaDotnet = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var arguments = viaDotnet ? $"\"{Assembly.GetEntryAssembly()!.Location}\" serve --background" : "serve --background";
        Directory.CreateDirectory(Profile.Home);
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Profile.Home });
            return;
        }
        // Detach fully so the host never holds the caller's output pipe open (an agent capturing output would hang).
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = Profile.Home };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"nohup \"{exe}\" {arguments} > /dev/null 2>&1 < /dev/null &");
        Process.Start(psi)?.WaitForExit();
    }

    public async Task<(HttpStatusCode Status, string Body)> RawAsync(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body, options: Profile.Json);
            using var response = await _http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new HostUnavailableException($"Lost {_where} ({ex.Message}). If it restarted, join again.");
        }
    }

    public async Task<int> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var (status, response) = await RawAsync(method, path, body);
        return Print(status, response);
    }

    public async Task<int> TextAsync(string path)
    {
        var (status, response) = await RawAsync(HttpMethod.Get, path);
        if (status != HttpStatusCode.OK) return Print(status, response);
        Console.WriteLine(response);
        return ExitCodes.Ok;
    }

    public int Print(HttpStatusCode status, string body)
    {
        Console.WriteLine(Json.Pretty(body));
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
