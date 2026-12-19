using System.Diagnostics;
using BSpeak.Cli.Ui;

namespace BSpeak.Cli.Tests;

/// <summary>The command table: what it accepts, what it says about the rest, and that it agrees with the help.</summary>
public sealed class CommandTableTests
{
    private static string Refusal(string resource, string verb = "") =>
        Assert.Throws<UsageException>(() => Commands.Check(resource, verb)).Message;

    [Theory]
    [InlineData("host", "post")]
    [InlineData("speech", "delete")]
    [InlineData("update", "")]
    [InlineData("update", "check")]
    [InlineData("setup", "")]
    [InlineData("serve", "")]
    [InlineData("version", "")]
    public void Commands_this_build_has_pass(string resource, string verb) => Commands.Check(resource, verb);

    [Fact]
    public void An_unknown_resource_says_so_and_mentions_a_newer_release()
    {
        var message = Refusal("frob", "bar");
        Assert.StartsWith("Unknown command 'frob'.", message);
        Assert.Contains("bspeak update check", message);
    }

    [Fact]
    public void An_unknown_verb_lists_the_verbs_of_its_resource()
    {
        var message = Refusal("host", "frob");
        Assert.StartsWith("Unknown command 'host frob'. host takes post, patch, get or delete.", message);
        Assert.Contains("bspeak update check", message);
    }

    [Fact]
    public void A_resource_that_takes_no_verb_says_so() =>
        Assert.Contains("update takes check, or nothing after it.", Refusal("update", "frob"));

    [Fact]
    public void A_missing_verb_asks_for_one() =>
        Assert.Equal("'speech' needs one more word. speech takes post, get, list, patch or delete.", Refusal("speech"));

    [Theory]
    [InlineData("romm", "tui", "Unknown command 'romm tui'. Did you mean 'bspeak room tui'?")]
    [InlineData("romm", "tiu", "Unknown command 'romm tiu'. Did you mean 'bspeak room tui'?")]
    [InlineData("romm", "frob", "Unknown command 'romm frob'. Did you mean 'bspeak room'?")]
    [InlineData("speach", "post", "Unknown command 'speach post'. Did you mean 'bspeak speech post'?")]
    [InlineData("stup", "", "Unknown command 'stup'. Did you mean 'bspeak setup'?")]
    [InlineData("host", "pots", "Unknown command 'host pots'. Did you mean 'bspeak host post'?")]
    [InlineData("participant", "lsit", "Unknown command 'participant lsit'. Did you mean 'bspeak participant list'?")]
    public void A_typo_suggests_the_command_it_is_close_to(string resource, string verb, string expected) =>
        Assert.Equal(expected, Refusal(resource, verb));

    [Theory]
    [InlineData("room", "romm", 1)]
    [InlineData("tui", "tiu", 1)]
    [InlineData("speech", "speach", 1)]
    [InlineData("frob", "room", 3)]
    public void Distance_counts_edits(string a, string b, int expected) => Assert.Equal(expected, Commands.Distance(a, b));

    [Fact]
    public void A_word_far_from_every_command_gets_no_suggestion() => Assert.Null(Commands.Closest("frob", Commands.Verbs.Keys));

    [Fact]
    public void Every_command_in_the_help_is_in_the_table_and_the_other_way_round()
    {
        foreach (var doc in Help.Commands)
        {
            Assert.True(Commands.Exists(doc.Name), $"{doc.Name} has a help page but is not a command");
            foreach (var usage in doc.Usages)
            {
                var words = usage.Text.Split(' ');
                var verb = words.Length > 2 && char.IsLetter(words[2][0]) ? words[2] : "";
                Commands.Check(doc.Name, verb);
            }
        }
        foreach (var (resource, verbs) in Commands.Verbs)
        {
            var doc = Help.Find(resource);
            Assert.NotNull(doc);
            foreach (var verb in verbs.Where(v => v != ""))
                Assert.Contains(doc.Usages, u => u.Text.StartsWith($"bspeak {resource} {verb}"));
        }
    }
}

/// <summary>An unknown command is refused before anything runs: exit 2, nothing on stdout, and no host started.</summary>
[Collection("Processes")]
public sealed class UnknownCommandTests
{
    [Theory]
    [InlineData("host", "frob")]
    [InlineData("frob")]
    [InlineData("frob", "bar")]
    [InlineData("romm", "tui")]
    [InlineData("participant")]
    [InlineData("room", "frob")]
    [InlineData("update", "frob")]
    public void An_unknown_command_exits_2_and_starts_no_host(params string[] args) => RefusedBeforeTheHost.Check(args);
}

/// <summary>
/// A value a command cannot use is refused the same way: checked before anything can start the host, so a typo in a
/// volume or a missing --as never leaves a host running.
/// </summary>
[Collection("Processes")]
public sealed class InvalidValueTests
{
    [Theory]
    [InlineData("Volume is a number from 0 to 100, or up or down.", "volume", "put", "200")]
    [InlineData("Volume is a number from 0 to 100, or up or down.", "volume", "put", "loud")]
    [InlineData("Missing a volume from 0 to 100, or up or down.", "volume", "put")]
    [InlineData("Use 'open' or 'hands-up'.", "turns", "put", "sideways")]
    [InlineData("Use 'on' or 'off'.", "listening", "put", "maybe")]
    [InlineData("--mode is required.", "listening", "patch")]
    [InlineData("Use --mode always or --mode wake-word.", "listening", "patch", "--mode", "sometimes")]
    [InlineData("Say what to change: --network on or --network off.", "host", "patch")]
    [InlineData("--port must be a TCP port from 1 to 65535 (0 picks a free one).", "host", "patch", "--network", "on", "--port", "70000")]
    [InlineData("Pass --voice <voice>.", "participant", "patch", "Atlas")]
    [InlineData("Say who you are with --as <Name>", "speech", "post", "Hello.")]
    [InlineData("--reply-to must be a number.", "speech", "post", "Hello.", "--as", "Atlas", "--reply-to", "first")]
    [InlineData("--timeout must be a number.", "speech", "get", "s1", "--wait", "--timeout", "soon")]
    [InlineData("--after must be a number.", "utterance", "list", "--as", "Atlas", "--after", "x")]
    [InlineData("--after must be a number.", "inbox", "list", "--as", "Atlas", "--after", "x")]
    [InlineData("--after must be a number.", "event", "list", "--after", "x")]
    [InlineData("--status working|done|failed is required.", "handoff", "patch", "h1")]
    [InlineData("--utterance must be a number.", "handoff", "post", "Fix it.", "--as", "Atlas", "--utterance", "two")]
    public void An_invalid_value_exits_2_and_starts_no_host(string message, params string[] args)
    {
        var stderr = RefusedBeforeTheHost.Check(args);
        Assert.Contains(message, stderr);
    }
}

internal static class RefusedBeforeTheHost
{
    /// <summary>Runs bspeak piped in a throwaway profile with audio off and checks it was refused before the host. Returns stderr.</summary>
    public static string Check(string[] args)
    {
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-refused-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """{ "audio": { "enabled": false }, "updates": { "check": false } }""");
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak"))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["BSPEAK_HOME"] = home;
            psi.Environment.Remove("BSPEAK_ROOM");
            psi.Environment.Remove("BSPEAK_AS");
            psi.Environment.Remove("BSPEAK_TERMINAL");
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(30_000));

            Assert.Equal(ExitCodes.Usage, p.ExitCode);
            Assert.Equal("", stdout.Result);
            Assert.Contains("bspeak help", stderr);
            Assert.DoesNotContain("Started the b-speak host", stderr);
            Assert.False(File.Exists(Path.Combine(home, "host.json")), "a refused command started the host");
            Assert.False(File.Exists(Path.Combine(home, "host.log")), "a refused command tried to start the host");
            return stderr;
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }
}
