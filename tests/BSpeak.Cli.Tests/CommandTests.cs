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
    public void An_unknown_command_exits_2_and_starts_no_host(params string[] args)
    {
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-unknown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """{ "audio": { "enabled": false }, "updates": { "check": false } }""");
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak"))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["BSPEAK_HOME"] = home;
            psi.Environment.Remove("BSPEAK_ROOM");
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(30_000));

            Assert.Equal(ExitCodes.Usage, p.ExitCode);
            Assert.Equal("", stdout.Result);
            Assert.Contains("bspeak help", stderr);
            Assert.DoesNotContain("Started the b-speak host", stderr);
            Assert.False(File.Exists(Path.Combine(home, "host.json")), "an unknown command started the host");
            Assert.False(File.Exists(Path.Combine(home, "host.log")), "an unknown command tried to start the host");
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }
}
