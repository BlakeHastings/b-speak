using System.Text.Json;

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

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static Beat E(double at, string type, object data) =>
        new(at, (screen, time) => screen.Apply(screen.Cursor + 1, time, type, JsonSerializer.SerializeToElement(data, Web)));

    private static Beat Do(double at, Action<RoomScreen> change) => new(at, (screen, _) => change(screen));

    private static Beat Host(double at, object status) =>
        new(at, (screen, _) => screen.Sync(JsonSerializer.SerializeToElement(status, Web)));

    private static readonly string[] Everyone = ["Atlas", "Nova", "Orion", "Vega", "Lyra", "Kestrel"];

    // Everyone but Orion has a wait open; Orion is off working, so the view shows them busy.
    private static object Status(string[]? here = null, bool listening = true, string turns = "open", object[]? hands = null, bool network = false) => new
    {
        version = "0.4.0",
        audio = new { state = "ready" },
        network = new { enabled = network, name = "Studio", port = 47474 },
        room = new
        {
            listening, mode = "always", turns, hands = hands ?? [],
            participants = (here ?? Everyone).Select(name => new { name, voice = "", waiting = name != "Orion" }).ToArray(),
        },
    };

    private static Beat Say(double at, string id, string who, string text, double seconds) => new(at, (screen, time) =>
    {
        foreach (var (type, offset) in new[] { ("SpeechQueued", 0.0), ("FloorGranted", 0.0), ("PlaybackStarted", 0.0) })
            screen.Apply(screen.Cursor + 1, time.AddSeconds(offset), type, JsonSerializer.SerializeToElement(new { speechId = id, participant = who, text, voice = "" }, Web));
    });

    private static Beat Played(double at, string id, string who) => E(at, "PlaybackFinished", new { speechId = id, participant = who });

    private static Beat Spoke(double at, int id, string text, string? to = null) => E(at, "UserSpoke", new { utteranceId = id, text, addressedTo = to });

    private static readonly Beat[] Script =
    [
        Host(0, Status([])),
        E(0.2, "ParticipantJoined", new { name = "Atlas", voice = "Miles" }),
        E(0.8, "ParticipantJoined", new { name = "Nova", voice = "Harper" }),
        E(1.4, "ParticipantJoined", new { name = "Orion", voice = "Maeve" }),
        E(2.0, "ParticipantJoined", new { name = "Vega", voice = "Clara" }),
        E(2.6, "ParticipantJoined", new { name = "Lyra", voice = "Ivy" }),
        E(3.2, "ParticipantJoined", new { name = "Kestrel", voice = "Rowan" }),
        Host(3.3, Status()),

        E(4.5, "UserStartedSpeaking", new { }),
        Spoke(7, 1, "Atlas, run the tests and tell me what breaks.", "Atlas"),
        Say(8, "s1", "Atlas", "On it.", 1),
        Played(9.2, "s1", "Atlas"),
        Say(13, "s2", "Atlas", "Tests finished. Two failures in the parser, both in the new string escapes, and one flaky timeout in the session tests.", 6),
        E(16, "UserStartedSpeaking", new { }),
        E(17, "SpeechInterrupted", new { speechId = "s2", participant = "Atlas", heardText = "Tests finished. Two failures in the parser," }),
        Spoke(18.5, 2, "Hold on. Nova, is the settings page done?", "Nova"),
        Say(19.5, "s3", "Nova", "Yes. The settings page is done and its tests pass.", 3),
        E(20.5, "SpeechQueued", new { speechId = "s4", participant = "Orion", text = "Lint is clean on the whole repo." }),
        Played(23, "s3", "Nova"),
        new(23.2, (screen, time) =>
        {
            screen.Apply(screen.Cursor + 1, time, "FloorGranted", JsonSerializer.SerializeToElement(new { speechId = "s4", participant = "Orion" }, Web));
            screen.Apply(screen.Cursor + 1, time.AddSeconds(0.6), "PlaybackStarted", JsonSerializer.SerializeToElement(new { speechId = "s4", participant = "Orion" }, Web));
        }),
        Played(26, "s4", "Orion"),

        Spoke(28, 3, "Hands up."),
        E(28.2, "TurnModeChanged", new { mode = "hands-up", by = "voice" }),
        E(30, "HandRaised", new { speechId = "s5", participant = "Vega" }),
        E(30, "SpeechQueued", new { speechId = "s5", participant = "Vega", text = "One thing on the schema migration before you merge." }),
        E(32, "HandRaised", new { speechId = "s6", participant = "Lyra" }),
        E(32, "SpeechQueued", new { speechId = "s6", participant = "Lyra", text = "The docs build is red since this morning." }),
        E(33.5, "HandRaised", new { speechId = "s7", participant = "Kestrel" }),
        E(33.5, "SpeechQueued", new { speechId = "s7", participant = "Kestrel", text = "I can take the flaky timeout." }),
        Host(34, Status(turns: "hands-up", hands: [new { speechId = "s5", participant = "Vega" }, new { speechId = "s6", participant = "Lyra" }, new { speechId = "s7", participant = "Kestrel" }])),
        E(35, "UserStartedSpeaking", new { }),
        Spoke(36.5, 4, "Vega, go ahead.", "Vega"),
        E(36.6, "HandCalledOn", new { speechId = "s5", participant = "Vega", by = "voice" }),
        new(37, (screen, time) =>
        {
            screen.Apply(screen.Cursor + 1, time, "FloorGranted", JsonSerializer.SerializeToElement(new { speechId = "s5", participant = "Vega" }, Web));
            screen.Apply(screen.Cursor + 1, time, "PlaybackStarted", JsonSerializer.SerializeToElement(new { speechId = "s5", participant = "Vega" }, Web));
        }),
        Played(41, "s5", "Vega"),
        E(42, "HandoffPosted", new { from = "Atlas", handoffId = "h1", text = "Fix the parser's string escapes." }),
        E(44, "HandoffUpdated", new { handoffId = "h1", status = "working", by = "worker" }),
        E(46, "ListeningPaused", new { }),
        Host(46, Status(listening: false, turns: "hands-up", hands: [new { speechId = "s6", participant = "Lyra" }, new { speechId = "s7", participant = "Kestrel" }])),
        E(49, "ListeningResumed", new { }),
        Host(49, Status(turns: "hands-up", hands: [new { speechId = "s6", participant = "Lyra" }, new { speechId = "s7", participant = "Kestrel" }])),

        Do(52, s => s.Disconnected = "No b-speak room answers for 'Studio' yet. Trying again."),
        new(55, (screen, time) =>
        {
            screen.Clear();
            screen.Disconnected = null;
            screen.Remote = "Studio (192.168.1.20:47474)";
            screen.Sync(JsonSerializer.SerializeToElement(Status(["Atlas", "Nova", "Orion"], network: true), Web));
            foreach (var (name, voice) in new[] { ("Atlas", "Miles"), ("Nova", "Harper"), ("Orion", "Maeve") })
                screen.Apply(screen.Cursor + 1, time, "ParticipantJoined", JsonSerializer.SerializeToElement(new { name, voice }, Web));
        }),
        E(57, "HandoffUpdated", new { handoffId = "h1", status = "done", by = "worker", note = "Fixed. The escape table was missing the unicode case." }),
        Say(58, "s8", "Atlas", "The parser fix is in. All tests pass now, including the flaky one.", 4),
        Played(62.5, "s8", "Atlas"),
        E(64, "UserStartedSpeaking", new { }),
        Spoke(66, 5, "Great. Nova, ship it.", "Nova"),
        Say(67, "s9", "Nova", "Shipping. I will tell you when the release is out.", 3),
        Played(70.5, "s9", "Nova"),
        E(72, "ParticipantLeft", new { name = "Orion", reason = "left" }),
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
