using BSpeak.Host;

namespace BSpeak.Infrastructure.Tests;

public sealed class UpdateTests
{
    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("v0.1.1", "0.1.0", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.1.0", "0.1.0", false)]
    [InlineData("0.1.0", "0.2.0", false)]
    [InlineData("0.1.0", "0.1.0-alpha.0.7", true)]   // a release beats the prerelease of the same version
    [InlineData("0.1.0-rc.1", "0.1.0", false)]
    [InlineData("0.10.0", "0.9.0", true)]            // numeric, not text
    public void Compares_semantic_versions(string candidate, string current, bool newer) =>
        Assert.Equal(newer, Updates.IsNewer(candidate, current));

    [Theory]
    // Edge builds from MinVer: the height is the last identifier and must compare as a number.
    [InlineData("0.2.1-alpha.0.10", "0.2.1-alpha.0.9", true)]
    [InlineData("0.2.1-alpha.0.9", "0.2.1-alpha.0.10", false)]
    [InlineData("0.2.1-alpha.0.100", "0.2.1-alpha.0.99", true)]
    [InlineData("0.2.1-alpha.0.5", "0.2.1-alpha.0.5", false)]
    // An edge build sorts after the release it follows and before the next one.
    [InlineData("0.2.1-alpha.0.1", "0.2.0", true)]
    [InlineData("0.3.0", "0.2.1-alpha.0.40", true)]
    [InlineData("0.2.0", "0.2.1-alpha.0.40", false)]
    // SemVer 2.0 rules for prerelease identifiers.
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha", true)]           // more identifiers sort later
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1", true)]      // words sort after numbers
    [InlineData("1.0.0-beta", "1.0.0-alpha.beta", true)]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.11", true)]
    [InlineData("0.2.1-alpha.0.5+abc123", "0.2.1-alpha.0.5", false)] // build metadata does not count
    public void Orders_prerelease_versions(string candidate, string current, bool newer) =>
        Assert.Equal(newer, Updates.IsNewer(candidate, current));

    [Fact]
    public void Sorts_a_list_of_versions_into_semver_order()
    {
        string[] expected = ["0.2.0", "0.2.1-alpha.0.2", "0.2.1-alpha.0.10", "0.2.1", "0.3.0-alpha.0.1", "0.3.0"];
        var shuffled = expected.Reverse().ToList();
        shuffled.Sort(Updates.CompareVersions);
        Assert.Equal(expected, shuffled);
    }

    [Fact]
    public void Notice_tells_the_agent_to_ask_first_and_how_to_update()
    {
        var notice = Updates.Notice(new UpdateStatus("0.1.0", "0.2.0", true, "https://example/r", DateTimeOffset.UtcNow, "release"))!;
        Assert.Contains("ask the user", notice);
        Assert.Contains("bspeak update", notice);
        Assert.Null(Updates.Notice(new UpdateStatus("0.2.0", "0.2.0", false, null, null, "release")));
        Assert.Contains("git pull", Updates.Notice(new UpdateStatus("0.1.0", "0.2.0", true, null, null, "source"))!);
    }

    [Fact]
    public void With_auto_on_the_agent_is_not_asked_but_hears_what_happened()
    {
        Assert.Null(Updates.Notice(new UpdateStatus("0.1.0", "0.2.0", true, "https://example/r", DateTimeOffset.UtcNow, "release") { Auto = true }));
        var done = Updates.Notice(new AutoUpdateRecord(true, "0.2.0", "0.3.0", "https://example/notes", null, DateTimeOffset.UtcNow))!;
        Assert.Contains("from 0.2.0 to 0.3.0", done);
        Assert.Contains("https://example/notes", done);
        var failed = Updates.Notice(new AutoUpdateRecord(false, "0.2.0", "0.3.0", "", "the download failed (timeout).", DateTimeOffset.UtcNow))!;
        Assert.Contains("still on 0.2.0", failed);
        Assert.Contains("timeout", failed);
        Assert.Null(Updates.Notice((AutoUpdateRecord?)null));
    }

    [Fact]
    public void Parses_a_github_release_response()
    {
        const string json = """
            {"tag_name":"v0.1.1","html_url":"https://github.com/BlakeHastings/b-speak/releases/tag/v0.1.1","name":"b-speak v0.1.1",
             "assets":[{"name":"bspeak-0.1.1-win-x64.zip","size":1,"browser_download_url":"https://example/win.zip"},
                       {"name":"SHA256SUMS","size":1,"browser_download_url":"https://example/sums"}]}
            """;
        var release = Updates.ParseRelease(json);
        Assert.Equal("0.1.1", release.Version);
        Assert.Equal(["bspeak-0.1.1-win-x64.zip", "SHA256SUMS"], release.Assets.Select(a => a.Name));
        Assert.Equal("https://example/sums", release.Assets[1].Url);
    }

    [Fact]
    public void The_edge_release_takes_its_version_from_its_archives_and_links_its_commit()
    {
        const string json = """
            {"tag_name":"edge","html_url":"https://github.com/o/r/releases/tag/edge","prerelease":true,"target_commitish":"abc123",
             "assets":[{"name":"SHA256SUMS","browser_download_url":"https://example/sums"},
                       {"name":"bspeak-0.2.1-alpha.0.12-linux-x64.tar.gz","browser_download_url":"https://example/l"}]}
            """;
        var edge = Updates.ParseRelease(json);
        Assert.Equal("0.2.1-alpha.0.12", edge.Version);
        Assert.True(edge.Prerelease);
        Assert.Equal("https://github.com/o/r/commits/abc123", edge.NotesUrl("o/r"));
        Assert.Equal("0.2.1-alpha.0.12", Updates.ArchiveVersion("bspeak-0.2.1-alpha.0.12-win-x64.zip"));
        Assert.Equal("0.3.0", Updates.ArchiveVersion("bspeak-0.3.0-osx-arm64.tar.gz"));
        Assert.Null(Updates.ArchiveVersion("SHA256SUMS"));
    }

    private static Release Rel(string tag, string version, bool prerelease = false, bool sums = true, params string[] platforms)
    {
        var assets = (platforms.Length == 0 ? ["win-x64", "linux-x64", "osx-arm64"] : platforms)
            .Select(p => new ReleaseAsset($"bspeak-{version}-{p}{(p.StartsWith("win") ? ".zip" : ".tar.gz")}", $"https://example/{tag}/{p}"))
            .ToList();
        if (sums) assets.Add(new ReleaseAsset("SHA256SUMS", $"https://example/{tag}/sums"));
        return new Release(tag, $"https://example/{tag}", assets) { Prerelease = prerelease };
    }

    [Fact]
    public void The_stable_channel_never_offers_the_edge_build()
    {
        var stable = Rel("v0.2.0", "0.2.0");
        var edge = Rel("edge", "0.2.1-alpha.0.30", prerelease: true);
        Assert.Equal("0.2.0", Updates.Choose("stable", stable, edge, "win-x64")!.Version);
        Assert.Equal("0.2.0", Updates.Choose("anything else", stable, edge, "win-x64")!.Version);
    }

    [Fact]
    public void The_edge_channel_offers_whichever_is_newer()
    {
        var stable = Rel("v0.2.0", "0.2.0");
        var edge = Rel("edge", "0.2.1-alpha.0.30", prerelease: true);
        Assert.Equal("0.2.1-alpha.0.30", Updates.Choose("edge", stable, edge, "win-x64")!.Version);
        Assert.Equal("0.2.1-alpha.0.30", Updates.Choose("EDGE", null, edge, "win-x64")!.Version);
        // Right after a stable release, the edge build may still be the one before it.
        var released = Rel("v0.3.0", "0.3.0");
        Assert.Equal("0.3.0", Updates.Choose("edge", released, edge, "win-x64")!.Version);
    }

    [Fact]
    public void A_release_that_is_still_uploading_is_not_offered()
    {
        var noSums = Rel("edge", "0.2.1-alpha.0.31", prerelease: true, sums: false);
        var noWindows = Rel("edge", "0.2.1-alpha.0.31", true, true, "linux-x64");
        var draft = Rel("edge", "0.2.1-alpha.0.31", prerelease: true) with { Draft = true };
        var stable = Rel("v0.2.0", "0.2.0");
        Assert.False(Updates.IsComplete(noSums, "win-x64"));
        Assert.False(Updates.IsComplete(noWindows, "win-x64"));
        Assert.True(Updates.IsComplete(noWindows, "linux-x64"));
        Assert.False(Updates.IsComplete(draft, "win-x64"));
        Assert.Equal("0.2.0", Updates.Choose("edge", stable, noSums, "win-x64")!.Version);
        Assert.Null(Updates.Choose("stable", Rel("v0.3.0", "0.3.0", sums: false), null, "win-x64"));
    }

    [Fact]
    public void Moving_from_edge_back_to_stable_never_downgrades()
    {
        // Running edge 0.2.1-alpha.0.40, switched to stable, where the latest is 0.2.0.
        var (available, note) = Updates.Assess("0.2.1-alpha.0.40", "0.2.0", "stable");
        Assert.False(available);
        Assert.Contains("never moves back", note);
        // Once a stable release overtakes it, it is offered.
        Assert.True(Updates.Assess("0.2.1-alpha.0.40", "0.3.0", "stable").Available);
        // Up to date: no note.
        Assert.Equal((false, null), Updates.Assess("0.3.0", "0.3.0", "stable"));
        Assert.Equal((false, null), Updates.Assess("0.3.0", null, "edge"));
    }

    private static readonly StagedUpdate Staged = new("0.3.0", "stable", "https://example/notes", "files", DateTimeOffset.UtcNow);
    private static UpdateOptions Auto(bool on = true, string channel = "stable") => new() { Auto = on, Channel = channel };

    [Fact]
    public void Three_channels_each_with_its_own_rolling_tag()
    {
        Assert.Equal("nightly", UpdateChannel.Normalize(" Nightly "));
        Assert.Equal("edge", UpdateChannel.Normalize("EDGE"));
        Assert.Equal("stable", UpdateChannel.Normalize("weekly"));
        Assert.Equal("stable", UpdateChannel.Normalize(null));
        Assert.Equal("edge", UpdateChannel.RollingTag("edge"));
        Assert.Equal("nightly", UpdateChannel.RollingTag("nightly"));
        Assert.Null(UpdateChannel.RollingTag("stable"));
    }

    [Fact]
    public void The_nightly_release_links_its_commit_like_edge()
    {
        var nightly = Rel("nightly", "0.2.1-alpha.0.12", prerelease: true) with { Target = "def456" };
        Assert.Equal("0.2.1-alpha.0.12", nightly.Version);
        Assert.Equal("https://github.com/o/r/commits/def456", nightly.NotesUrl("o/r"));
    }

    [Fact]
    public void The_nightly_channel_offers_whichever_is_newer_of_stable_and_nightly()
    {
        var stable = Rel("v0.2.0", "0.2.0");
        var nightly = Rel("nightly", "0.2.1-alpha.0.28", prerelease: true);
        Assert.Equal("0.2.1-alpha.0.28", Updates.Choose("nightly", stable, nightly, "win-x64")!.Version);
        Assert.Equal("0.3.0", Updates.Choose("nightly", Rel("v0.3.0", "0.3.0"), nightly, "win-x64")!.Version);
        // The night after a stable release, nightly is built from the release commit: the same version. The stable
        // release is offered, for its release notes.
        Assert.Equal("v0.3.0", Updates.Choose("nightly", Rel("v0.3.0", "0.3.0"), Rel("nightly", "0.3.0", prerelease: true), "win-x64")!.Tag);
        Assert.Equal("v0.3.0", Updates.Choose("edge", Rel("v0.3.0", "0.3.0"), Rel("edge", "0.3.0", prerelease: true), "win-x64")!.Tag);
    }

    [Fact]
    public void Switching_between_edge_and_nightly_never_offers_the_same_build_again()
    {
        // Edge and nightly built from the same commit carry the same version.
        Assert.Equal((false, null), Updates.Assess("0.2.1-alpha.0.30", "0.2.1-alpha.0.30", "nightly"));
        Assert.Equal((false, null), Updates.Assess("0.2.1-alpha.0.30", "0.2.1-alpha.0.30", "edge"));
        // Edge is usually ahead of nightly: moving to nightly keeps the newer edge build.
        Assert.False(Updates.Assess("0.2.1-alpha.0.31", "0.2.1-alpha.0.30", "nightly").Available);
        Assert.True(Updates.Assess("0.2.1-alpha.0.30", "0.2.1-alpha.0.31", "nightly").Available);
        // A build downloaded on edge is not swapped in after the channel became nightly.
        var edgeBuild = Staged with { Version = "0.3.1-alpha.0.4", Channel = "edge" };
        Assert.False(Updates.DecideAutoApply(Auto(channel: "nightly"), "release", edgeBuild, "0.3.0", StopReason.RoomEmpty).Apply);
        Assert.True(Updates.DecideAutoApply(Auto(channel: "nightly"), "release", edgeBuild with { Channel = "nightly" }, "0.3.0", StopReason.RoomEmpty).Apply);
    }

    [Theory]
    [InlineData(StopReason.RoomEmpty, true)]
    [InlineData(StopReason.Requested, true)]
    [InlineData(StopReason.Other, false)]
    public void Auto_apply_happens_only_when_the_host_stops_at_a_quiet_moment(StopReason reason, bool apply) =>
        Assert.Equal(apply, Updates.DecideAutoApply(Auto(), "release", Staged, "0.2.0", reason).Apply);

    [Fact]
    public void Auto_apply_is_refused_in_every_other_case()
    {
        Assert.Equal("updates.auto is off", Updates.DecideAutoApply(Auto(on: false), "release", Staged, "0.2.0", StopReason.RoomEmpty).Reason);
        Assert.False(Updates.DecideAutoApply(Auto(), "source", Staged, null, StopReason.RoomEmpty).Apply);
        Assert.False(Updates.DecideAutoApply(Auto(), "release", null, "0.2.0", StopReason.RoomEmpty).Apply);
        // Someone ran bspeak update meanwhile: the installed build is already as new.
        Assert.False(Updates.DecideAutoApply(Auto(), "release", Staged, "0.3.0", StopReason.RoomEmpty).Apply);
        Assert.False(Updates.DecideAutoApply(Auto(), "release", Staged, "0.3.1-alpha.0.2", StopReason.RoomEmpty).Apply);
        // Downloaded on edge, then the channel was set back to stable.
        var edgeBuild = Staged with { Version = "0.3.1-alpha.0.4", Channel = "edge" };
        Assert.False(Updates.DecideAutoApply(Auto(), "release", edgeBuild, "0.3.0", StopReason.RoomEmpty).Apply);
        Assert.True(Updates.DecideAutoApply(Auto(channel: "edge"), "release", edgeBuild, "0.3.0", StopReason.RoomEmpty).Apply);
    }

    [Fact]
    public void Staging_is_for_release_installs_with_auto_on_and_an_update_available()
    {
        var status = new UpdateStatus("0.2.0", "0.3.0", true, null, null, "release") { Auto = true };
        Assert.True(Updates.ShouldStage(status));
        Assert.False(Updates.ShouldStage(status with { Auto = false }));
        Assert.False(Updates.ShouldStage(status with { Available = false }));
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bspeak-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Touch(string root, string rel, string text = "x")
    {
        var path = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Swap_replaces_files_and_adds_new_ones()
    {
        var root = TempDir();
        var from = Path.Combine(root, "new");
        var to = Path.Combine(root, "bin");
        Touch(from, "bspeak.dll", "v2");
        Touch(from, "voices/a.bin", "voice");
        Touch(to, "bspeak.dll", "v1");
        Touch(to, "keep.txt", "untouched");
        try
        {
            Updates.Swap(from, to);
            Assert.Equal("v2", File.ReadAllText(Path.Combine(to, "bspeak.dll")));
            Assert.Equal("voice", File.ReadAllText(Path.Combine(to, "voices", "a.bin")));
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(to, "keep.txt")));
            Assert.Empty(Directory.GetFiles(to, "*.old-*"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Swap_sets_a_file_in_use_aside_instead_of_failing()
    {
        var root = TempDir();
        var from = Path.Combine(root, "new");
        var to = Path.Combine(root, "bin");
        Touch(from, "bspeak.dll", "v2");
        Touch(to, "bspeak.dll", "v1");
        try
        {
            // Open the way a running program holds its own files: readable, renamable, not writable.
            using (var held = new FileStream(Path.Combine(to, "bspeak.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                Updates.Swap(from, to);
            Assert.Equal("v2", File.ReadAllText(Path.Combine(to, "bspeak.dll")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_swap_that_fails_part_way_puts_the_old_build_back()
    {
        var root = TempDir();
        var from = Path.Combine(root, "new");
        var to = Path.Combine(root, "bin");
        Touch(from, "a.dll", "a2");
        Touch(from, "b.dll", "b2");
        Touch(from, "c.dll", "c2");
        Touch(to, "a.dll", "a1");
        Touch(to, "b.dll", "b1");
        Touch(to, "c.dll", "c1");
        try
        {
            // c.dll is locked so it can be neither renamed nor replaced: the swap must fail and undo a and b.
            if (!OperatingSystem.IsWindows()) return; // POSIX lets a held file be renamed; nothing to provoke
            using (new FileStream(Path.Combine(to, "c.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<IOException>(() => Updates.Swap(from, to));
            Assert.Equal("a1", File.ReadAllText(Path.Combine(to, "a.dll")));
            Assert.Equal("b1", File.ReadAllText(Path.Combine(to, "b.dll")));
            Assert.Equal("c1", File.ReadAllText(Path.Combine(to, "c.dll")));
            Assert.Empty(Directory.GetFiles(to, "*.old-*"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static readonly Microsoft.Extensions.Logging.ILogger Log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <summary>A release install in <paramref name="bin"/> with a user's own file and folder beside it.</summary>
    private static void OldReleaseInstall(string bin, bool manifest)
    {
        Touch(bin, "bspeak.exe", "v1");
        Touch(bin, "bspeak.release", "0.2.0");
        Touch(bin, "hostfxr.dll");                       // self-contained runtime the new build does not ship
        Touch(bin, "mscordaccore_amd64_amd64_10.0.1.dll"); // versioned runtime file
        Touch(bin, "dropped.dll");                       // an app file the new build no longer has
        Touch(bin, "skill/b-speak/SKILL.md");
        Touch(bin, "skill/b-speak/extra-note.md");
        Touch(bin, "bspeak.exe.old-20261201000000");
        // Not b-speak's: the archive was unzipped into a folder shared with other things.
        Touch(bin, "notes.txt", "mine");
        Touch(bin, "other-tool/other-tool.exe", "theirs");
        Touch(bin, "other-tool/hostfxr.dll", "theirs");
        if (manifest)
            File.WriteAllLines(Path.Combine(bin, Updates.ManifestFile),
                ["bspeak.exe", "bspeak.release", "hostfxr.dll", "mscordaccore_amd64_amd64_10.0.1.dll", "dropped.dll", "skill/b-speak/SKILL.md", "skill/b-speak/extra-note.md"]);
    }

    /// <summary>The new build: framework-dependent, so no hostfxr.dll, and no dropped.dll.</summary>
    private static void NewBuild(string from)
    {
        Touch(from, "bspeak.exe", "v2");
        Touch(from, "bspeak.release", "0.3.0");
        Touch(from, "skill/b-speak/SKILL.md", "new skill");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_update_never_removes_a_file_b_speak_did_not_put_there(bool manifest)
    {
        var root = TempDir();
        var bin = Path.Combine(root, "bin");
        var from = Path.Combine(root, "new");
        OldReleaseInstall(bin, manifest);
        NewBuild(from);
        try
        {
            Updates.InstallFiles(from, bin, Path.Combine(root, "profile"), Log);
            Assert.Equal("v2", File.ReadAllText(Path.Combine(bin, "bspeak.exe")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(bin, "notes.txt")));
            Assert.Equal("theirs", File.ReadAllText(Path.Combine(bin, "other-tool", "other-tool.exe")));
            Assert.Equal("theirs", File.ReadAllText(Path.Combine(bin, "other-tool", "hostfxr.dll")));
            Assert.True(File.Exists(Path.Combine(bin, "skill", "b-speak", "extra-note.md")));
            Assert.True(File.Exists(Path.Combine(bin, "bspeak.exe.old-20261201000000")));
            // The breakage this exists for: the stale runtime is gone either way.
            Assert.False(File.Exists(Path.Combine(bin, "hostfxr.dll")));
            Assert.False(File.Exists(Path.Combine(bin, "mscordaccore_amd64_amd64_10.0.1.dll")));
            // An app file only goes when a manifest says b-speak put it there.
            Assert.Equal(!manifest, File.Exists(Path.Combine(bin, "dropped.dll")));
            // And the update leaves a manifest of exactly what it placed.
            Assert.Equal(["bspeak.exe", "bspeak.files", "bspeak.release", "skill/b-speak/SKILL.md"], Updates.ReadManifest(bin));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void With_a_manifest_only_listed_files_the_new_build_lacks_are_stale()
    {
        var root = TempDir();
        var bin = Path.Combine(root, "bin");
        OldReleaseInstall(bin, manifest: true);
        try
        {
            var stale = Updates.StaleFiles(bin, ["bspeak.exe", "bspeak.release", "skill/b-speak/SKILL.md"], root, Updates.ReadManifest(bin));
            Assert.Equal(["dropped.dll", "hostfxr.dll", "mscordaccore_amd64_amd64_10.0.1.dll"], stale.Order());
            // A manifest line that leaves the folder is ignored.
            Assert.Empty(Updates.StaleFiles(bin, [], root, ["../outside.txt", "..\\outside.txt"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Without_a_manifest_only_known_runtime_files_beside_the_executable_are_stale()
    {
        var root = TempDir();
        var bin = Path.Combine(root, "bin");
        OldReleaseInstall(bin, manifest: false);
        try
        {
            var stale = Updates.StaleFiles(bin, ["bspeak.exe", "bspeak.release"], root, null);
            Assert.Equal(["hostfxr.dll", "mscordaccore_amd64_amd64_10.0.1.dll"], stale.Order());
            // A runtime file the new build ships is kept.
            Assert.Equal(["mscordaccore_amd64_amd64_10.0.1.dll"], Updates.StaleFiles(bin, ["hostfxr.dll"], root, null));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("hostfxr.dll", true)]
    [InlineData("libhostfxr.so", true)]
    [InlineData("libcoreclr.dylib", true)]
    [InlineData("coreclr.dll", true)]
    [InlineData("System.Private.CoreLib.dll", true)]
    [InlineData("mscordaccore_amd64_amd64_10.0.1126.37416.dll", true)]
    [InlineData("createdump", true)]
    [InlineData("bspeak.dll", false)]
    [InlineData("notes.txt", false)]
    [InlineData("System.Text.Json.dll", false)]
    public void Knows_the_dotnet_runtime_files(string name, bool known) =>
        Assert.Equal(known, Updates.IsKnownRuntimeArtifact(name));

    [Fact]
    public void Stale_files_never_include_the_profile_even_if_it_sits_inside_bin()
    {
        var bin = TempDir();
        var profile = Path.Combine(bin, "profile");
        Touch(bin, "bspeak.exe");
        Touch(profile, "config.json");
        try
        {
            Assert.Empty(Updates.StaleFiles(bin, ["bspeak.exe"], profile, ["profile/config.json"]));
            // BSPEAK_HOME pointed at the bin folder itself: everything in it is the user's.
            Assert.Empty(Updates.StaleFiles(bin, [], bin, ["bspeak.exe"]));
        }
        finally { Directory.Delete(bin, recursive: true); }
    }
}
