using System.Diagnostics;
using System.Text.Json.Nodes;
using BSpeak.Cli.Ui;
using BSpeak.Host;

namespace BSpeak.Cli.Tests;

/// <summary>The screens the commands a person runs show at a terminal: what they say, and that they fit.</summary>
public sealed class PersonScreenTests
{
    private static readonly Caps Plain = Caps.Plain();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T10:42:00-06:00");

    private static JsonNode HostJson(bool shared = false, string audio = "ready", string? error = null, params string[] people) => JsonNode.Parse($$"""
        {
          "version": "0.4.0", "pid": 4242, "startedAt": "2026-12-18T10:30:00-06:00", "profile": "/home/you/.bspeak", "update": null,
          "audio": { "state": "{{audio}}", "error": {{(error is null ? "null" : $"\"{error}\"")}}, "input": {{(audio == "ready" ? "\"Microphone (Yeti Classic)\"" : "null")}},
                     "output": {{(audio == "ready" ? "\"Headset Earphone (CORSAIR VIRTUOSO)\"" : "null")}}, "stt": "whisper small.en", "tts": "phonon", "ttsSkipped": [], "recording": null, "floor": null },
          "room": { "participants": [{{string.Join(",", people.Select(p => $$"""{ "name": "{{p}}", "voice": "Miles", "lastSeen": "2026-12-18T16:41:00Z", "waiting": true }"""))}}],
                    "listening": true, "mode": "always", "wakeWord": null, "turns": "open", "hands": [] },
          "network": { "enabled": {{(shared ? "true" : "false")}}, "name": "Studio", "port": {{(shared ? 47474 : 0)}}, "addresses": [{{(shared ? "\"192.168.1.20\", \"10.0.0.5\"" : "")}}] }
        }
        """)!;

    private static string Text(IEnumerable<Line> lines) => string.Join("\n", lines.Select(l => l.Plain.TrimEnd()));

    private static void FitsIn80(IEnumerable<Line> lines) => Assert.All(lines, l => Assert.True(l.Width <= 80, $"{l.Width} columns: {l.Plain}"));

    [Fact]
    public void A_shared_room_says_how_to_join_and_that_there_is_no_authentication()
    {
        var lines = Screens.Host(Plain, HostJson(shared: true, people: ["Atlas", "Nova"]), null, Now);
        var text = Text(lines);
        Assert.Contains("Room running on this machine", text);
        Assert.Contains("for 12 minutes, since 10:30", text);
        Assert.Contains("Atlas and Nova", text);
        Assert.Contains("shared as Studio on port 47474", text);
        Assert.Contains("192.168.1.20, 10.0.0.5", text);
        Assert.Contains("BSPEAK_ROOM=Studio", text);
        Assert.Contains("--room 192.168.1.20:47474", text);
        Assert.Contains("NO AUTHENTICATION", text);
        FitsIn80(lines);
    }

    [Fact]
    public void A_room_on_this_machine_only_has_no_warning_and_says_how_to_share_it()
    {
        var text = Text(Screens.Host(Plain, HostJson(), null, Now));
        Assert.Contains("not shared", text);
        Assert.Contains("bspeak host patch --network on", text);
        Assert.DoesNotContain("NO AUTHENTICATION", text);
        Assert.Contains("nobody yet", text);
        Assert.Contains("Microphone (Yeti Classic)", text);
    }

    [Fact]
    public void Audio_that_failed_shows_the_error()
    {
        var text = Text(Screens.Host(Plain, HostJson(audio: "failed", error: "No input device matches 'Blue Yeti'. Run: bspeak device list"), null, Now));
        Assert.Contains("failed", text);
        Assert.Contains("No input device matches 'Blue Yeti'", text);
    }

    [Fact]
    public void Host_errors_show_the_message_not_the_json()
    {
        var lines = Screens.HostError(Plain, JsonNode.Parse("""{ "error": { "code": "no-hands", "message": "Nobody has a hand up." } }"""));
        Assert.Equal("✗ Nobody has a hand up.", Text(lines));
    }

    [Fact]
    public void No_rooms_found_says_why_that_may_be()
    {
        var lines = Screens.Rooms(Plain, [], 2, 47474);
        var text = Text(lines);
        Assert.Contains("No rooms found", text);
        Assert.Contains("bspeak host post --network", text);
        Assert.Contains("UDP 47474", text);
        Assert.Contains("--discovery-port", text);
        FitsIn80(lines);
    }

    [Fact]
    public void Rooms_found_are_a_table()
    {
        var text = Text(Screens.Rooms(Plain, [new DiscoveredRoom("Studio", "192.168.1.20", 47474, "0.4.0", 2), new DiscoveredRoom("Desk", "192.168.1.31", 47474, "0.4.0", 0)], 2, 47474));
        Assert.Contains("2 rooms on the local network", text);
        Assert.Matches(@"Studio\s+192\.168\.1\.20:47474\s+0\.4\.0\s+2 agents", text);
        Assert.Matches(@"Desk\s+192\.168\.1\.31:47474\s+0\.4\.0\s+nobody", text);
        Assert.Contains("bspeak --room Studio room tui", text);
    }

    [Fact]
    public void Version_says_when_an_update_is_waiting()
    {
        var waiting = Text(Screens.Version(Plain, "0.4.0", "stable", true, "release", "linux-x64", "/opt/bspeak/", "0.5.0"));
        Assert.Contains("0.5.0 is downloaded and waiting", waiting);
        var none = Text(Screens.Version(Plain, "0.4.0", "stable", true, "release", "linux-x64", "/opt/bspeak/", null));
        Assert.Contains("none waiting", none);
        Assert.Contains("release install, updates itself", none);
    }

    [Fact]
    public void Config_lists_only_what_differs_and_never_shows_a_key()
    {
        var config = JsonNode.Parse("""{ "room": { "name": "Studio", "userGapMs": 700 }, "stt": { "apiKey": "sk-secret", "model": "small.en" } }""");
        var defaults = JsonNode.Parse("""{ "room": { "name": null, "userGapMs": 700 }, "stt": { "apiKey": null, "model": "small.en" } }""");
        var changed = Screens.Changed(config, defaults);
        Assert.Equal([("room.name", "\"Studio\""), ("stt.apiKey", "(set, not shown)")], changed);
        var text = Text(Screens.Config(Plain, "/home/you/.bspeak/config.json", changed));
        Assert.DoesNotContain("sk-secret", text);
        Assert.Contains("2 settings differ from the defaults", text);
    }

    [Fact]
    public void A_device_setting_that_matches_nothing_is_called_out()
    {
        Screens.Device[] devices = [new(0, "Microphone (Yeti Classic)", true, false, true, false), new(1, "Speakers", false, true, false, true)];
        var lines = Screens.Devices(Plain, devices, true, "Blue Yeti", null, "default", 1);
        var text = Text(lines);
        Assert.Contains("No input device matches \"Blue Yeti\"", text);
        Assert.Matches(@"●\s+1\s+Speakers\s+default", text);
        FitsIn80(lines);
    }

    [Fact]
    public void One_line_states_read_as_sentences()
    {
        Assert.Equal("✓ Volume  ██████▁▁▁▁  60%", Text(Screens.Volume(Plain, JsonNode.Parse("""{ "volume": 60 }""")!, changed: true)));
        Assert.StartsWith("Listening: ● on, for the wake word \"atlas\"", Text(Screens.Listening(Plain, JsonNode.Parse("""{ "listening": true, "mode": "wake-word", "wakeWord": "atlas" }""")!, changed: false)));
        var turns = Text(Screens.Turns(Plain, JsonNode.Parse("""{ "mode": "hands-up", "hands": [ { "speechId": "s1", "participant": "Nova", "text": "One thing on the schema." } ] }""")!, changed: false));
        Assert.Contains("Turns: hands up", turns);
        Assert.Contains("↑1 Nova  One thing on the schema.", turns);
    }

    [Fact]
    public void Ascii_terminals_get_ascii_glyphs()
    {
        var ascii = Caps.Plain(unicode: false);
        Assert.Equal("+ Volume  ######....  60%", Text(Screens.Volume(ascii, JsonNode.Parse("""{ "volume": 60 }""")!, changed: true)));
    }

    [Fact]
    public void Hints_keep_commands_whole_and_wrap_at_80()
    {
        var lines = Layout.Hint(Plain, "A long sentence that goes on and on, long enough to wrap before the command at the end: `bspeak host patch --network on`.");
        FitsIn80(lines);
        Assert.Contains(lines, l => l.Plain.Contains("bspeak host patch --network on."));
    }
}

/// <summary>
/// Which runs get a screen: only a person at a terminal, without --json, running a command that is for people.
/// Runs the real bspeak against a throwaway profile with audio off.
/// </summary>
[Collection("Processes")]
public sealed class PersonOutputTests
{
    private static string Exe => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");

    private static async Task<(int Code, string Stdout)> RunAsync(string home, string[] args, bool terminal, bool noColor = true)
    {
        var psi = new ProcessStartInfo(Exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["BSPEAK_HOME"] = home;
        psi.Environment.Remove("BSPEAK_ROOM");
        psi.Environment.Remove("BSPEAK_AS");
        if (terminal) psi.Environment["BSPEAK_TERMINAL"] = "1"; else psi.Environment.Remove("BSPEAK_TERMINAL");
        if (noColor) psi.Environment["NO_COLOR"] = "1"; else psi.Environment.Remove("NO_COLOR");
        psi.Environment["TERM"] = "xterm-256color"; // a terminal that is not dumb, whatever runs the tests
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, await stdout);
    }

    private static string NewHome()
    {
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-person-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """{ "audio": { "enabled": false }, "updates": { "check": false }, "room": { "shutdownWhenEmptySeconds": 0 } }""");
        return home;
    }

    [Fact]
    public async Task With_json_at_a_terminal_the_output_is_what_piped_output_is()
    {
        var home = NewHome();
        try
        {
            foreach (var command in new[] { new[] { "version" }, ["config", "get"], ["model", "list"], ["host", "delete"] })
            {
                var piped = await RunAsync(home, command, terminal: false);
                var json = await RunAsync(home, [.. command, "--json"], terminal: true);
                Assert.Equal(piped.Stdout, json.Stdout);
                Assert.Equal(piped.Code, json.Code);
                var screen = await RunAsync(home, command, terminal: true);
                Assert.Equal(piped.Code, screen.Code);
                Assert.DoesNotContain("{", screen.Stdout.Split('\n')[0]);
            }
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Host_get_at_a_terminal_does_not_start_a_host()
    {
        var home = NewHome();
        try
        {
            var (code, stdout) = await RunAsync(home, ["host", "get"], terminal: true);
            Assert.Equal(0, code);
            Assert.Contains("No room is running on this machine.", stdout);
            Assert.False(File.Exists(Path.Combine(home, "host.json")));
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task No_color_means_no_escape_codes_and_color_means_some()
    {
        var home = NewHome();
        try
        {
            Assert.DoesNotContain("\x1b[", (await RunAsync(home, ["version"], terminal: true, noColor: true)).Stdout);
            Assert.Contains("\x1b[", (await RunAsync(home, ["version"], terminal: true, noColor: false)).Stdout);
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Agent_commands_keep_their_json_at_a_terminal()
    {
        var home = NewHome();
        try
        {
            var (_, stdout) = await RunAsync(home, ["participant", "list"], terminal: true);
            Assert.StartsWith("[", stdout.TrimStart());
        }
        finally
        {
            await RunAsync(home, ["host", "delete"], terminal: false);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
