using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Host;

/// <summary>Update settings (the <c>updates</c> section of config.json).</summary>
public sealed class UpdateOptions
{
    /// <summary>Check GitHub for a newer release (at most once a day, in the background).</summary>
    public bool Check { get; set; } = true;

    /// <summary>
    /// <c>stable</c> (the default) follows tagged releases. <c>edge</c> also takes the rolling prerelease built from
    /// every merge to main, and <c>nightly</c> the one built from main every night; each takes whichever of that and
    /// the latest stable release is newer.
    /// </summary>
    public string Channel { get; set; } = UpdateChannel.Stable;

    /// <summary>
    /// Install updates without asking: the host downloads one in the background and swaps it in only when it stops
    /// because the room is empty or someone ran <c>bspeak host delete</c>. Release installs only.
    /// </summary>
    public bool Auto { get; set; } = true;

    /// <summary>The GitHub repository releases come from.</summary>
    public string Repo { get; set; } = "BlakeHastings/b-speak";

    /// <summary>The GitHub API root. Only tests and mirrors change it.</summary>
    public string Api { get; set; } = "https://api.github.com";
}

/// <summary>The three update channels.</summary>
public static class UpdateChannel
{
    public const string Stable = "stable";
    public const string Edge = "edge";
    public const string Nightly = "nightly";

    /// <summary>The GitHub release tag the edge channel is published under. It never starts with "v", so MinVer and release-please ignore it.</summary>
    public const string EdgeTag = "edge";

    /// <summary>The GitHub release tag the nightly channel is published under, likewise without a "v".</summary>
    public const string NightlyTag = "nightly";

    /// <summary>The channel a setting names; anything unknown counts as stable.</summary>
    public static string Normalize(string? channel) => channel?.Trim().ToLowerInvariant() switch
    {
        Edge => Edge,
        Nightly => Nightly,
        _ => Stable,
    };

    /// <summary>The rolling prerelease tag a channel reads besides the latest stable release, or null for stable.</summary>
    public static string? RollingTag(string? channel) => Normalize(channel) switch
    {
        Edge => EdgeTag,
        Nightly => NightlyTag,
        _ => null,
    };

    /// <summary>Whether a release tag is one of the rolling prereleases (edge or nightly).</summary>
    public static bool IsRollingTag(string tag) => tag is EdgeTag or NightlyTag;
}

/// <summary>Where the skill was installed (~/.bspeak/install.json), so updates can refresh it.</summary>
public sealed class InstallInfo
{
    /// <summary>Folders the skill was copied into; updates refresh them.</summary>
    public List<string> SkillDirs { get; set; } = [];

    public static string Path => System.IO.Path.Combine(Profile.Home, "install.json");

    public static InstallInfo Load()
    {
        try { return File.Exists(Path) ? Profile.FromJson<InstallInfo>(File.ReadAllText(Path)) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Profile.Home);
        File.WriteAllText(Path, Profile.ToJson(this));
    }
}

public sealed record ReleaseAsset([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("browser_download_url")] string Url);

public sealed record Release(
    [property: JsonPropertyName("tag_name")] string Tag,
    [property: JsonPropertyName("html_url")] string Url,
    [property: JsonPropertyName("assets")] List<ReleaseAsset> Assets)
{
    [JsonPropertyName("prerelease")] public bool Prerelease { get; init; }
    [JsonPropertyName("draft")] public bool Draft { get; init; }
    [JsonPropertyName("target_commitish")] public string? Target { get; init; }

    /// <summary>
    /// The version the release carries: from a <c>vX.Y.Z</c> tag, or, for a rolling release whose tag is just "edge"
    /// or "nightly", from its archive names (<c>bspeak-0.2.1-alpha.0.5-win-x64.zip</c>).
    /// </summary>
    public string Version =>
        Tag.Length > 1 && Tag[0] == 'v' && char.IsDigit(Tag[1]) ? Tag[1..]
        : Assets.Select(a => Updates.ArchiveVersion(a.Name)).FirstOrDefault(v => v is not null) ?? Tag;

    /// <summary>
    /// Where to read what changed: the release notes for a tagged release, or the commit history up to the build
    /// for edge and nightly (their release pages are replaced by the next build).
    /// </summary>
    public string NotesUrl(string repo) =>
        UpdateChannel.IsRollingTag(Tag) && Target is { Length: > 0 } sha ? $"https://github.com/{repo}/commits/{sha}" : Url;
}

/// <param name="Note">Why no update is offered when that needs saying, such as an edge build on the stable channel.</param>
public sealed record UpdateStatus(string Current, string? Latest, bool Available, string? ReleaseUrl, DateTimeOffset? CheckedAt, string Method)
{
    public string Channel { get; init; } = UpdateChannel.Stable;
    public bool Auto { get; init; }
    public string? Note { get; init; }
}

/// <summary>A downloaded, checksum-verified and unpacked release, waiting to be swapped in (staging/&lt;version&gt;/staged.json).</summary>
public sealed record StagedUpdate(string Version, string Channel, string Notes, string Files, DateTimeOffset At);

/// <summary>What the last automatic update did, for the next brief (auto-update.json).</summary>
public sealed record AutoUpdateRecord(bool Installed, string From, string To, string Notes, string? Error, DateTimeOffset At);

/// <summary>Why the host is stopping, which decides whether an update may be swapped in.</summary>
public enum StopReason
{
    /// <summary>Ctrl+C, a signal, or a crash: not known to be a quiet moment.</summary>
    Other,

    /// <summary>The room stayed empty long enough (<c>RoomService.ShouldShutDown</c>).</summary>
    RoomEmpty,

    /// <summary><c>bspeak host delete</c> (or <c>bspeak update</c>, which stops the host first).</summary>
    Requested,
}

public sealed record AutoApplyDecision(bool Apply, string Reason);

/// <summary>Where an update has got to, for a person watching it.</summary>
public enum UpdateStage
{
    /// <summary>Downloading the archive: <see cref="UpdateProgress.Bytes"/> of <see cref="UpdateProgress.Total"/> (null when the server does not say).</summary>
    Downloading,
    /// <summary>The archive is down; checking it against SHA256SUMS.</summary>
    Verifying,
    /// <summary>The checksum matched; <see cref="UpdateProgress.Detail"/> is the SHA-256.</summary>
    Verified,
    /// <summary>Unpacked into staging; <see cref="UpdateProgress.Count"/> files.</summary>
    Unpacked,
    /// <summary>The same version was already downloaded and verified (in the background); nothing to download.</summary>
    Reused,
    /// <summary>Swapping the files in.</summary>
    Installing,
    /// <summary>The installed build was already as new; nothing was swapped.</summary>
    AlreadyInstalled,
    /// <summary>Files the previous build placed that the new one lacks were removed; <see cref="UpdateProgress.Count"/> of them.</summary>
    FilesRemoved,
    /// <summary>The skill was copied into <see cref="UpdateProgress.Count"/> folders.</summary>
    SkillRefreshed,
    /// <summary>The skill could not be refreshed; <see cref="UpdateProgress.Detail"/> says why. The update itself went ahead.</summary>
    SkillFailed,
}

/// <summary>One report from an update in progress. Reports only: nothing about how an update decides or swaps depends on them.</summary>
public sealed record UpdateProgress(UpdateStage Stage, long Bytes = 0, long? Total = null, string? Detail = null, int Count = 0);

/// <summary>Finds newer releases on GitHub and installs them in place.</summary>
public static class Updates
{
    internal sealed record Cache(string Latest, string Url, DateTimeOffset CheckedAt, string? Channel = null);

    private static string CachePath => Path.Combine(Profile.Home, "update.json");
    private static string StagingRoot => Path.Combine(Profile.Home, "staging");
    private static string LockPath => Path.Combine(Profile.Home, "update.lock");
    public static string RecordPath => Path.Combine(Profile.Home, "auto-update.json");

    /// <summary>The marker a release archive carries; it holds the version.</summary>
    public const string MarkerFile = "bspeak.release";

    /// <summary>"release" for a downloaded build (its archive carries a bspeak.release marker), "source" for a local build.</summary>
    public static string InstallMethod => File.Exists(Path.Combine(AppContext.BaseDirectory, MarkerFile)) ? "release" : "source";

    /// <summary>This build's version, from the git tag it was built from (MinVer), without build metadata.</summary>
    public static string CurrentVersion
    {
        get
        {
            var v = typeof(Updates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
    }

    /// <summary>The version installed in <paramref name="binDir"/> now, from its marker, which an update rewrites (the running process may be older).</summary>
    public static string? InstalledVersion(string binDir)
    {
        try { return File.ReadAllText(Path.Combine(binDir, MarkerFile)).Trim() is { Length: > 0 } v ? v : null; }
        catch { return null; }
    }

    /// <summary>True when <paramref name="candidate"/> is a newer semantic version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string candidate, string current) => CompareVersions(candidate, current) > 0;

    /// <summary>
    /// Semantic Version 2.0 precedence: major, minor, patch numerically; a prerelease sorts before its release;
    /// prerelease identifiers compare left to right, numbers numerically and below words, and a shorter list first
    /// when the rest are equal. Build metadata (+...) is ignored. So 0.2.1-alpha.0.9 &lt; 0.2.1-alpha.0.10 &lt; 0.2.1.
    /// </summary>
    public static int CompareVersions(string a, string b)
    {
        var (aCore, aPre) = Split(a);
        var (bCore, bPre) = Split(b);
        for (var i = 0; i < 3; i++)
        {
            var c = aCore[i].CompareTo(bCore[i]);
            if (c != 0) return c;
        }
        // A release sorts after any prerelease of the same version.
        if (aPre.Length == 0 && bPre.Length == 0) return 0;
        if (aPre.Length == 0) return 1;
        if (bPre.Length == 0) return -1;
        for (var i = 0; i < Math.Min(aPre.Length, bPre.Length); i++)
        {
            var aNum = long.TryParse(aPre[i], out var an);
            var bNum = long.TryParse(bPre[i], out var bn);
            var c = (aNum, bNum) switch
            {
                (true, true) => an.CompareTo(bn),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(aPre[i], bPre[i]),
            };
            if (c != 0) return Math.Sign(c);
        }
        return aPre.Length.CompareTo(bPre.Length);

        static (long[] Core, string[] Pre) Split(string s)
        {
            s = s.Trim().TrimStart('v');
            var plus = s.IndexOf('+');
            if (plus >= 0) s = s[..plus];
            var dash = s.IndexOf('-');
            var core = (dash >= 0 ? s[..dash] : s).Split('.');
            var nums = new long[3];
            for (var i = 0; i < 3 && i < core.Length; i++) long.TryParse(core[i], out nums[i]);
            return (nums, dash >= 0 ? s[(dash + 1)..].Split('.') : []);
        }
    }

    private static readonly Regex ArchiveName = new(@"^bspeak-(?<v>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)-(?:win|linux|osx)-(?:x64|arm64)\.(?:zip|tar\.gz)$", RegexOptions.CultureInvariant);

    /// <summary>The version in a release archive's file name, or null when it is not one.</summary>
    public static string? ArchiveVersion(string assetName) => ArchiveName.Match(assetName) is { Success: true } m ? m.Groups["v"].Value : null;

    /// <summary>The archive this platform downloads from <paramref name="release"/>.</summary>
    public static string ArchiveFor(Release release, string platform) =>
        $"bspeak-{release.Version}-{platform}{(platform.StartsWith("win") ? ".zip" : ".tar.gz")}";

    /// <summary>
    /// True when the release is fully published for <paramref name="platform"/>: not a draft, with this platform's
    /// archive and the SHA256SUMS that lists it. A release still uploading its assets does not count yet.
    /// </summary>
    public static bool IsComplete(Release release, string platform) =>
        !release.Draft
        && release.Assets.Any(a => a.Name == ArchiveFor(release, platform))
        && release.Assets.Any(a => a.Name == "SHA256SUMS");

    /// <summary>
    /// The release a channel offers: the latest stable release, or on edge and nightly whichever of that and the
    /// channel's rolling build is newer (so such an install still moves to a stable release that overtakes it). On a
    /// tie the stable release wins, for its release notes. Incomplete releases are skipped.
    /// </summary>
    public static Release? Choose(string channel, Release? stable, Release? rolling, string platform)
    {
        var candidates = new List<Release>();
        if (stable is not null && IsComplete(stable, platform)) candidates.Add(stable);
        if (UpdateChannel.Normalize(channel) != UpdateChannel.Stable && rolling is not null && IsComplete(rolling, platform)) candidates.Add(rolling);
        return candidates.OrderByDescending(r => r.Version, Comparer<string>.Create(CompareVersions)).FirstOrDefault();
    }

    /// <summary>
    /// Whether <paramref name="offered"/> is an update for <paramref name="current"/>, and a note when the answer
    /// needs explaining. Never offers an older version: an edge build on the stable channel keeps running until a
    /// stable release newer than it ships.
    /// </summary>
    public static (bool Available, string? Note) Assess(string current, string? offered, string channel)
    {
        if (offered is null) return (false, null);
        if (IsNewer(offered, current)) return (true, null);
        if (IsNewer(current, offered) && UpdateChannel.Normalize(channel) == UpdateChannel.Stable)
            return (false, $"This build ({current}) is newer than the latest stable release ({offered}). It stays until a stable release newer than it ships; b-speak never moves back to an older version.");
        return (false, null);
    }

    /// <summary>The cached answer, refreshed from GitHub when older than a day (or when <paramref name="force"/>, or the channel changed). Never throws.</summary>
    public static async Task<UpdateStatus> CheckAsync(UpdateOptions options, bool force = false, CancellationToken ct = default)
    {
        var method = InstallMethod;
        var channel = UpdateChannel.Normalize(options.Channel);
        var cache = ReadCache();
        if (force || cache is null || UpdateChannel.Normalize(cache.Channel) != channel || DateTimeOffset.UtcNow - cache.CheckedAt > TimeSpan.FromDays(1))
        {
            try
            {
                var release = await FindAsync(options, ct);
                cache = new Cache(release.Version, release.NotesUrl(options.Repo), DateTimeOffset.UtcNow, channel);
                Directory.CreateDirectory(Profile.Home);
                File.WriteAllText(CachePath, Profile.ToJson(cache));
            }
            catch { /* offline, rate limited, or a release half published: keep what we had */ }
        }
        if (cache is not null && UpdateChannel.Normalize(cache.Channel) != channel) cache = null;
        var current = InstalledVersion(AppContext.BaseDirectory) ?? CurrentVersion;
        var (available, note) = Assess(current, cache?.Latest, channel);
        return new UpdateStatus(current, cache?.Latest, available, cache?.Url, cache?.CheckedAt, method)
        {
            Channel = channel,
            Auto = options.Auto && method == "release",
            Note = note,
        };
    }

    /// <summary>What the brief tells an agent when an update is waiting, or null.</summary>
    public static string? Notice(UpdateStatus status)
    {
        if (!status.Available) return null;
        if (status.Auto) return null; // it installs itself at the next quiet stop; nothing for the agent to do
        var how = status.Method == "source"
            ? "This copy was built from source: if they agree, update the clone (git pull) and rerun scripts/install-from-source.sh."
            : "If they agree, run `bspeak update`. It stops the host, installs the new version and refreshes the skill, then exits; after that, join the room again and carry on where you were.";
        return $"""
            ## Update available

            b-speak {status.Latest} is out; this is {status.Current}. Before going further, ask the user whether they want to update now. {how} If they decline, continue as normal.
            """;
    }

    /// <summary>What the brief says after an automatic update ran while nobody was using b-speak, or null.</summary>
    public static string? Notice(AutoUpdateRecord? record) => record switch
    {
        null => null,
        { Installed: true } => $"""
            ## b-speak updated itself

            While nobody was using it, b-speak updated from {record.From} to {record.To}. What changed: {record.Notes}. Mention it to the user in one short sentence when you say hello, then carry on.
            """,
        _ => $"""
            ## Automatic update failed

            b-speak could not update itself to {record.To}: {record.Error} It is still on {record.From} and works as before. Mention it to the user in one short sentence; `bspeak update` tries again.
            """,
    };

    private static Cache? ReadCache()
    {
        try { return File.Exists(CachePath) ? Profile.FromJson<Cache>(File.ReadAllText(CachePath)) : null; }
        catch { return null; }
    }

    private static HttpClient Http(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("b-speak-updater");
        return http;
    }

    private static bool IsGitHub(UpdateOptions options) => options.Api.TrimEnd('/') == "https://api.github.com";

    /// <summary>The release this machine's channel offers. Throws when nothing complete can be found.</summary>
    public static async Task<Release> FindAsync(UpdateOptions options, CancellationToken ct)
    {
        var channel = UpdateChannel.Normalize(options.Channel);
        Release? stable = null, rolling = null;
        Exception? stableError = null;
        try { stable = await LatestReleaseAsync(options, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { stableError = ex; }
        if (UpdateChannel.RollingTag(channel) is { } tag)
        {
            // An edge or nightly lookup that fails must not fall back to stable alone: the answer would be cached as "nothing newer".
            rolling = await RollingReleaseAsync(options, tag, ct);
        }
        return Choose(channel, stable, rolling, Platform)
            ?? throw new InvalidDataException($"No complete {channel} release for {Platform} was found.", stableError);
    }

    /// <summary>
    /// The latest stable release from GitHub's API, or, when the API refuses (it allows 60 calls an hour per IP),
    /// from the releases/latest redirect with asset links built from the naming convention.
    /// </summary>
    public static async Task<Release> LatestReleaseAsync(UpdateOptions options, CancellationToken ct)
    {
        using var http = Http(TimeSpan.FromSeconds(10));
        try
        {
            var json = await http.GetStringAsync($"{options.Api.TrimEnd('/')}/repos/{options.Repo}/releases/latest", ct);
            return ParseRelease(json);
        }
        catch (Exception ex) when (IsGitHub(options) && ex is HttpRequestException or JsonException or InvalidDataException)
        {
            using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            noRedirect.DefaultRequestHeaders.UserAgent.ParseAdd("b-speak-updater");
            using var response = await noRedirect.GetAsync($"https://github.com/{options.Repo}/releases/latest", ct);
            var tag = response.Headers.Location?.ToString().Split('/').LastOrDefault();
            if (tag is null || !tag.StartsWith('v')) throw new InvalidDataException("Could not find the latest release.", ex);
            var version = tag.TrimStart('v');
            var download = $"https://github.com/{options.Repo}/releases/download/{tag}/";
            var archive = $"bspeak-{version}-{Platform}{(OperatingSystem.IsWindows() ? ".zip" : ".tar.gz")}";
            return new Release(tag, $"https://github.com/{options.Repo}/releases/tag/{tag}",
                [new ReleaseAsset(archive, download + archive), new ReleaseAsset("SHA256SUMS", download + "SHA256SUMS")]);
        }
    }

    /// <summary>
    /// A rolling prerelease (<paramref name="tag"/> is "edge" or "nightly"). Drafts are invisible here, so a build
    /// still uploading is never seen.
    /// </summary>
    public static async Task<Release> RollingReleaseAsync(UpdateOptions options, string tag, CancellationToken ct)
    {
        using var http = Http(TimeSpan.FromSeconds(10));
        var json = await http.GetStringAsync($"{options.Api.TrimEnd('/')}/repos/{options.Repo}/releases/tags/{tag}", ct);
        return ParseRelease(json);
    }

    /// <summary>GitHub's own JSON: the serializer's defaults, with names as <see cref="Release"/> spells them.</summary>
    private static readonly JsonSerializerOptions GitHubJson = new() { TypeInfoResolver = HostJson.Default };

    /// <summary>Reads a GitHub release response.</summary>
    public static Release ParseRelease(string json)
    {
        var release = JsonSerializer.Deserialize(json, GitHubJson.Info<Release>()) ?? throw new InvalidDataException("Empty release.");
        return release with { Assets = release.Assets ?? [] };
    }

    /// <summary>The release platform name for this machine, as used in asset names.</summary>
    public static string Platform
    {
        get
        {
            var arch = RuntimeInformation.OSArchitecture switch { Architecture.Arm64 => "arm64", _ => "x64" };
            var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            return $"{os}-{arch}";
        }
    }

    /// <summary>
    /// The automatic update rule. It applies only on a release install with auto on, only a build already
    /// downloaded and verified, only when that build is newer than what is installed now and on the channel
    /// configured now, and only when the host stops at a quiet moment: the room emptied, or someone asked it to stop.
    /// </summary>
    public static AutoApplyDecision DecideAutoApply(UpdateOptions options, string method, StagedUpdate? staged, string? installed, StopReason reason)
    {
        if (!options.Auto) return new(false, "updates.auto is off");
        if (method != "release") return new(false, "built from source: update with git");
        if (staged is null) return new(false, "no update downloaded");
        if (UpdateChannel.Normalize(staged.Channel) != UpdateChannel.Normalize(options.Channel)) return new(false, $"the downloaded update is for the {staged.Channel} channel");
        if (installed is not null && !IsNewer(staged.Version, installed)) return new(false, $"{installed} is already installed");
        return reason switch
        {
            StopReason.RoomEmpty => new(true, "the room is empty"),
            StopReason.Requested => new(true, "the host was asked to stop"),
            _ => new(false, "the host did not stop at a quiet moment"),
        };
    }

    /// <summary>True when the host should download an update in the background, ready for the next quiet stop.</summary>
    public static bool ShouldStage(UpdateStatus status) => status.Auto && status.Available;

    /// <summary>The update waiting in staging, if one is complete.</summary>
    public static StagedUpdate? ReadStaged()
    {
        try
        {
            if (!Directory.Exists(StagingRoot)) return null;
            return Directory.EnumerateFiles(StagingRoot, "staged.json", SearchOption.AllDirectories)
                .Select(f => { try { return Profile.FromJson<StagedUpdate>(File.ReadAllText(f)); } catch { return null; } })
                .Where(s => s is not null && Directory.Exists(s.Files))
                .OrderByDescending(s => s!.Version, Comparer<string>.Create(CompareVersions))
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// Downloads <paramref name="release"/> for this platform, checks it against SHA256SUMS and unpacks it into
    /// staging. Nothing in the install changes. A build already staged is reused.
    /// </summary>
    public static async Task<StagedUpdate> StageAsync(Release release, UpdateOptions options, ILogger logger, CancellationToken ct = default, IProgress<UpdateProgress>? progress = null)
    {
        if (ReadStaged() is { } ready && ready.Version == release.Version)
        {
            progress?.Report(new UpdateProgress(UpdateStage.Reused, Detail: ready.Version));
            return ready;
        }

        var archiveName = ArchiveFor(release, Platform);
        var archive = release.Assets.FirstOrDefault(a => a.Name == archiveName)
            ?? throw new InvalidOperationException($"Release {release.Tag} has no build for {Platform} ({archiveName}).");
        var sums = release.Assets.FirstOrDefault(a => a.Name == "SHA256SUMS")
            ?? throw new InvalidOperationException($"Release {release.Tag} has no SHA256SUMS.");

        try { if (Directory.Exists(StagingRoot)) Directory.Delete(StagingRoot, recursive: true); } catch { }
        var staging = Path.Combine(StagingRoot, release.Version);
        Directory.CreateDirectory(staging);
        var download = Path.Combine(staging, archiveName);

        using (var http = Http(TimeSpan.FromMinutes(10)))
        {
            logger.LogInformation("[update] downloading {Archive}", archiveName);
            using (var response = await http.GetAsync(archive.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var src = await response.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(download);
                progress?.Report(new UpdateProgress(UpdateStage.Downloading, 0, total));
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress?.Report(new UpdateProgress(UpdateStage.Downloading, done, total));
                }
            }
            progress?.Report(new UpdateProgress(UpdateStage.Verifying));
            var expected = (await http.GetStringAsync(sums.Url, ct)).Split('\n')
                .Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == archiveName)?[0]
                ?? throw new InvalidDataException($"SHA256SUMS has no entry for {archiveName}.");
            await using var file = File.OpenRead(download);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{archiveName} failed its checksum (expected {expected}, got {actual}).");
            logger.LogInformation("[update] {Archive} matches SHA256SUMS ({Sha})", archiveName, actual);
            progress?.Report(new UpdateProgress(UpdateStage.Verified, Detail: actual));
        }

        var unpacked = Path.Combine(staging, "files");
        if (archiveName.EndsWith(".zip")) ZipFile.ExtractToDirectory(download, unpacked);
        else
        {
            Directory.CreateDirectory(unpacked);
            await using var gz = new GZipStream(File.OpenRead(download), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gz, unpacked, overwriteFiles: true, ct);
        }
        File.Delete(download);
        if (InstalledVersion(unpacked) != release.Version)
            throw new InvalidDataException($"{archiveName} does not carry the version it claims ({release.Version}).");
        progress?.Report(new UpdateProgress(UpdateStage.Unpacked, Count: Directory.EnumerateFiles(unpacked, "*", SearchOption.AllDirectories).Count()));

        var staged = new StagedUpdate(release.Version, UpdateChannel.Normalize(options.Channel), release.NotesUrl(options.Repo), unpacked, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(staging, "staged.json"), Profile.ToJson(staged));
        return staged;
    }

    /// <summary>
    /// Swaps a staged update into <paramref name="binDir"/>, under the update lock. Returns false, changing nothing,
    /// when the installed build is already as new (another updater got there first). If the swap fails part way,
    /// every file is put back and the exception is rethrown: the old version keeps working.
    /// </summary>
    public static bool Install(StagedUpdate staged, string binDir, ILogger logger, IProgress<UpdateProgress>? progress = null)
    {
        using var lockFile = AcquireLock(TimeSpan.FromSeconds(60))
            ?? throw new IOException("Another update is in progress.");
        if (InstalledVersion(binDir) is { } installed && !IsNewer(staged.Version, installed))
        {
            logger.LogInformation("[update] {Installed} is already installed; not installing {Version}", installed, staged.Version);
            progress?.Report(new UpdateProgress(UpdateStage.AlreadyInstalled, Detail: installed));
            return false;
        }
        progress?.Report(new UpdateProgress(UpdateStage.Installing, Detail: staged.Version));
        InstallFiles(staged.Files, binDir, Profile.Home, logger, progress);
        try { progress?.Report(new UpdateProgress(UpdateStage.SkillRefreshed, Count: RefreshSkills(Path.Combine(binDir, "skill")))); }
        catch (Exception ex)
        {
            logger.LogWarning("[update] could not refresh the skill: {Error}", ex.Message);
            progress?.Report(new UpdateProgress(UpdateStage.SkillFailed, Detail: ex.Message));
        }
        try { Directory.Delete(StagingRoot, recursive: true); } catch { }
        return true;
    }

    /// <summary>
    /// Downloads the release this machine's channel offers, verifies it, stops the host and swaps it in. Used by
    /// <c>bspeak update</c>; the files in use are renamed aside, which works even on Windows.
    /// </summary>
    /// <param name="progress">Told where the update has got to, for a person watching. Reports only.</param>
    public static async Task<Release> ApplyAsync(UpdateOptions options, ILogger logger, Func<Task> stopHost, CancellationToken ct = default, IProgress<UpdateProgress>? progress = null)
    {
        var release = await FindAsync(options, ct);
        if (!IsNewer(release.Version, InstalledVersion(AppContext.BaseDirectory) ?? CurrentVersion))
            throw new InvalidOperationException($"{release.Version} is not newer than this build; b-speak never moves back to an older version.");
        var staged = await StageAsync(release, options, logger, ct, progress);
        await stopHost();
        Install(staged, AppContext.BaseDirectory, logger, progress);
        return release;
    }

    /// <summary>The manifest an install leaves next to the executable: every file it placed, one relative path per line.</summary>
    public const string ManifestFile = "bspeak.files";

    /// <summary>
    /// Swaps the unpacked build in <paramref name="from"/> into <paramref name="binDir"/>, removes the files the
    /// previous build placed that this one lacks (<see cref="StaleFiles"/>), and writes the new manifest. Holds no
    /// lock and touches nothing outside <paramref name="binDir"/>; <see cref="Install"/> wraps it.
    /// </summary>
    public static void InstallFiles(string from, string binDir, string profileHome, ILogger logger, IProgress<UpdateProgress>? progress = null)
    {
        var incoming = Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(from, f).Replace('\\', '/')).ToList();
        // Read before the swap: the new archive may carry its own manifest.
        var previous = ReadManifest(binDir);
        var release = File.Exists(Path.Combine(binDir, MarkerFile));
        Swap(from, binDir);
        var removed = 0;
        if (release)
        {
            foreach (var stale in StaleFiles(binDir, incoming, profileHome, previous))
            {
                logger.LogInformation("[update] removing {File}: the new build does not have it", stale);
                RemoveOrSetAside(Path.Combine(binDir, stale));
                removed++;
            }
        }
        progress?.Report(new UpdateProgress(UpdateStage.FilesRemoved, Count: removed));
        WriteManifest(binDir, incoming);
    }

    /// <summary>The files the last install placed in <paramref name="binDir"/>, or null when it left no manifest (installs up to 0.2.0, source builds).</summary>
    public static IReadOnlyList<string>? ReadManifest(string binDir)
    {
        var path = Path.Combine(binDir, ManifestFile);
        try { return File.Exists(path) ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : null; }
        catch { return null; }
    }

    private static void WriteManifest(string binDir, IEnumerable<string> files)
    {
        var lines = files.Append(ManifestFile).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal);
        File.WriteAllLines(Path.Combine(binDir, ManifestFile), lines);
    }

    /// <summary>
    /// Runtime files a self-contained build puts next to the executable. Left behind under a framework-dependent
    /// build they make it start on a stale runtime and fail ("You must install or update .NET"). Only these are
    /// removed from an install that has no manifest.
    /// </summary>
    private static readonly Regex KnownRuntimeArtifact = new(
        @"^(?:lib)?(?:hostfxr|hostpolicy|coreclr|clrjit|clrgc|clrgcexp|mscordbi|mscordaccore(?:_[A-Za-z0-9_.]+)?|mscorrc|System\.Native|System\.Globalization\.Native|System\.IO\.Compression\.Native|System\.Net\.Security\.Native|System\.Security\.Cryptography\.Native\.(?:OpenSsl|Apple)|Microsoft\.DiaSymReader\.Native\.[A-Za-z0-9]+)\.(?:dll|so|dylib)$|^System\.Private\.CoreLib\.dll$|^createdump(?:\.exe)?$",
        RegexOptions.CultureInvariant);

    /// <summary>True for a file name in <see cref="KnownRuntimeArtifact"/>.</summary>
    public static bool IsKnownRuntimeArtifact(string fileName) => KnownRuntimeArtifact.IsMatch(fileName);

    /// <summary>
    /// The files to remove after an update, so a leftover cannot break the new build (a self-contained build's
    /// hostfxr.dll once made a later framework-dependent build start on a stale runtime). Never a file b-speak did
    /// not put there: a release archive may sit in a folder shared with other programs.
    /// <list type="bullet">
    /// <item>With the previous install's manifest: the files it lists that the new build lacks.</item>
    /// <item>Without one (installs up to 0.2.0): only known .NET runtime files, directly next to the executable.</item>
    /// </list>
    /// Always kept: the skill folder, files a previous update set aside (*.old-*), anything under the profile, and
    /// any path that leaves <paramref name="binDir"/>. The caller only asks for a folder carrying the release marker.
    /// </summary>
    public static IReadOnlyList<string> StaleFiles(string binDir, IEnumerable<string> incoming, string profileHome, IReadOnlyCollection<string>? previousManifest)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var keep = new HashSet<string>(incoming.Select(Normalize), comparer) { ManifestFile };
        var bin = Path.GetFullPath(binDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var profile = Path.GetFullPath(profileHome).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var profileInsideBin = profile.StartsWith(bin, StringComparison.OrdinalIgnoreCase);

        IEnumerable<string> candidates = previousManifest is not null
            ? previousManifest.Select(Normalize)
            : Directory.EnumerateFiles(bin, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName).OfType<string>().Where(IsKnownRuntimeArtifact);

        var stale = new List<string>();
        foreach (var rel in candidates.Distinct(comparer))
        {
            if (keep.Contains(rel)) continue;
            if (rel.StartsWith("skill/", StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetFileName(rel).Contains(".old-", StringComparison.Ordinal)) continue;
            var full = Path.GetFullPath(Path.Combine(bin, rel));
            if (!full.StartsWith(bin, StringComparison.OrdinalIgnoreCase)) continue; // a manifest line like ../x
            if (profileInsideBin && full.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(full)) continue;
            stale.Add(rel);
        }
        return stale;

        static string Normalize(string p) => p.Replace('\\', '/');
    }

    private static void RemoveOrSetAside(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Move(path, $"{path}.old-{DateTime.UtcNow:yyyyMMddHHmmss}"); } catch { }
        }
    }

    /// <summary>
    /// Moves every file from <paramref name="from"/> into <paramref name="to"/>. Each file it replaces is renamed
    /// aside first (renaming works on a file in use, even on Windows), so if anything fails part way the swap is
    /// undone and the old build is left whole. Set-aside files are deleted now where possible, or on a later run.
    /// </summary>
    public static void Swap(string from, string to)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var done = new List<(string Target, string? Backup)>();
        try
        {
            foreach (var source in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string? backup = null;
                if (File.Exists(target))
                {
                    backup = $"{target}.old-{stamp}";
                    File.Move(target, backup, overwrite: true);
                }
                done.Add((target, backup));
                File.Move(source, target);
                if (!OperatingSystem.IsWindows() && Path.GetFileName(target) == "bspeak")
                    File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
        catch
        {
            for (var i = done.Count - 1; i >= 0; i--)
            {
                var (target, backup) = done[i];
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    if (backup is not null && File.Exists(backup)) File.Move(backup, target);
                }
                catch { /* best effort: keep restoring the rest */ }
            }
            throw;
        }
        foreach (var (_, backup) in done)
            if (backup is not null) try { File.Delete(backup); } catch { }
    }

    /// <summary>
    /// Deletes files a previous update renamed aside, where nothing holds them any more. Skipped while an update runs.
    /// Keeps the GPU backend a build up to 0.3 had first: after an update from one, these files are the only copy.
    /// </summary>
    public static void CleanUpOldFiles()
    {
        try
        {
            if (IsLocked()) return;
            new GpuBackend(Profile.ModelsDir, NullLogger.Instance).Adopt(AppContext.BaseDirectory);
            foreach (var old in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.old-*", SearchOption.AllDirectories))
                try { File.Delete(old); } catch { }
        }
        catch { }
    }

    /// <summary>Takes the update lock (update.lock in the profile), or returns null if another updater keeps it past <paramref name="wait"/>.</summary>
    public static FileStream? AcquireLock(TimeSpan wait)
    {
        Directory.CreateDirectory(Profile.Home);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try { return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(100); }
            catch (IOException) { return null; }
        }
    }

    /// <summary>True while an update is swapping files in.</summary>
    public static bool IsLocked()
    {
        if (!File.Exists(LockPath)) return false;
        try { using var probe = new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Waits, up to <paramref name="max"/>, while an update swaps files in, so a host is never started from a half-swapped folder.</summary>
    public static async Task WaitForUpdateAsync(TimeSpan max)
    {
        var deadline = DateTime.UtcNow + max;
        while (IsLocked() && DateTime.UtcNow < deadline) await Task.Delay(100);
    }

    /// <summary>Reads and clears the record of the last automatic update, so exactly one host run reports it.</summary>
    public static AutoUpdateRecord? TakeRecord()
    {
        try
        {
            if (!File.Exists(RecordPath)) return null;
            var record = Profile.FromJson<AutoUpdateRecord>(File.ReadAllText(RecordPath));
            File.Delete(RecordPath);
            return record;
        }
        catch { return null; }
    }

    public static void WriteRecord(AutoUpdateRecord record)
    {
        try
        {
            Directory.CreateDirectory(Profile.Home);
            File.WriteAllText(RecordPath, Profile.ToJson(record));
        }
        catch { }
    }

    /// <summary>Copies the skill shipped with this build into every folder it was installed to. Returns how many folders.</summary>
    public static int RefreshSkills(string shippedSkillDir)
    {
        var source = Path.Combine(shippedSkillDir, "b-speak");
        if (!Directory.Exists(source)) return 0;
        var dirs = InstallInfo.Load().SkillDirs;
        foreach (var dir in dirs)
            CopySkill(source, dir);
        return dirs.Count;
    }

    /// <summary>Copies the skill folder into <paramref name="skillsRoot"/>/b-speak and records it for updates.</summary>
    public static string InstallSkill(string skillsRoot)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "skill", "b-speak");
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"This build has no bundled skill ({source}).");
        var target = Path.Combine(skillsRoot, "b-speak");
        CopySkill(source, target);
        var info = InstallInfo.Load();
        if (!info.SkillDirs.Contains(target, StringComparer.OrdinalIgnoreCase)) info.SkillDirs.Add(target);
        info.Save();
        return target;
    }

    private static void CopySkill(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
