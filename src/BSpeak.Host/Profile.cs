using System.Text.Json;
using System.Text.Json.Serialization;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Host;

/// <summary>Room settings (the <c>room</c> section of config.json).</summary>
public sealed class RoomOptions
{
    /// <summary>
    /// What the room is called on the network: remote agents can join by this name, and <c>bspeak room list</c>
    /// shows it. Defaults to the machine name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The gap before an agent may speak after another agent's speech ends, and after a typed utterance. After you
    /// speak into the mic, the <c>turn</c> settings decide instead.
    /// </summary>
    public int UserGapMs { get; set; } = 700;

    /// <summary>Start talking again within this long after an utterance and what you say continues it.</summary>
    public int ContinuationWindowMs { get; set; } = 3000;

    public int IdleTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// Seconds the room must stay empty, once someone has been in it, before the host stops itself.
    /// Null or 0 keeps the host running until <c>bspeak host delete</c>.
    /// </summary>
    public int? ShutdownWhenEmptySeconds { get; set; } = 10;
    public int MaxSpeechLength { get; set; } = 600;
    public List<string> PausePhrases { get; set; } = ["stop listening", "pause listening"];
    public List<string> ResumePhrases { get; set; } = ["start listening", "resume listening"];
}

/// <summary>Everything in ~/.bspeak/config.json.</summary>
public sealed class BSpeakConfig
{
    /// <summary>
    /// Port the host listens on. 0 picks a free port each start on localhost, or <see cref="RoomNetwork.DefaultPort"/>
    /// in network mode, where remote clients need a port they can know.
    /// </summary>
    public int Port { get; set; }

    /// <summary>Network mode: <c>host.network</c>.</summary>
    public HostSettings Host { get; set; } = new();

    /// <summary>Which room this machine's commands go to: <c>client.room</c>.</summary>
    public ClientSettings Client { get; set; } = new();

    public RoomOptions Room { get; set; } = new();
    public AudioOptions Audio { get; set; } = new();
    public SttOptions Stt { get; set; } = new();
    public TtsOptions Tts { get; set; } = new();
    public TurnOptions Turn { get; set; } = new();
    public UpdateOptions Updates { get; set; } = new();

    public RoomSettings ToRoomSettings() => new(
        TimeSpan.FromMilliseconds(Room.UserGapMs),
        TimeSpan.FromMinutes(Room.IdleTimeoutMinutes),
        Tts.RoomVoices,
        new ControlPhrases(Room.PausePhrases, Room.ResumePhrases))
    {
        ContinuationWindow = TimeSpan.FromMilliseconds(Room.ContinuationWindowMs),
        // The capture side releases the floor at the latest at the cap (or the fixed gap), counted from audio that
        // ended before the transcript arrived; the room waits a little longer than that on its own clock.
        FloorHoldCeiling = TimeSpan.FromMilliseconds(Math.Max(Turn.FloorCapMs, Turn.FloorFallbackGapMs) + 500),
    };

    /// <summary>The early end settings, from <see cref="Turn"/>.</summary>
    public EarlyEndOptions ToEarlyEndOptions() => new() { MinSilenceMs = Turn.EarlyEndMinSilenceMs, Threshold = Turn.EarlyEndThreshold };

    /// <summary>The capture side's floor rule settings, from <see cref="Turn"/>.</summary>
    public FloorOptions ToFloorOptions() => new()
    {
        MinSilenceMs = Turn.FloorMinSilenceMs,
        Threshold = Turn.FloorThreshold,
        RecheckMs = Turn.FloorRecheckMs,
        CapMs = Turn.FloorCapMs,
        FallbackGapMs = Turn.FloorFallbackGapMs,
    };

    public SpeechRules ToSpeechRules() => new(Room.MaxSpeechLength);

    /// <summary>The room's name: <c>room.name</c>, or the machine name.</summary>
    public string RoomName() => string.IsNullOrWhiteSpace(Room.Name) ? Environment.MachineName : Room.Name.Trim();

    /// <summary>The port to listen on: <paramref name="requested"/>, else <see cref="Port"/>, else the network default in network mode.</summary>
    public int ListenPort(int? requested, bool network) => requested ?? (Port != 0 || !network ? Port : RoomNetwork.DefaultPort);

    /// <summary>The grace period before an empty room stops the host, or null when that is turned off.</summary>
    public TimeSpan? ShutdownWhenEmpty() => Room.ShutdownWhenEmptySeconds is int s and > 0 ? TimeSpan.FromSeconds(s) : null;
}

/// <summary>Where the host is listening, written while it runs.</summary>
public sealed record HostInfo(int Port, int Pid, DateTimeOffset StartedAt);

/// <summary>The per-user b-speak folder: ~/.bspeak, or BSPEAK_HOME when set.</summary>
public static class Profile
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        TypeInfoResolver = HostJson.Default,
    };

    /// <summary>Writes <paramref name="value"/> with <see cref="Json"/>.</summary>
    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json.Info<T>());

    /// <summary>Reads <paramref name="json"/> with <see cref="Json"/>.</summary>
    public static T? FromJson<T>(string json) => JsonSerializer.Deserialize(json, Json.Info<T>());

    public static string Home => Environment.GetEnvironmentVariable("BSPEAK_HOME") is { Length: > 0 } h
        ? h
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak");

    public static string ConfigPath => Path.Combine(Home, "config.json");
    public static string HostInfoPath => Path.Combine(Home, "host.json");
    public static string LogPath => Path.Combine(Home, "host.log");
    public static string ModelsDir => Path.Combine(Home, "models");

    /// <summary>
    /// The file written on first run. It sets nothing, so every setting keeps tracking the built-in default
    /// until you choose to override it; the comments show the settings people usually change.
    /// </summary>
    public const string StarterConfig = """
        // b-speak settings. Anything you leave out uses the built-in default.
        // Restart the host after editing: bspeak host delete (the next command starts it again).
        // All settings: bspeak config get
        {
          // "audio": { "inputDevice": "default", "outputDevice": "default", "endOfTurnSilenceMs": 750 },
          // When an agent may start talking after you stop: Smart Turn hears whether you finished.
          // "turn": { "smartTurn": true, "floorMinSilenceMs": 1200, "floorThreshold": 0.7, "floorCapMs": 2500 },
          // Speech to text and the voices: bspeak model patch asks, or changes them here for you.
          // "stt": { "provider": "whisper", "model": "small.en", "backend": "auto" },
          // Let agents on other machines join (no authentication: anyone on the network can listen and speak).
          // "host": { "network": true }, "room": { "name": "Desk" },
          // Send this machine's commands to a room on another machine (or set BSPEAK_ROOM):
          // "client": { "room": "Desk" },
          // Text to speech providers are tried in order; the first that runs on this machine speaks,
          // and if it fails later the next one takes over.
          // Default: Gradium's streaming server in Docker (started for you), then their CLI, then Kokoro.
          // "tts": { "providers": ["phonon-server", "phonon", "kokoro"], "phonon": { "voices": ["Miles", "Harper"] }, "kokoro": { "speed": 1.1 } },
          // Any other OpenAI-compatible server: "tts": { "providers": ["openai", "kokoro"], "openAi": { "endpoint": "http://host:port/v1", "streaming": true } },
        }
        """;

    private static readonly JsonSerializerOptions ReadOptions = new(Json) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Loads config.json, writing the starter file there first if it does not exist yet.</summary>
    public static BSpeakConfig LoadConfig()
    {
        Directory.CreateDirectory(Home);
        if (!File.Exists(ConfigPath)) File.WriteAllText(ConfigPath, StarterConfig);
        return JsonSerializer.Deserialize(File.ReadAllText(ConfigPath), ReadOptions.Info<BSpeakConfig>()) ?? new BSpeakConfig();
    }

    public static HostInfo? ReadHostInfo()
    {
        try { return File.Exists(HostInfoPath) ? Profile.FromJson<HostInfo>(File.ReadAllText(HostInfoPath)) : null; }
        catch { return null; }
    }

    public static void WriteHostInfo(HostInfo info)
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(HostInfoPath, Profile.ToJson(info));
    }

    public static void ClearHostInfo(int pid)
    {
        if (ReadHostInfo()?.Pid == pid) File.Delete(HostInfoPath);
    }
}

/// <summary>
/// Choices made while talking that should survive a restart (~/.bspeak/preferences.json): the playback volume,
/// and the voice each agent name last chose.
/// </summary>
public sealed class Preferences
{
    private static readonly object Gate = new();

    /// <summary>Playback volume, 0 to 100.</summary>
    public int Volume { get; set; } = 100;

    public Dictionary<string, string> Voices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static string FilePath => Path.Combine(Profile.Home, "preferences.json");

    public static Preferences Load()
    {
        lock (Gate)
        {
            try
            {
                var loaded = File.Exists(FilePath) ? Profile.FromJson<Preferences>(File.ReadAllText(FilePath)) : null;
                if (loaded is null) return new Preferences();
                loaded.Voices = new Dictionary<string, string>(loaded.Voices, StringComparer.OrdinalIgnoreCase);
                return loaded;
            }
            catch { return new Preferences(); }
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Profile.Home);
            File.WriteAllText(FilePath, Profile.ToJson(this));
        }
    }
}
