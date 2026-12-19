using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using BSpeak.Host;

namespace BSpeak.Cli;

/// <summary>A group of changes, as the changelog groups them: "Features", "Bug Fixes".</summary>
public sealed record NoteGroup(string Title, List<string> Items);

/// <summary>What changed in a release, grouped, with the link to read it all.</summary>
public sealed record ReleaseNotes(IReadOnlyList<NoteGroup> Groups, string? Link)
{
    public int Count => Groups.Sum(g => g.Items.Count);

    /// <summary>The first <paramref name="max"/> entries in changelog order, and how many were left out.</summary>
    public (IReadOnlyList<NoteGroup> Shown, int More) Top(int max)
    {
        var shown = new List<NoteGroup>();
        var left = max;
        foreach (var group in Groups)
        {
            if (left <= 0) break;
            var items = group.Items.Take(left).ToList();
            if (items.Count == 0) continue;
            shown.Add(new NoteGroup(group.Title, items));
            left -= items.Count;
        }
        return (shown, Count - shown.Sum(g => g.Items.Count));
    }

    // The sections release-please writes for this repo, in its order. Other commit types (docs, chore, ...) are hidden.
    private static readonly (string Type, string Title)[] Sections =
    [
        ("feat", "Features"),
        ("fix", "Bug Fixes"),
        ("perf", "Performance Improvements"),
        ("revert", "Reverts"),
    ];

    /// <summary>
    /// Reads the body release-please writes on a GitHub release: <c>### Features</c> headings over <c>* **scope:** text
    /// ([#17](...)) ([7d9409e](...))</c> items. Entries come out as "scope: text (#17)".
    /// </summary>
    public static List<NoteGroup> ParseBody(string? markdown)
    {
        var groups = new List<NoteGroup>();
        NoteGroup? current = null;
        foreach (var raw in (markdown ?? "").ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("### "))
            {
                var title = line[4..].Trim().TrimStart('⚠').Trim();
                current = groups.FirstOrDefault(g => g.Title == title);
                if (current is null) groups.Add(current = new NoteGroup(title, []));
            }
            else if (line.StartsWith("## ") || line.StartsWith("# ")) current = null;
            else if (current is not null && (line.StartsWith("* ") || line.StartsWith("- ")))
                current.Items.Add(CleanItem(line[2..]));
            else if (current is not null && current.Items.Count > 0 && line.StartsWith("  ") && line.Trim().Length > 0)
                current.Items[^1] = $"{current.Items[^1]} {CleanItem(line.Trim())}";
        }
        groups.RemoveAll(g => g.Items.Count == 0);
        return groups;
    }

    /// <summary>
    /// Groups commit titles (Conventional Commits, newest first) the way release-please would for a changelog: what
    /// an edge or nightly build has that the running one lacks, when there is no release body to read.
    /// </summary>
    public static List<NoteGroup> FromCommits(IEnumerable<string> titles)
    {
        var byType = Sections.ToDictionary(s => s.Type, _ => new List<string>());
        foreach (var title in titles)
        {
            var m = CommitTitle.Match(title.Trim());
            if (!m.Success || !byType.TryGetValue(m.Groups["type"].Value.ToLowerInvariant(), out var items)) continue;
            var scope = m.Groups["scope"].Success ? $"{m.Groups["scope"].Value}: " : "";
            items.Add(scope + m.Groups["text"].Value.Trim());
        }
        return Sections.Where(s => byType[s.Type].Count > 0).Select(s => new NoteGroup(s.Title, byType[s.Type])).ToList();
    }

    private static readonly Regex CommitTitle = new(@"^(?<type>[A-Za-z]+)(?:\((?<scope>[^)]+)\))?!?: (?<text>.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex ShaLink = new(@"\s*\(\[[0-9a-f]{7,40}\]\([^)]*\)\)", RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownLink = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant);
    private static readonly Regex Bold = new(@"\*\*([^*]+)\*\*", RegexOptions.CultureInvariant);

    private static string CleanItem(string text)
    {
        text = ShaLink.Replace(text, "");
        text = MarkdownLink.Replace(text, "$1");
        text = Bold.Replace(text, "$1");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    // ---- fetching, cached in the profile so update check followed by update asks GitHub once ----

    internal sealed record Cached(string Key, string? Link, List<NoteGroup> Groups);

    private static string CachePath => Path.Combine(Profile.Home, "release-notes.json");

    /// <summary>
    /// The notes for the release <paramref name="status"/> offers: the release body for a tagged release, or for an
    /// edge or nightly build the commits between this build and it. Null when they cannot be had (offline, rate
    /// limited); the caller then shows the link alone. Never throws.
    /// </summary>
    public static async Task<ReleaseNotes?> FetchAsync(UpdateOptions options, UpdateStatus status, CancellationToken ct = default)
    {
        if (status.Latest is not { } latest) return null;
        var fromSha = RunningSha();
        var key = $"{options.Repo}|{latest}|{fromSha}";
        if (ReadCache() is { } cached && cached.Key == key) return new ReleaseNotes(cached.Groups, cached.Link);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("b-speak-updater");
            var api = $"{options.Api.TrimEnd('/')}/repos/{options.Repo}";
            ReleaseNotes notes;
            if (!latest.Contains('-'))
            {
                using var release = JsonDocument.Parse(await http.GetStringAsync($"{api}/releases/tags/v{latest}", ct));
                notes = new ReleaseNotes(ParseBody(Str(release.RootElement, "body")), Str(release.RootElement, "html_url") ?? status.ReleaseUrl);
            }
            else
            {
                var tag = UpdateChannel.RollingTag(status.Channel) ?? UpdateChannel.EdgeTag;
                var rolling = Updates.ParseRelease(await http.GetStringAsync($"{api}/releases/tags/{tag}", ct));
                if (rolling.Version != latest || rolling.Target is not { Length: > 0 } toSha || fromSha is null)
                    return new ReleaseNotes([], status.ReleaseUrl);
                using var compare = JsonDocument.Parse(await http.GetStringAsync($"{api}/compare/{fromSha}...{toSha}", ct));
                var titles = compare.RootElement.GetProperty("commits").EnumerateArray()
                    .Select(c => (c.GetProperty("commit").GetProperty("message").GetString() ?? "").Split('\n')[0])
                    .Reverse();
                notes = new ReleaseNotes(FromCommits(titles), Str(compare.RootElement, "html_url") ?? status.ReleaseUrl);
            }
            WriteCache(new Cached(key, notes.Link, [.. notes.Groups]));
            return notes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The commit this build was made from (the SDK puts it after a + in the informational version), when it is the build installed.</summary>
    private static string? RunningSha()
    {
        var info = typeof(ReleaseNotes).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = info.IndexOf('+');
        if (plus < 0) return null;
        var sha = info[(plus + 1)..];
        if (!Regex.IsMatch(sha, "^[0-9a-f]{7,40}$")) return null;
        // An install the running process is not (an update swapped it in under us) has some other commit.
        return Updates.InstalledVersion(AppContext.BaseDirectory) is { } installed && installed != Updates.CurrentVersion ? null : sha;
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Cached? ReadCache()
    {
        try { return File.Exists(CachePath) ? JsonSerializer.Deserialize(File.ReadAllText(CachePath), Json.Options.Info<Cached>()) : null; }
        catch { return null; }
    }

    private static void WriteCache(Cached cached)
    {
        try
        {
            Directory.CreateDirectory(Profile.Home);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(cached, Json.Options.Info<Cached>()));
        }
        catch { }
    }
}
