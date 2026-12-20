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
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
/// <summary>A change to the running host: share the room on the network (on <c>Port</c>, or the usual port) or stop sharing it.</summary>
public sealed record HostPatch(bool? Network, int? Port);
public sealed record ErrorBody(string Code, string Message);
/// <summary>What the API answers when it refuses a request: <c>{ "error": { "code", "message" } }</c>.</summary>
public sealed record ErrorResponse(ErrorBody Error);
public sealed record HealthResponse(bool Ok, int Pid, string Name);
public sealed record StoppingResponse(bool Stopping);
public sealed record LeftResponse(string Left);
public sealed record VoiceUse(string Name, string? UsedBy);
public sealed record VoicesResponse(string Provider, IEnumerable<VoiceUse> Voices);
public sealed record VolumeResponse(int Volume);
public sealed record UtterancePosted(bool Delivered, int? UtteranceId, bool Listening);
public sealed record ListeningView(bool Listening, ListeningMode Mode, string? WakeWord);
public sealed record EventView(long Seq, DateTimeOffset At, string Type, string Stream, JsonElement Data);
/// <param name="TurnTaking">Live counts from the capture side: commits, barge-ins, and the probable cut-off heuristics.</param>
public sealed record HostStatus(string Version, int Pid, DateTimeOffset StartedAt, string Profile, UpdateStatus? Update, AudioStatus Audio, RoomStatus Room, TurnStats TurnTaking, NetworkStatus Network);

/// <summary>Whether the room is shared on the network right now, so agents on other machines can join, and how they reach it.</summary>
/// <param name="Name">The room's name, which remote agents can join by.</param>
/// <param name="Port">The port it is shared on; 0 while it is not.</param>
/// <param name="Addresses">This machine's LAN addresses (while shared only).</param>
public sealed record NetworkStatus(bool Enabled, string Name, int Port, IReadOnlyList<string> Addresses);

/// <summary>
/// The resident host: one per machine. Owns the room, the audio runtime and an HTTP API that the CLI (and
/// later an MCP server) talks to: always on localhost, and on every interface too while the room is shared (<see cref="NetworkSharing"/>). Mirrors the CLI's resources: <c>bspeak speech post</c>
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

        using var loggers = LoggerFactory.Create(b =>
        {
            if (!quiet) b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
            b.AddProvider(new FileLoggerProvider(Profile.LogPath));
            b.AddFilter("Microsoft", LogLevel.Warning);
        });
        var logger = loggers.CreateLogger("bspeak");
        var router = new PlaybackRouter();
        var fallback = new SimulatedPlayback(logger);
        var log = new InMemoryEventLog();
        var room = new RoomService(config.ToRoomSettings(), config.ToSpeechRules(), new SystemClock(), log, router, config.ShutdownWhenEmpty());
        fallback.Attach(room);
        var audio = new AudioRuntime(config, room, router, fallback, logger);
        var startedAt = DateTimeOffset.Now;
        var runId = Guid.NewGuid().ToString("N");

        // Both servers stop the host through the localhost server's lifetime, the one this method waits on.
        IHostApplicationLifetime? life = null;
        NetworkSharing? sharing = null;
        void Map(RouteGroupBuilder group, bool viaNetwork) => MapApi(group, room, log, audio, config, startedAt, sharing!, () => life!, logger, viaNetwork);
        sharing = new NetworkSharing(config, port,
            (url, closing) => Build(url, loggers, closing, group => Map(group, viaNetwork: true)),
            actual => new RoomAnnouncement(runId, roomName, actual, Updates.CurrentVersion, room.Status().Participants.Count),
            logger);

        // This machine's own commands always use the localhost server. A host started shared gives the port it was
        // asked for to the network server, so the localhost one takes a free port.
        var localPort = network ? 0 : config.ListenPort(port, network: false);
        var app = Build($"http://127.0.0.1:{localPort}", loggers, CancellationToken.None, group => Map(group, viaNetwork: false), ownLifetime: true);
        life = app.Lifetime;

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
        try { await app.StartAsync(ct); }
        catch (IOException ex)
        {
            logger.LogError("[host] could not listen on port {Port}: {Error}", localPort, ex.Message);
            Console.Error.WriteLine($"b-speak could not listen on port {localPort}: {ex.Message}");
            return 1;
        }
        var actualPort = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        sharing.LocalPort = actualPort;
        logger.LogInformation("[host] b-speak listening on http://127.0.0.1:{Port} (pid {Pid}); log at {Log}", actualPort, Environment.ProcessId, Profile.LogPath);
        if (network)
        {
            try { await sharing.StartAsync(port); }
            catch (DomainViolation v)
            {
                logger.LogError("[host] {Error}", v.Message);
                Console.Error.WriteLine(v.Message);
                await app.StopAsync(CancellationToken.None);
                return 1;
            }
        }
        // Sharing ends as soon as the host starts stopping, so waits from other machines end with it.
        app.Lifetime.ApplicationStopping.Register(() => _ = sharing.StopAsync());

        _stopReason = StopReason.Other;
        if ((_autoUpdate = Updates.TakeRecord()) is { } record)
            logger.LogInformation("[update] last automatic update: {Result} {From} to {To}{Error}", record.Installed ? "installed" : "failed,", record.From, record.To, record.Error is null ? "" : $" ({record.Error})");
        var audioTask = audio.RunAsync(stopping.Token);
        var tickTask = TickAsync(room, app.Lifetime, logger, stopping.Token);
        if (config.Updates.Check) StartUpdateCheck(config, logger, stopping.Token);
        // Announced last, once audio has its first state, so the first status a client reads is settled.
        Profile.WriteHostInfo(new HostInfo(actualPort, Environment.ProcessId, startedAt));
        try { await app.WaitForShutdownAsync(ct); }
        finally
        {
            stopping.Cancel();
            await sharing.StopAsync();
            await Task.WhenAll(audioTask, tickTask).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            ApplyStagedUpdate(config.Updates, logger);
            Profile.ClearHostInfo(Environment.ProcessId);
        }
        return 0;
    }

    /// <summary>
    /// One HTTP server for the API: the localhost server, or the network server while the room is shared. Both log
    /// through the host's loggers and map the same API onto the same room. <paramref name="closing"/> ends the
    /// server's requests early, long polls included, when it is about to stop: they answer <c>network-off</c>, which
    /// the CLI turns into exit 5. Only the localhost server keeps the default lifetime, so Ctrl+C stops the host
    /// through it and never stops the network server behind the host's back.
    /// </summary>
    internal static WebApplication Build(string url, ILoggerFactory loggers, CancellationToken closing, Action<RouteGroupBuilder> map, bool ownLifetime = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Replace(ServiceDescriptor.Singleton(loggers));
        if (!ownLifetime) builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, BorrowedLifetime>());
        builder.WebHost.UseUrls(url);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Profile.Json.PropertyNamingPolicy;
            o.SerializerOptions.Encoder = Profile.Json.Encoder;
            foreach (var c in Profile.Json.Converters) o.SerializerOptions.Converters.Add(c);
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, HostJson.Default);
        });

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var aborted = ctx.RequestAborted;
            using var linked = closing.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(aborted, closing) : null;
            if (linked is not null) ctx.RequestAborted = linked.Token;
            try
            {
                closing.ThrowIfCancellationRequested();
                await next(ctx);
            }
            catch (DomainViolation v) { await Error(ctx, 422, v.Code, v.Message); }
            catch (NotFoundException n) { await Error(ctx, 404, n.Code, n.Message); }
            catch (BadHttpRequestException b) { await Error(ctx, 400, "bad-request", b.Message); }
            catch (JsonException j) { await Error(ctx, 400, "bad-request", j.Message); }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested) { }
            catch (OperationCanceledException) when (closing.IsCancellationRequested && !ctx.Response.HasStarted)
            {
                await Error(ctx, 503, "network-off", "This room stopped sharing on the network, so it cannot be reached from other machines until it is shared again.");
            }
        });
        map(app.MapGroup("/api"));
        return app;
    }

    /// <summary>The network server's lifetime: it starts and stops only when <see cref="NetworkSharing"/> says so.</summary>
    private sealed class BorrowedLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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

    /// <param name="viaNetwork">True for the network server: a request there that stops sharing must not wait for that server to stop.</param>
    private static void MapApi(RouteGroupBuilder api, RoomService room, IEventLog log, AudioRuntime audio, BSpeakConfig config, DateTimeOffset startedAt,
        NetworkSharing sharing, Func<IHostApplicationLifetime> life, ILogger logger, bool viaNetwork)
    {
        api.MapGet("/health", () => Results.Ok(new HealthResponse(true, Environment.ProcessId, sharing.Status.Name)));

        HostStatus Status() => new(Updates.CurrentVersion, Environment.ProcessId, startedAt, Profile.Home, _update, audio.Status, room.Status(), audio.Turns.Snapshot(), sharing.Status);
        api.MapGet("/host", Status);
        api.MapDelete("/host", (HttpContext ctx) =>
        {
            // No authentication yet, so only this machine may stop the host. Everything else works remotely.
            if (!RoomNetwork.IsLocalCaller(ctx.Connection.RemoteIpAddress))
                throw new DomainViolation("host-stop-local-only", "Only the machine running the host can stop it. Leave the room instead: bspeak participant delete <name>.");
            logger.LogInformation("[host] stop requested; stopping");
            _stopReason = StopReason.Requested;
            Stop(life());
            return Results.Ok(new StoppingResponse(true));
        });
        api.MapPatch("/host", async (HostPatch body, HttpContext ctx) =>
        {
            // Sharing decides who can reach the room, so like stopping it, only this machine may change it.
            if (!RoomNetwork.IsLocalCaller(ctx.Connection.RemoteIpAddress))
                throw new DomainViolation("host-network-local-only", "Only the machine running the host can share the room on the network or stop sharing it.");
            if (body.Network is not { } on) throw new BadHttpRequestException("Nothing to change: pass network (true or false).");
            if (on) await sharing.StartAsync(body.Port);
            else
            {
                if (body.Port is not null) throw new BadHttpRequestException("port goes with network: true.");
                var stopped = sharing.StopAsync();
                // Stopping the network server waits for its requests, this one included, so there it finishes after the reply.
                if (!viaNetwork) await stopped;
                return Status() with { Network = new NetworkStatus(false, sharing.Status.Name, 0, []) };
            }
            return Status();
        });

        api.MapGet("/brief", async (string? @as, string? client) =>
        {
            if (config.Updates.Check && _updateCheck.IsCompleted && (_update?.CheckedAt is not { } at || DateTimeOffset.UtcNow - at > TimeSpan.FromDays(1)))
                StartUpdateCheck(config, logger, CancellationToken.None); // long-running hosts recheck daily
            // The first brief after a start waits briefly for the check, and for what speech to text runs on.
            await Task.WhenAny(Task.WhenAll(_updateCheck, audio.SttDecided), Task.Delay(3000));
            var notices = new[] { Updates.Notice(_autoUpdate), _update is { } u ? Updates.Notice(u) : null }.Where(n => n is not null);
            var notice = string.Join("\n\n", notices.Select(n => n!.Trim()));
            return Results.Text(Brief.Render(room.Status(), @as, notice.Length == 0 ? null : notice, Preferences.Load().Volume, Versions(client), SpeechToTextNote(audio.Status.SttBackend)), "text/markdown; charset=utf-8");
        });

        api.MapPost("/participants", (JoinRequest? body) => room.Join(body?.Name, name => Preferences.Load().Voices.GetValueOrDefault(name)));
        api.MapGet("/participants", () => room.Status().Participants);
        api.MapDelete("/participants/{name}", (string name) => { room.Leave(name); return Results.Ok(new LeftResponse(name)); });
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
            return new VoicesResponse(provider, voices.Select(v => new VoiceUse(v, used.GetValueOrDefault(v))));
        });

        api.MapGet("/volume", () => new VolumeResponse(Preferences.Load().Volume));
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
            return new VolumeResponse(prefs.Volume);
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
            return Results.Ok(new UtterancePosted(status.Utterances > before, status.Utterances > before ? status.Utterances : null, status.Listening));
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
                JsonSerializer.SerializeToElement(e.Event, Profile.Json.GetTypeInfo(e.Event.GetType()))));
        });

        api.MapGet("/devices", () => PortAudioSystem.List());
        api.MapGet("/models", () => new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, logger, config.Turn).List());
    }

    /// <summary>
    /// The brief's line about speech to text, only when it runs on the CPU and nobody chose that: one line, so an agent
    /// can tell the user once. Null otherwise.
    /// </summary>
    internal static string? SpeechToTextNote(SttBackendStatus? backend) => backend is { Unexpected: true }
        ? $"on the CPU, so the user waits seconds longer for every reply. {backend.Detail} {backend.Fix} Tell the user once, in one short sentence, and leave the fix to them: restarting the host ends this room. If they are fine with the CPU, `bspeak model patch --backend cpu` stops this line."
        : null;

    /// <summary>
    /// The host's version for the brief, and the caller's when it differs: a room host on another machine may run a
    /// different build from its clients, which is allowed but worth seeing when something behaves unexpectedly.
    /// </summary>
    internal static string Versions(string? client) =>
        client is { Length: > 0 } c && c != Updates.CurrentVersion
            ? $"b-speak {Updates.CurrentVersion} on the host; your bspeak is {c}. Different versions mostly work together; if a command behaves unexpectedly, that may be why"
            : $"b-speak {Updates.CurrentVersion}";

    private static ListeningView Listening(RoomService room)
    {
        var s = room.Status();
        return new ListeningView(s.Listening, s.Mode, s.WakeWord);
    }

    private static TimeSpan Clamp(double seconds) => TimeSpan.FromSeconds(Math.Min(seconds, MaxWait.TotalSeconds));

    private static Task Error(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new ErrorResponse(new ErrorBody(code, message)), Profile.Json.Info<ErrorResponse>());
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
