using System.Text.Json;
using System.Text.Json.Nodes;

namespace BSpeak.Cli.Tui;

/// <summary>
/// <c>bspeak room tui --demo</c>: a scripted room with no host and no audio, so the look can be judged without a
/// live session. Six agents join, talk, get interrupted, raise hands and hand work off; then the room drops and
/// comes back as a remote room. It loops.
/// </summary>
public static class RoomDemo
{
    /// <summary>The demo's clock starts here; tests and previews pin the time zone to UTC.</summary>
    public static readonly DateTimeOffset Start = new(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);

    /// <summary>How long one pass of the script lasts, in seconds, before it starts over.</summary>
    public const double Length = 78;

    private sealed record Beat(double At, Action<RoomScreen, DateTimeOffset> Do);

    /// <summary>A JSON object with these properties, in this order: the shape the host's events and status have.</summary>
    private static JsonObject O(params (string Key, JsonNode? Value)[] properties)
    {
        var o = new JsonObject();
        foreach (var (key, value) in properties) o[key] = value;
        return o;
    }

    /// <summary>The element a screen reads, as if it had come from the host.</summary>
    private static JsonElement El(JsonNode node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static Beat E(double at, string type, JsonObject data) =>
        new(at, (screen, time) => screen.Apply(screen.Cursor + 1, time, type, El(data)));

    private static Beat Do(double at, Action<RoomScreen> change) => new(at, (screen, _) => change(screen));

    private static Beat Host(double at, JsonObject status) =>
        new(at, (screen, _) => screen.Sync(El(status)));

    private static readonly string[] Everyone = ["Atlas", "Nova", "Orion", "Vega", "Lyra", "Kestrel"];

    // Everyone but Orion has a wait open; Orion is off working, so the view shows them busy.
    private static JsonObject Status(string[]? here = null, bool listening = true, string turns = "open", JsonObject[]? hands = null, bool network = false) => O(
        ("version", "0.4.0"),
        ("audio", O(("state", "ready"), ("sttBackend", O(("setting", "auto"), ("uses", "vulkan"))))),
        ("network", O(("enabled", network), ("name", "Studio"), ("port", 47474))),
        ("room", O(
            ("listening", listening), ("mode", "always"), ("turns", turns), ("hands", new JsonArray([.. hands ?? []])),
            ("participants", new JsonArray([.. (here ?? Everyone).Select(name => O(("name", name), ("voice", ""), ("waiting", name != "Orion")))])))));

    private static Beat Say(double at, string id, string who, string text, double seconds) => new(at, (screen, time) =>
    {
        foreach (var (type, offset) in new[] { ("SpeechQueued", 0.0), ("FloorGranted", 0.0), ("PlaybackStarted", 0.0) })
            screen.Apply(screen.Cursor + 1, time.AddSeconds(offset), type, El(O(("speechId", id), ("participant", who), ("text", text), ("voice", ""))));
    });

    private static Beat Played(double at, string id, string who) => E(at, "PlaybackFinished", O(("speechId", id), ("participant", who)));

    private static Beat Spoke(double at, int id, string text, string? to = null) => E(at, "UserSpoke", O(("utteranceId", id), ("text", text), ("addressedTo", to)));

    private static readonly Beat[] Script =
    [
        Host(0, Status([])),
        E(0.2, "ParticipantJoined", O(("name", "Atlas"), ("voice", "Miles"))),
        E(0.8, "ParticipantJoined", O(("name", "Nova"), ("voice", "Harper"))),
        E(1.4, "ParticipantJoined", O(("name", "Orion"), ("voice", "Maeve"))),
        E(2.0, "ParticipantJoined", O(("name", "Vega"), ("voice", "Clara"))),
        E(2.6, "ParticipantJoined", O(("name", "Lyra"), ("voice", "Ivy"))),
        E(3.2, "ParticipantJoined", O(("name", "Kestrel"), ("voice", "Rowan"))),
        Host(3.3, Status()),

        E(4.5, "UserStartedSpeaking", O()),
        Spoke(7, 1, "Atlas, run the tests and tell me what breaks.", "Atlas"),
        Say(8, "s1", "Atlas", "On it.", 1),
        Played(9.2, "s1", "Atlas"),
        Say(13, "s2", "Atlas", "Tests finished. Two failures in the parser, both in the new string escapes, and one flaky timeout in the session tests.", 6),
        E(16, "UserStartedSpeaking", O()),
        E(17, "SpeechInterrupted", O(("speechId", "s2"), ("participant", "Atlas"), ("heardText", "Tests finished. Two failures in the parser,"))),
        Spoke(18.5, 2, "Hold on. Nova, is the settings page done?", "Nova"),
        Say(19.5, "s3", "Nova", "Yes. The settings page is done and its tests pass.", 3),
        E(20.5, "SpeechQueued", O(("speechId", "s4"), ("participant", "Orion"), ("text", "Lint is clean on the whole repo."))),
        Played(23, "s3", "Nova"),
        new(23.2, (screen, time) =>
        {
            screen.Apply(screen.Cursor + 1, time, "FloorGranted", El(O(("speechId", "s4"), ("participant", "Orion"))));
            screen.Apply(screen.Cursor + 1, time.AddSeconds(0.6), "PlaybackStarted", El(O(("speechId", "s4"), ("participant", "Orion"))));
        }),
        Played(26, "s4", "Orion"),

        Spoke(28, 3, "Hands up."),
        E(28.2, "TurnModeChanged", O(("mode", "hands-up"), ("by", "voice"))),
        E(30, "HandRaised", O(("speechId", "s5"), ("participant", "Vega"))),
        E(30, "SpeechQueued", O(("speechId", "s5"), ("participant", "Vega"), ("text", "One thing on the schema migration before you merge."))),
        E(32, "HandRaised", O(("speechId", "s6"), ("participant", "Lyra"))),
        E(32, "SpeechQueued", O(("speechId", "s6"), ("participant", "Lyra"), ("text", "The docs build is red since this morning."))),
        E(33.5, "HandRaised", O(("speechId", "s7"), ("participant", "Kestrel"))),
        E(33.5, "SpeechQueued", O(("speechId", "s7"), ("participant", "Kestrel"), ("text", "I can take the flaky timeout."))),
        Host(34, Status(turns: "hands-up", hands: [O(("speechId", "s5"), ("participant", "Vega")), O(("speechId", "s6"), ("participant", "Lyra")), O(("speechId", "s7"), ("participant", "Kestrel"))])),
        E(35, "UserStartedSpeaking", O()),
        Spoke(36.5, 4, "Vega, go ahead.", "Vega"),
        E(36.6, "HandCalledOn", O(("speechId", "s5"), ("participant", "Vega"), ("by", "voice"))),
        new(37, (screen, time) =>
        {
            screen.Apply(screen.Cursor + 1, time, "FloorGranted", El(O(("speechId", "s5"), ("participant", "Vega"))));
            screen.Apply(screen.Cursor + 1, time, "PlaybackStarted", El(O(("speechId", "s5"), ("participant", "Vega"))));
        }),
        Played(41, "s5", "Vega"),
        E(42, "HandoffPosted", O(("from", "Atlas"), ("handoffId", "h1"), ("text", "Fix the parser's string escapes."))),
        E(44, "HandoffUpdated", O(("handoffId", "h1"), ("status", "working"), ("by", "worker"))),
        E(46, "ListeningPaused", O()),
        Host(46, Status(listening: false, turns: "hands-up", hands: [O(("speechId", "s6"), ("participant", "Lyra")), O(("speechId", "s7"), ("participant", "Kestrel"))])),
        E(49, "ListeningResumed", O()),
        Host(49, Status(turns: "hands-up", hands: [O(("speechId", "s6"), ("participant", "Lyra")), O(("speechId", "s7"), ("participant", "Kestrel"))])),

        Do(52, s => s.Disconnected = "No b-speak room answers for 'Studio' yet. Trying again."),
        new(55, (screen, time) =>
        {
            screen.Clear();
            screen.Disconnected = null;
            screen.Remote = "Studio (192.168.1.20:47474)";
            screen.Sync(El(Status(["Atlas", "Nova", "Orion"], network: true)));
            foreach (var (name, voice) in new[] { ("Atlas", "Miles"), ("Nova", "Harper"), ("Orion", "Maeve") })
                screen.Apply(screen.Cursor + 1, time, "ParticipantJoined", El(O(("name", name), ("voice", voice))));
        }),
        E(57, "HandoffUpdated", O(("handoffId", "h1"), ("status", "done"), ("by", "worker"), ("note", "Fixed. The escape table was missing the unicode case."))),
        Say(58, "s8", "Atlas", "The parser fix is in. All tests pass now, including the flaky one.", 4),
        Played(62.5, "s8", "Atlas"),
        E(64, "UserStartedSpeaking", O()),
        Spoke(66, 5, "Great. Nova, ship it.", "Nova"),
        Say(67, "s9", "Nova", "Shipping. I will tell you when the release is out.", 3),
        Played(70.5, "s9", "Nova"),
        E(72, "ParticipantLeft", O(("name", "Orion"), ("reason", "left"))),
    ];

    /// <summary>A fresh screen with the script played up to <paramref name="seconds"/> in.</summary>
    public static RoomScreen At(double seconds, TimeZoneInfo? zone = null)
    {
        var screen = new RoomScreen { Volume = 80, Zone = zone ?? TimeZoneInfo.Local };
        Play(screen, 0, seconds);
        return screen;
    }

    /// <summary>Applies the beats due after <paramref name="from"/> up to <paramref name="to"/> seconds.</summary>
    public static void Play(RoomScreen screen, double from, double to)
    {
        foreach (var beat in Script)
            if (beat.At > from && beat.At <= to || from == 0 && beat.At == 0)
                beat.Do(screen, Start.AddSeconds(beat.At));
    }
}
