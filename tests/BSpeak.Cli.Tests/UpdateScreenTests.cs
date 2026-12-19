using BSpeak.Cli.Ui;
using BSpeak.Host;

namespace BSpeak.Cli.Tests;

/// <summary>What changed in a release: read from release-please's body, or grouped from commit titles, and cut to a few.</summary>
public sealed class ReleaseNotesTests
{
    private const string Body = """
        ## [0.3.0](https://github.com/BlakeHastings/b-speak/compare/v0.2.0...v0.3.0) (2026-12-01)


        ### ⚠ BREAKING CHANGES

        * **config:** rename updates.check to updates.enabled ([#30](https://github.com/BlakeHastings/b-speak/issues/30)) ([abc1234](https://github.com/BlakeHastings/b-speak/commit/abc1234def))

        ### Features

        * **cli:** a b-speak theme, readable help and a demo room ([#17](https://github.com/BlakeHastings/b-speak/issues/17)) ([7d9409e](https://github.com/BlakeHastings/b-speak/commit/7d9409e338dc2d3a1e5a71187cddcefe654c239d))
        * update channels, release-please and safe auto-update ([#15](https://github.com/BlakeHastings/b-speak/issues/15)) ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc))
        * **room:** agents on other machines join by name, with a
          long description that wraps ([#12](https://github.com/BlakeHastings/b-speak/issues/12)) ([1234567](https://github.com/BlakeHastings/b-speak/commit/1234567))


        ### Bug Fixes

        * **audio:** a sound too short to be speech no longer stops an agent ([#16](https://github.com/BlakeHastings/b-speak/issues/16)) ([9436d61](https://github.com/BlakeHastings/b-speak/commit/9436d61))
        """;

    [Fact]
    public void Reads_the_groups_release_please_writes()
    {
        var groups = ReleaseNotes.ParseBody(Body);
        Assert.Equal(["BREAKING CHANGES", "Features", "Bug Fixes"], groups.Select(g => g.Title));
        Assert.Equal(
        [
            "cli: a b-speak theme, readable help and a demo room (#17)",
            "update channels, release-please and safe auto-update (#15)",
            "room: agents on other machines join by name, with a long description that wraps (#12)",
        ], groups[1].Items);
        Assert.Equal(["audio: a sound too short to be speech no longer stops an agent (#16)"], groups[2].Items);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Rolling prerelease built from abc on main, version 0.2.1-alpha.0.5. What changed: https://github.com/x/y/commits/abc")]
    public void A_body_with_no_groups_has_no_entries(string? body) => Assert.Empty(ReleaseNotes.ParseBody(body));

    [Fact]
    public void Groups_commit_titles_like_the_changelog_and_hides_the_rest()
    {
        var groups = ReleaseNotes.FromCommits(
        [
            "fix(network): the room list finds rooms (#19)",
            "feat(cli): a themed update (#20)",
            "docs: explain the edge channel",
            "chore(main): release 0.3.0",
            "feat!: rename a setting",
            "perf(tts): speak sooner (#14)",
            "Merge branch 'main'",
            "fix: keep the old build (#21)",
        ]);
        Assert.Equal(["Features", "Bug Fixes", "Performance Improvements"], groups.Select(g => g.Title));
        Assert.Equal(["cli: a themed update (#20)", "rename a setting"], groups[0].Items);
        Assert.Equal(["network: the room list finds rooms (#19)", "keep the old build (#21)"], groups[1].Items);
    }

    [Fact]
    public void Shows_the_top_entries_in_changelog_order_and_counts_the_rest()
    {
        var notes = new ReleaseNotes([new("Features", ["a", "b", "c", "d"]), new("Bug Fixes", ["e", "f", "g"])], "https://example/notes");
        var (shown, more) = notes.Top(5);
        Assert.Equal(["Features", "Bug Fixes"], shown.Select(g => g.Title));
        Assert.Equal(["a", "b", "c", "d"], shown[0].Items);
        Assert.Equal(["e"], shown[1].Items);
        Assert.Equal(2, more);

        var (all, none) = notes.Top(10);
        Assert.Equal(7, all.Sum(g => g.Items.Count));
        Assert.Equal(0, none);
    }

    [Fact]
    public void The_screen_says_and_N_more_and_gives_the_link()
    {
        var notes = new ReleaseNotes([new("Features", ["one", "two", "three", "four"]), new("Bug Fixes", ["five", "six", "seven"])], "https://example/notes");
        var text = string.Join("\n", UpdateScreen.Notes(Caps.Plain(), notes, "https://example/fallback").Select(l => l.Plain));
        Assert.Contains("  Features\n    • one\n    • two\n    • three\n    • four\n  Bug Fixes\n    • five\n  and 2 more\n", text);
        Assert.Contains("https://example/notes", text);
        Assert.DoesNotContain("six", text);
    }

    [Fact]
    public void Without_notes_the_screen_gives_the_link_alone()
    {
        var lines = UpdateScreen.Notes(Caps.Plain(), null, "https://example/fallback");
        Assert.Equal("What changed  https://example/fallback", Assert.Single(lines).Plain);
        Assert.Empty(UpdateScreen.Notes(Caps.Plain(), null, null));
    }

    [Fact]
    public void A_long_entry_wraps_under_itself_within_80_columns()
    {
        var notes = new ReleaseNotes([new("Features", [string.Join(' ', Enumerable.Repeat("word", 30))])], null);
        var lines = UpdateScreen.Notes(Caps.Plain(), notes, null).Select(l => l.Plain).ToList();
        Assert.All(lines, l => Assert.True(l.Length <= 80, l));
        Assert.StartsWith("    • word", lines[2]);
        Assert.StartsWith("      word", lines[3]);
    }
}

/// <summary>
/// The update a person sees, run against fakes: the question only with agents in the room and never with --yes, and a
/// failure that says b-speak is unchanged. In the Processes collection because progress is process-wide.
/// </summary>
[Collection("Processes")]
public sealed class UpdateFlowTests
{
    private static readonly UpdateStatus Offer = new("0.4.0", "0.5.0", true, "https://example/v0.5.0", DateTimeOffset.UtcNow, "release") { Channel = "stable", Auto = true };

    private sealed class Fake
    {
        public readonly StringWriter Out = new();
        public readonly Queue<IReadOnlyList<string>?> Rooms = new();
        public string? Answer = "y";
        public int Asked;
        public int Applied;
        public int Stopped;
        public string Installed = "0.4.0";
        public Exception? FailAfterStop;
        public Exception? FailBeforeStop;
        public UpdateStatus Status = Offer;

        public UpdateCommand Command() => new()
        {
            Caps = Caps.Plain(),
            Output = Out,
            Check = () => Task.FromResult(Status),
            FetchNotes = _ => Task.FromResult<ReleaseNotes?>(new ReleaseNotes([new("Features", ["a themed update"])], "https://example/v0.5.0")),
            Agents = () => Task.FromResult(Rooms.Count > 1 ? Rooms.Dequeue() : Rooms.Count == 1 ? Rooms.Peek() : null),
            ReadAnswer = () => { Asked++; return Answer; },
            StopHost = () => { Stopped++; return Task.CompletedTask; },
            Installed = () => Installed,
            Apply = async (progress, stop) =>
            {
                Applied++;
                progress.Report(new UpdateProgress(UpdateStage.Downloading, 10, 10));
                progress.Report(new UpdateProgress(UpdateStage.Verifying));
                if (FailBeforeStop is { } before) throw before;
                progress.Report(new UpdateProgress(UpdateStage.Verified, Detail: "abcdef0123456789"));
                progress.Report(new UpdateProgress(UpdateStage.Unpacked, Count: 3));
                await stop();
                progress.Report(new UpdateProgress(UpdateStage.Installing, Detail: "0.5.0"));
                if (FailAfterStop is { } after) throw after;
                Installed = "0.5.0";
                return "0.5.0";
            },
        };
    }

    [Fact]
    public void Asks_only_with_agents_in_the_room_and_never_with_yes()
    {
        Assert.True(UpdateCommand.ShouldAsk(["Atlas"], yes: false));
        Assert.False(UpdateCommand.ShouldAsk(["Atlas"], yes: true));
        Assert.False(UpdateCommand.ShouldAsk([], yes: false));
        Assert.False(UpdateCommand.ShouldAsk(null, yes: false));
    }

    [Fact]
    public void Piped_or_with_json_the_update_stays_json()
    {
        // The test runner captures stdout, as an agent does: never the screens.
        Assert.False(UpdateCommand.ForPerson(Args.Parse(["update"])));
        Assert.False(UpdateCommand.ForPerson(Args.Parse(["update", "check", "--json"])));
    }

    [Fact]
    public async Task With_agents_in_the_room_it_asks_and_no_changes_nothing()
    {
        var fake = new Fake { Answer = "n" };
        fake.Rooms.Enqueue(["Atlas", "Nova"]);
        var code = await fake.Command().RunAsync(yes: false);
        Assert.Equal(1, fake.Asked);
        Assert.Contains("Atlas and Nova are in the room.", fake.Out.ToString());
        Assert.Contains("Update now? [y/N]", fake.Out.ToString());
        Assert.Contains("Not updated. b-speak is still 0.4.0", fake.Out.ToString());
        Assert.Equal(0, fake.Applied);
        Assert.Equal(0, fake.Stopped);
        Assert.Equal(ExitCodes.Rule, code);
    }

    [Theory]
    [InlineData(null)]   // stdin closed: no answer is no
    [InlineData("")]     // just Enter: the default is no
    [InlineData("maybe")]
    public async Task Anything_but_yes_is_no(string? answer)
    {
        var fake = new Fake { Answer = answer };
        fake.Rooms.Enqueue(["Atlas"]);
        Assert.Equal(ExitCodes.Rule, await fake.Command().RunAsync(yes: false));
        Assert.Equal(0, fake.Applied);
    }

    [Fact]
    public async Task Yes_skips_the_question()
    {
        var fake = new Fake();
        fake.Rooms.Enqueue(["Atlas", "Nova"]);
        Assert.Equal(ExitCodes.Ok, await fake.Command().RunAsync(yes: true));
        Assert.Equal(0, fake.Asked);
        Assert.DoesNotContain("[y/N]", fake.Out.ToString());
        Assert.Equal(1, fake.Stopped);
        Assert.Contains("b-speak 0.5.0 is installed.", fake.Out.ToString());
        Assert.Contains("Atlas and Nova join again on their next command", fake.Out.ToString());
    }

    [Fact]
    public async Task An_empty_room_or_no_host_is_not_asked_about()
    {
        var empty = new Fake();
        empty.Rooms.Enqueue([]);
        Assert.Equal(ExitCodes.Ok, await empty.Command().RunAsync(yes: false));
        Assert.Equal(0, empty.Asked);

        var noHost = new Fake();
        Assert.Equal(ExitCodes.Ok, await noHost.Command().RunAsync(yes: false));
        Assert.Equal(0, noHost.Asked);
        Assert.Contains("The host starts by itself the next time an agent needs it.", noHost.Out.ToString());
    }

    [Fact]
    public async Task Someone_who_joined_during_the_download_is_asked_about_too()
    {
        var fake = new Fake { Answer = "n" };
        fake.Rooms.Enqueue([]);
        fake.Rooms.Enqueue(["Orion"]);
        Assert.Equal(ExitCodes.Rule, await fake.Command().RunAsync(yes: false));
        Assert.Equal(1, fake.Asked);
        Assert.Contains("Orion is in the room.", fake.Out.ToString());
        Assert.Equal(0, fake.Stopped);
    }

    [Fact]
    public async Task A_failed_checksum_says_b_speak_is_unchanged_and_what_to_do()
    {
        var err = new StringWriter();
        var fake = new Fake { FailBeforeStop = new InvalidDataException("bspeak-0.5.0-win-x64.zip failed its checksum (expected aa, got bb).") };
        int code;
        using (Progress.BeginFor(Caps.Plain(80, unicode: false) with { Live = true }, err))
            code = await fake.Command().RunAsync(yes: true);
        var text = fake.Out.ToString();
        Assert.Equal(ExitCodes.HostUnavailable, code);
        Assert.Contains("The download did not match its checksum, so nothing was installed.", text);
        Assert.Contains("failed its checksum (expected aa, got bb).", text);
        Assert.Contains("b-speak is unchanged and still works on 0.4.0.", text);
        Assert.Contains("Try again with bspeak update.", text);
        Assert.DoesNotContain("The host stopped", text);
        Assert.Equal(0, fake.Stopped);
        Assert.Contains("+ Downloaded", err.ToString());
        Assert.Contains("x Checksum did not match", err.ToString());
    }

    [Fact]
    public async Task A_failed_install_after_the_host_stopped_says_so()
    {
        var fake = new Fake { FailAfterStop = new IOException("bspeak.dll is in use.") };
        fake.Rooms.Enqueue(["Atlas"]);
        Assert.Equal(ExitCodes.HostUnavailable, await fake.Command().RunAsync(yes: true));
        var text = fake.Out.ToString();
        Assert.Contains("Installing b-speak 0.5.0 failed, and the old files were put back.", text);
        Assert.Contains("b-speak is unchanged and still works on 0.4.0.", text);
        Assert.Contains("The host stopped; it starts by itself", text);
    }

    [Fact]
    public async Task A_source_install_is_explained_not_refused()
    {
        var fake = new Fake { Status = Offer with { Method = "source" } };
        Assert.Equal(ExitCodes.Rule, await fake.Command().RunAsync(yes: false));
        var text = fake.Out.ToString();
        Assert.Contains("built from source, so it does not update itself", text);
        Assert.Contains("git pull", text);
        Assert.Contains("bash scripts/install-from-source.sh", text);
        Assert.Contains("\"updates\": { \"channel\": \"edge\" }", text);
        Assert.Contains("\"updates\": { \"channel\": \"nightly\" }", text);
        Assert.DoesNotContain("{\"error\"", text);
        Assert.Equal(0, fake.Applied);
    }

    [Fact]
    public void The_header_names_each_channel()
    {
        Assert.Equal("stable channel", UpdateScreen.ChannelText("stable", "0.5.0"));
        Assert.Equal("edge channel: a preview build of the latest merge to main", UpdateScreen.ChannelText("edge", "0.5.1-alpha.0.3"));
        Assert.Equal("nightly channel: a preview build, made nightly from main", UpdateScreen.ChannelText("nightly", "0.5.1-alpha.0.3"));
        Assert.Equal("nightly channel: this is a stable release", UpdateScreen.ChannelText("nightly", "0.5.0"));
    }

    [Fact]
    public async Task Check_says_up_to_date_with_the_note_when_there_is_one()
    {
        var note = "This build (0.2.1-alpha.0.12) is newer than the latest stable release (0.2.0).";
        var fake = new Fake { Status = Offer with { Available = false, Current = "0.2.1-alpha.0.12", Latest = "0.2.0", Note = note } };
        Assert.Equal(ExitCodes.Ok, await fake.Command().CheckAsync());
        var text = fake.Out.ToString();
        Assert.Contains("b-speak is up to date: 0.2.1-alpha.0.12 on the stable channel.", text);
        Assert.Contains("newer than the latest stable release", text);
    }

    [Fact]
    public async Task Check_shows_what_changed_and_how_to_install()
    {
        var fake = new Fake();
        await fake.Command().CheckAsync();
        var text = fake.Out.ToString();
        Assert.Contains("Update available  0.4.0 -> 0.5.0", text.Replace("→", "->"));
        Assert.Contains("a themed update", text);
        Assert.Contains("Install it with bspeak update.", text);
    }

    [Fact]
    public async Task The_demo_plays_through_without_touching_anything()
    {
        var ok = UpdateCommand.Demo(Caps.Plain(), fail: false, yes: true, paced: false);
        Assert.Equal(ExitCodes.Ok, await ok.RunAsync(yes: true));
        var failed = UpdateCommand.Demo(Caps.Plain(), fail: true, yes: true, paced: false);
        Assert.Equal(ExitCodes.HostUnavailable, await failed.RunAsync(yes: true));
    }

    [Fact]
    public void Every_screen_fits_80_columns()
    {
        var caps = new Caps(ColorDepth.TrueColor, true, true, 80);
        var screens = new List<Line>();
        screens.AddRange(UpdateScreen.Header(caps, "Updating b-speak", "0.2.1-alpha.0.15", "0.2.1-alpha.0.20", "edge"));
        screens.AddRange(UpdateScreen.Notes(caps, UpdateCommand.DemoNotes, null));
        screens.AddRange(UpdateScreen.Question(caps, ["Atlas", "Nova", "Orion"]));
        screens.AddRange(UpdateScreen.Done(caps, "0.5.0", ["Atlas", "Nova"]));
        screens.AddRange(UpdateScreen.Failed(caps, "The download did not match its checksum, so nothing was installed.", UpdateCommand.DemoChecksumError, "0.4.0", "0.4.0", true));
        screens.AddRange(UpdateScreen.UpToDate(caps, Offer with { Available = false, Note = "This build (0.2.1-alpha.0.12) is newer than the latest stable release (0.2.0). It stays until a stable release newer than it ships; b-speak never moves back to an older version." }));
        screens.AddRange(UpdateScreen.SourceInstall(caps, Offer with { Method = "source" }, "BlakeHastings/b-speak", @"C:\Users\someone\.bspeak\config.json", windows: true));
        // The one exception: a command to copy, which stays whole on its line (the PowerShell install line is 82 columns).
        Assert.All(screens.Where(l => !l.Plain.StartsWith("irm ")), l => Assert.True(l.Width <= 80, l.Plain));
    }
}

/// <summary>The welcome mentions an update once, with where to read what changed.</summary>
public sealed class WelcomeUpdateTests
{
    [Fact]
    public void The_welcome_says_b_speak_was_updated_and_links_the_notes()
    {
        var news = new UpdateNews("0.4.0", UpdateNews.LinkFor("0.5.0", "BlakeHastings/b-speak"));
        var text = string.Join("\n", Welcome.Render(Caps.Plain(), "0.5.0", 1, new RoomSummary(false), news).Select(l => l.Plain));
        Assert.Contains("Updated to 0.5.0 from 0.4.0. What changed:", text);
        Assert.Contains("https://github.com/BlakeHastings/b-speak/releases/tag/v0.5.0", text);
        Assert.DoesNotContain("Updated to", string.Join("\n", Welcome.Render(Caps.Plain(), "0.5.0", 1, new RoomSummary(false)).Select(l => l.Plain)));
    }
}
