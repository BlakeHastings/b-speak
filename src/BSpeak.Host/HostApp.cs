using System.Text.Json;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BSpeak.Host;

public sealed record JoinRequest(string? Name);
public sealed record UtteranceRequest(string Text);
public sealed record SpeechRequest(string As, string Text, int? ReplyTo);
public sealed record ListeningRequest(bool On, string? As);
public sealed record HandoffRequest(string As, string Text, int? UtteranceId);
public sealed record HandoffPatch(HandoffStatus Status, string? Note, string? By);
public sealed record ModeRequest(ListeningMode Mode, string? WakeWord);
public sealed record SpeechPatch(string As, string Text);
public sealed record TurnsRequest(TurnMode Mode, string? As);
public sealed record CallOnRequest(string? Name, string? By);
public sealed record ParticipantPatch(string? Voice);
public sealed record VolumeRequest(int? Volume, string? Step);
public sealed record ErrorBody(string Code, string Message);
public sealed record EventView(long Seq, DateTimeOffset At, string Type, string Stream, JsonElement Data);
/// <param name="TurnTaking">Live counts from the capture side: commits, barge-ins, and the probable cut-off heuristics.</param>
public sealed record HostStatus(string Version, int Pid, DateTimeOffset StartedAt, string Profile, UpdateStatus? Update, AudioStatus Audio, RoomStatus Room, TurnStats TurnTaking, NetworkStatus Network);

/// <summary>Whether the host takes agents from other machines, and how they reach it.</summary>
/// <param name="Name">The room's name, which remote agents can join by.</param>
/// <param name="Addresses">This machine's LAN addresses (network mode only).</param>
public sealed record NetworkStatus(bool Enabled, string Name, int Port, IReadOnlyList<string> Addresses);

/// <summary>
/// The resident host: one per machine. Owns the room, the audio runtime and an HTTP API that the CLI (and
/// later an MCP server) talks to: on localhost, or on every interface in network mode. Mirrors the CLI's resources: <c>bspeak speech post</c>
/// is <c>POST /api/speech</c>.
/// </summary>
public static class HostApp
{
    /// <summary>Longest a single HTTP wait is held open. The CLI repeats waits to cover longer timeouts.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(50);

    private static UpdateStatus? _update;
    private static Task _updateCheck = Task.CompletedTask;
    /// <summary>What the last automatic update did (read once at start), or a download that failed during this run.</summary>
    private static AutoUpdateRecord? _autoUpdate;
    private static StopReason _stopReason = StopReason.Other;

    public static async Task<int> RunAsync(bool forceNoAudio, int? port, bool quiet, bool forceNetwork = false, CancellationToken ct = default)
    {
        await Updates.WaitForUpdateAsync(TimeSpan.FromSeconds(60)); // never start from a folder an update is swapping
        var config = Profile.LoadConfig();
        if (forceNoAudio) config.Audio.Enabled = false;
        var network = forceNetwork || config.Host.Network;
        var roomName = config.RoomName();
        if (network && !RoomNetwork.IsPort(config.Host.DiscoveryPort))
        {
            Console.Error.WriteLine($"host.discoveryPort in config.json is {config.Host.DiscoveryPort}; it must be a UDP port from 1 to 65535 (the default is {RoomNetwork.DiscoveryPort}).");
            return 1;
        }

        if (Profile.ReadHostInfo() is { } existing && await IsAliveAsync(existing.Port))
        {
            Console.Error.WriteLine($"b-speak is already running (pid {existing.Pid}, port {existing.Port}).");
            return 1;
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (!quiet) builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
        builder.Logging.AddProvider(new FileLoggerProvider(Profile.LogPath));
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        // "*" binds IPv6 any in dual mode (IPv4 clients arrive as mapped addresses), or IPv4 any where IPv6 is off.
        builder.WebHost.UseUrls(network ? $"http://*:{config.ListenPort(port, network)}" : $"http://127.0.0.1:{config.ListenPort(port, network)}");
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Profile.Json.PropertyNamingPolicy;
            o.SerializerOptions.Encoder = Profile.Json.Encoder;
            foreach (var c in Profile.Json.Converters) o.SerializerOptions.Converters.Add(c);
        });

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("bspeak");
        var router = new PlaybackRouter();
        var fallback = new SimulatedPlayback(logger);
        var log = new InMemoryEventLog();
        var room = new RoomService(config.ToRoomSettings(), config.ToSpeechRules(), new SystemClock(), log, router, config.ShutdownWhenEmpty());
        fallback.Attach(room);
        var audio = new AudioRuntime(config, room, router, fallback, logger);
        var startedAt = DateTimeOffset.Now;

        app.Use(async (ctx, next) =>
        {
            try { await next(ctx); }
            catch (DomainViolation v) { await Error(ctx, 422, v.Code, v.Message); }
            catch (NotFoundException n) { await Error(ctx, 404, n.Code, n.Message); }
            catch (BadHttpRequestException b) { await Error(ctx, 400, "bad-request", b.Message); }
            catch (JsonException j) { await Error(ctx, 400, "bad-request", j.Message); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        });

        var networkStatus = new NetworkStatus(network, roomName, 0, []);
        MapApi(app, room, log, audio, config, startedAt, () => networkStatus);

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
        try { await app.StartAsync(ct); }
        catch (IOException ex)
        {
            logger.LogError("[host] could not listen on port {Port}: {Error}", config.ListenPort(port, network), ex.Message);
            Console.Error.WriteLine($"b-speak could not listen on port {config.ListenPort(port, network)}: {ex.Message}");
            return 1;
        }
        var actualPort = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().Replace("*", "localhost")).Port;
        Profile.WriteHostInfo(new HostInfo(actualPort, Environment.ProcessId, startedAt));
        logger.LogInformation("[host] b-speak listening on {Where} (pid {Pid}); log at {Log}", network ? $"port {actualPort} on every interface" : $"http://127.0.0.1:{actualPort}", Environment.ProcessId, Profile.LogPath);
        var discoveryTask = Task.CompletedTask;
        if (network)
        {
            var lan = RoomNetwork.LanAddresses().Select(a => a.ToString()).ToList();
            networkStatus = networkStatus with { Port = actualPort, Addresses = lan };
            logger.LogWarning("[network] NETWORK MODE IS ON, WITH NO AUTHENTICATION. Anyone who can reach this machine on TCP port {Port} can join the room, read everything that is said, and speak through its speakers. Use it only on a network you trust.", actualPort);
            logger.LogInformation("[network] room '{Name}' on port {Port}, addresses {Addresses}. On another machine: BSPEAK_ROOM={Name} (or a machine name, or address:port), and bspeak room list finds it{Discovery}.", roomName, actualPort, lan.Count == 0 ? "none found" : string.Join(", ", lan), roomName,
                config.Host.DiscoveryPort == RoomNetwork.DiscoveryPort ? "" : $" with --discovery-port {config.Host.DiscoveryPort}");
            var runId = Guid.NewGuid().ToString("N");
            discoveryTask = Discovery.AnswerAsync(() => new RoomAnnouncement(runId, roomName, actualPort, Updates.CurrentVersion, room.Status().Participants.Count), logger, stopping.Token, config.Host.DiscoveryPort);
        }

        _stopReason = StopReason.Other;
        if ((_autoUpdate = Updates.TakeRecord()) is { } record)
            logger.LogInformation("[update] last automatic update: {Result} {From} to {To}{Error}", record.Installed ? "installed" : "failed,", record.From, record.To, record.Error is null ? "" : $" ({record.Error})");
        var audioTask = audio.RunAsync(stopping.Token);
        var tickTask = TickAsync(room, app.Lifetime, logger, stopping.Token);
        if (config.Updates.Check) StartUpdateCheck(config, logger, stopping.Token);
        try { await app.WaitForShutdownAsync(ct); }
        finally
        {
            stopping.Cancel();
            await Task.WhenAll(audioTask, tickTask, discoveryTask).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            ApplyStagedUpdate(config.Updates, logger);
            Profile.ClearHostInfo(Environment.ProcessId);
        }
        return 0;
    }

    private static void StartUpdateCheck(BSpeakConfig config, ILogger logger, CancellationToken ct) =>
        _updateCheck = Task.Run(async () =>
        {
            _update = await Updates.CheckAsync(config.Updates, ct: ct);
            if (_update.Available) logger.LogInformation("[host] b-speak {Latest} is available on the {Channel} channel (this is {Current})", _update.Latest, _update.Channel, _update.Current);
            if (_update.Note is { } note) logger.LogInformation("[update] {Note}", note);
            if (Updates.ShouldStage(_update)) _ = StageInBackground(config.Updates, _update, logger, ct);
        });

    /// <summary>
    /// Downloads and verifies an update while the host runs, so nobody ever waits on it. It is swapped in later,
    /// when the host stops at a quiet moment (<see cref="ApplyStagedUpdate"/>).
    /// </summary>
    private static Task StageInBackground(UpdateOptions options, UpdateStatus status, ILogger logger, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            var release = await Updates.FindAsync(options, ct);
            var staged = await Updates.StageAsync(release, options, logger, ct);
            logger.LogInformation("[update] b-speak {Version} is downloaded and verified; it installs when the host next stops with the room empty", staged.Version);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogWarning("[update] could not download b-speak {Latest}: {Error}. Staying on {Current}.", status.Latest, ex.Message.TrimEnd('.'), status.Current);
            _autoUpdate ??= new AutoUpdateRecord(false, status.Current, status.Latest ?? "a newer version", status.ReleaseUrl ?? "", $"the download failed ({ex.Message.TrimEnd('.')}).", DateTimeOffset.UtcNow);
        }
    });

    /// <summary>
    /// The automatic update's one moment: the host is stopping, the room is empty or someone asked it to stop, and
    /// a verified build is waiting. The swap takes the update lock, so a command that would start a new host waits
    /// for it (a second or two) rather than starting from a half-swapped folder. A failure leaves the old build
    /// in place and is recorded for the next brief.
    /// </summary>
    private static void ApplyStagedUpdate(UpdateOptions options, ILogger logger)
    {
        var staged = Updates.ReadStaged();
        if (staged is null) return;
        var installed = Updates.InstalledVersion(AppContext.BaseDirectory);
        var decision = Updates.DecideAutoApply(options, Updates.InstallMethod, staged, installed, _stopReason);
        logger.LogInformation("[update] {Action} b-speak {Version}: {Reason}", decision.Apply ? "installing" : "not installing", staged.Version, decision.Reason);
        if (!decision.Apply) return;
        try
        {
            if (Updates.Install(staged, AppContext.BaseDirectory, logger))
            {
                logger.LogInformation("[update] b-speak updated from {From} to {To}. What changed: {Notes}", installed, staged.Version, staged.Notes);
                Updates.WriteRecord(new AutoUpdateRecord(true, installed ?? Updates.CurrentVersion, staged.Version, staged.Notes, null, DateTimeOffset.UtcNow));
            }
        }
        catch (Exception ex)
        {
            logger.LogError("[update] could not install b-speak {Version}: {Error}. Still on {Installed}.", staged.Version, ex.Message.TrimEnd('.'), installed);
            Updates.WriteRecord(new AutoUpdateRecord(false, installed ?? Updates.CurrentVersion, staged.Version, staged.Notes, $"installing it failed ({ex.Message.TrimEnd('.')}).", DateTimeOffset.UtcNow));
        }
    }

    internal static async Task TickAsync(RoomService room, IHostApplicationLifetime life, ILogger logger, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                room.Tick();
                if (!room.ShouldShutDown) continue;
                logger.LogInformation("[host] room is empty; stopping");
                _stopReason = StopReason.RoomEmpty;
                Stop(life);
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// The one way the host stops itself: shortly after the request, so an HTTP response in flight still reaches
    /// the CLI. <see cref="RunAsync"/> then stops the audio and clears host.json.
    /// </summary>
    private static void Stop(IHostApplicationLifetime life) =>
        _ = Task.Run(async () => { await Task.Delay(200); life.StopApplication(); });

    private static void MapApi(WebApplication app, RoomService room, IEventLog log, AudioRuntime audio, BSpeakConfig config, DateTimeOffset startedAt, Func<NetworkStatus> network)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { ok = true, pid = Environment.ProcessId, name = network().Name }));

        api.MapGet("/host", () => new HostStatus(Updates.CurrentVersion, Environment.ProcessId, startedAt, Profile.Home, _update, audio.Status, room.Status(), audio.Turns.Snapshot(), network()));
        api.MapDelete("/host", (IHostApplicationLifetime life, HttpContext ctx) =>
        {
            // No authentication yet, so only this machine may stop the host. Everything else works remotely.
            if (!RoomNetwork.IsLocalCaller(ctx.Connection.RemoteIpAddress))
                throw new DomainViolation("host-stop-local-only", "Only the machine running the host can stop it. Leave the room instead: bspeak participant delete <name>.");
            app.Logger.LogInformation("[host] stop requested; stopping");
            _stopReason = StopReason.Requested;
            Stop(life);
            return Results.Ok(new { stopping = true });
        });

        api.MapGet("/brief", async (string? @as, string? client) =>
        {
            if (config.Updates.Check && _updateCheck.IsCompleted && (_update?.CheckedAt is not { } at || DateTimeOffset.UtcNow - at > TimeSpan.FromDays(1)))
                StartUpdateCheck(config, app.Logger, CancellationToken.None); // long-running hosts recheck daily
            await Task.WhenAny(_updateCheck, Task.Delay(3000)); // the first brief after a start waits briefly for the check
            var notices = new[] { Updates.Notice(_autoUpdate), _update is { } u ? Updates.Notice(u) : null }.Where(n => n is not null);
            var notice = string.Join("\n\n", notices.Select(n => n!.Trim()));
            return Results.Text(Brief.Render(room.Status(), @as, notice.Length == 0 ? null : notice, Preferences.Load().Volume, Versions(client)), "text/markdown; charset=utf-8");
        });

        api.MapPost("/participants", (JoinRequest? body) => room.Join(body?.Name, name => Preferences.Load().Voices.GetValueOrDefault(name)));
        api.MapGet("/participants", () => room.Status().Participants);
        api.MapDelete("/participants/{name}", (string name) => { room.Leave(name); return Results.Ok(new { left = name }); });
        api.MapPatch("/participants/{name}", (string name, ParticipantPatch body) =>
        {
            if (body.Voice is null) throw new BadHttpRequestException("Nothing to change: pass voice.");
            var changed = room.ChangeVoice(name, body.Voice, audio.Voices);
            var prefs = Preferences.Load();
            prefs.Voices[changed.Name] = changed.Voice;
            prefs.Save();
            return changed;
        });

        api.MapGet("/voices", async () =>
        {
            for (var i = 0; i < 50 && audio.TtsProvider is null && audio.Status.State is not ("off" or "failed"); i++) await Task.Delay(100); // a just-started host may still be loading its voice
            var used = room.Status().Participants.ToDictionary(p => p.Voice, p => p.Name, StringComparer.OrdinalIgnoreCase);
            var voices = audio.Voices ?? config.Tts.RoomVoices;
            var provider = audio.TtsProvider ?? (audio.Status.State == "off" ? "none (audio is off)" : "starting");
            return new { provider, voices = voices.Select(v => new { name = v, usedBy = used.GetValueOrDefault(v) }) };
        });

        api.MapGet("/volume", () => new { volume = Preferences.Load().Volume });
        api.MapPut("/volume", (VolumeRequest body) =>
        {
            var prefs = Preferences.Load();
            prefs.Volume = Math.Clamp(body.Step?.ToLowerInvariant() switch
            {
                "up" => prefs.Volume + 15,
                "down" => prefs.Volume - 15,
                null => body.Volume ?? throw new BadHttpRequestException("Pass volume (0 to 100) or step (up or down)."),
                _ => throw new BadHttpRequestException("step must be up or down."),
            }, 0, 100);
            prefs.Save();
            if (audio.Render is { } render) render.Volume = prefs.Volume / 100f;
            return new { volume = prefs.Volume };
        });

        api.MapGet("/utterances", async (string @as, int? after, bool? forYou, double? wait, HttpContext ctx) =>
        {
            if (wait is not > 0) return new UtteranceBatch(room.ListUtterances(@as, after ?? 0, forYou ?? false), TimedOut: false);
            return await room.WaitForUtterancesAsync(@as, after ?? 0, forYou ?? false, Clamp(wait.Value), ctx.RequestAborted);
        });
        api.MapPost("/utterances", (UtteranceRequest body) =>
        {
            var before = room.Status().Utterances;
            room.SpeechOnset();
            room.Utterance(body.Text);
            var status = room.Status();
            return Results.Ok(new { delivered = status.Utterances > before, utteranceId = status.Utterances > before ? status.Utterances : (int?)null, listening = status.Listening });
        });

        api.MapPost("/speech", async (SpeechRequest body, double? wait, HttpContext ctx) =>
        {
            var speech = room.PostSpeech(body.As, body.Text, body.ReplyTo);
            if (wait is not > 0) return speech;
            return await room.WaitForSpeechAsync(speech.Id, Clamp(wait.Value), ctx.RequestAborted) ?? room.GetSpeech(speech.Id);
        });
        api.MapGet("/speech", (string? @as) => room.ListSpeech(@as));
        api.MapGet("/speech/{id}", async (string id, double? wait, HttpContext ctx) =>
            wait is > 0 ? await room.WaitForSpeechAsync(id, Clamp(wait.Value), ctx.RequestAborted) ?? room.GetSpeech(id) : room.GetSpeech(id));
        api.MapDelete("/speech/{id}", (string id, string @as) => { room.WithdrawSpeech(@as, id); return room.GetSpeech(id); });
        api.MapPatch("/speech/{id}", (string id, SpeechPatch body) => room.ReviseSpeech(body.As, id, body.Text));

        api.MapGet("/turns", () => room.Turns());
        api.MapPut("/turns", (TurnsRequest body) => room.SetTurnMode(body.Mode, body.As is null ? "cli" : $"cli:{body.As}"));
        api.MapPost("/turns/call", (CallOnRequest body) => room.CallOn(body.Name, body.By ?? "cli"));

        api.MapGet("/inbox", async (string @as, long? after, double? wait, HttpContext ctx) =>
            wait is > 0
                ? await room.WaitForInboxAsync(@as, after ?? 0, Clamp(wait.Value), ctx.RequestAborted)
                : room.Inbox(@as, after ?? 0));

        api.MapPost("/handoffs", (HandoffRequest body) => room.PostHandoff(body.As, body.Text, body.UtteranceId));
        api.MapGet("/handoffs", async (string? status, double? wait, HttpContext ctx) =>
        {
            HandoffStatus? filter = status is null ? null
                : Enum.TryParse<HandoffStatus>(status, ignoreCase: true, out var s) ? s
                : throw new BadHttpRequestException("status must be open, working, done or failed.");
            return wait is > 0 && filter == HandoffStatus.Open
                ? await room.WaitForOpenHandoffsAsync(Clamp(wait.Value), ctx.RequestAborted)
                : room.ListHandoffs(filter);
        });
        api.MapGet("/handoffs/{id}", (string id) => room.GetHandoff(id));
        api.MapPatch("/handoffs/{id}", (string id, HandoffPatch body) => room.UpdateHandoff(id, body.By, body.Status, body.Note));

        api.MapGet("/listening", () => Listening(room));
        api.MapPut("/listening", (ListeningRequest body) => { room.SetListening(body.On, body.As); return Listening(room); });
        api.MapPatch("/listening", (ModeRequest body) => { room.SetMode(body.Mode, body.WakeWord); return Listening(room); });

        api.MapGet("/events", async (long? after, double? wait, HttpContext ctx) =>
        {
            var from = after ?? 0;
            if (wait is > 0 && log.Head <= from)
                await Task.WhenAny(log.Changed, Task.Delay(Clamp(wait.Value), ctx.RequestAborted));
            return log.After(from).Select(e => new EventView(e.Seq, e.At, e.Event.Type, e.Event.Stream,
                JsonSerializer.SerializeToElement(e.Event, e.Event.GetType(), Profile.Json)));
        });

        api.MapGet("/devices", () => PortAudioSystem.List());
        api.MapGet("/models", () => new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, app.Logger, config.Turn).List());
    }

    /// <summary>
    /// The host's version for the brief, and the caller's when it differs: a room host on another machine may run a
    /// different build from its clients, which is allowed but worth seeing when something behaves unexpectedly.
    /// </summary>
    internal static string Versions(string? client) =>
        client is { Length: > 0 } c && c != Updates.CurrentVersion
            ? $"b-speak {Updates.CurrentVersion} on the host; your bspeak is {c}. Different versions mostly work together; if a command behaves unexpectedly, that may be why"
            : $"b-speak {Updates.CurrentVersion}";

    private static object Listening(RoomService room)
    {
        var s = room.Status();
        return new { listening = s.Listening, mode = s.Mode, wakeWord = s.WakeWord };
    }

    private static TimeSpan Clamp(double seconds) => TimeSpan.FromSeconds(Math.Min(seconds, MaxWait.TotalSeconds));

    private static Task Error(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = new ErrorBody(code, message) }, Profile.Json);
    }

    public static async Task<bool> IsAliveAsync(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            return (await http.GetAsync($"http://127.0.0.1:{port}/api/health")).IsSuccessStatusCode;
        }
        catch { return false; }
    }
}
