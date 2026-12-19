using BSpeak.Host;

namespace BSpeak.Cli.Ui;

/// <summary>
/// What <c>bspeak update</c> and <c>bspeak update check</c> show a person at a terminal: the versions and the channel,
/// what changed, the question when agents are in the room, and how it ended. Pure, so tests and previews can draw
/// every screen. The steps in between are <see cref="Progress"/> lines. Agents never see any of this: piped, or with
/// --json, both commands print the JSON they always did.
/// </summary>
public static class UpdateScreen
{
    /// <summary>How many changelog entries to show before "and N more".</summary>
    public const int MaxNotes = 5;

    /// <summary>Step labels are padded to this, so the notes after them line up.</summary>
    public const int LabelWidth = 20;

    private static int WidthOf(Caps caps) => Math.Min(Help.MaxWidth, caps.Width);

    /// <summary>A prerelease version: an edge or nightly build.</summary>
    public static bool IsPreview(string version) => version.Contains('-');

    public static string Pad(string label) => label.PadRight(LabelWidth);

    /// <summary>"Updating b-speak 0.4.0 → 0.5.0", then the channel on its own line.</summary>
    public static List<Line> Header(Caps caps, string title, string from, string to, string channel)
    {
        var g = caps.Glyphs;
        return
        [
            new Line(new Seg(title, Theme.Heading), new Seg("  "), new Seg(from, Theme.Muted), new Seg($" {g.Arrow} ", Theme.Muted), new Seg(to, Theme.Accent.Strong)),
            new Line(new Seg(ChannelText(channel, to), Theme.Muted)),
        ];
    }

    public static string ChannelText(string channel, string version) => UpdateChannel.Normalize(channel) switch
    {
        UpdateChannel.Edge => IsPreview(version) ? "edge channel: a preview build of the latest merge to main" : "edge channel: this is a stable release",
        UpdateChannel.Nightly => IsPreview(version) ? "nightly channel: a preview build, made nightly from main" : "nightly channel: this is a stable release",
        _ => "stable channel",
    };

    /// <summary>
    /// What changed: the top few entries under their changelog headings, "and N more", and the link. With no entries
    /// (the notes could not be fetched, or there are none to group) just the link.
    /// </summary>
    public static List<Line> Notes(Caps caps, ReleaseNotes? notes, string? fallbackLink)
    {
        var g = caps.Glyphs;
        var width = WidthOf(caps);
        var link = notes?.Link ?? fallbackLink;
        var rows = new List<Line>();
        if (notes is null || notes.Count == 0)
        {
            if (link is not null) rows.Add(new Line(new Seg("What changed  ", Theme.Heading), new Seg(link, Theme.Accent)));
            return rows;
        }

        rows.Add(new Line(new Seg("What changed", Theme.Heading)));
        var (shown, more) = notes.Top(MaxNotes);
        foreach (var group in shown)
        {
            rows.Add(new Line(new Seg($"  {group.Title}", Theme.Text)));
            foreach (var item in group.Items)
            {
                var lines = Wrap.Lines(item, width - 6);
                rows.Add(new Line(new Seg($"    {g.Bullet} ", Theme.Muted), new Seg(lines[0])));
                foreach (var rest in lines.Skip(1)) rows.Add(new Line(new Seg("      "), new Seg(rest)));
            }
        }
        if (more > 0) rows.Add(new Line(new Seg($"  and {more} more", Theme.Muted)));
        if (link is not null) rows.Add(new Line(new Seg("  All of it: ", Theme.Muted), new Seg(link, Theme.Accent)));
        return rows;
    }

    /// <summary>"Atlas", "Atlas and Nova", "Atlas, Nova and Orion", each in its agent color.</summary>
    public static Line Names(IReadOnlyList<string> names)
    {
        var line = new Line();
        for (var i = 0; i < names.Count; i++)
        {
            line.Add(names[i], Theme.Agent(i));
            if (i < names.Count - 2) line.Add(", ");
            else if (i == names.Count - 2) line.Add(" and ");
        }
        return line;
    }

    public static string NamesText(IReadOnlyList<string> names) => Names(names).Plain;

    /// <summary>The question before the host stops with agents in the room. The answer is typed after the last line.</summary>
    public static List<Line> Question(Caps caps, IReadOnlyList<string> agents)
    {
        var g = caps.Glyphs;
        var they = agents.Count == 1 ? "it drops" : "they drop";
        return
        [
            new Line(new Seg($"{g.Warn} ", Theme.Warn)).Add(Names(agents)).Add(agents.Count == 1 ? " is in the room." : " are in the room."),
            new Line(new Seg($"  Updating stops the host, so {they} out until {(agents.Count == 1 ? "its" : "their")} next command.", Theme.Muted)),
            new Line(new Seg("  Update now? ", Theme.Text), new Seg("[y/N] ", Theme.Muted)),
        ];
    }

    public static List<Line> Declined(Caps caps, string current) =>
    [
        new Line(new Seg($"{caps.Glyphs.Off} ", Theme.Muted), new Seg($"Not updated. b-speak is still {current}, and the room carries on.")),
        new Line(new Seg("  Run ", Theme.Muted), new Seg("bspeak update", Theme.Command), new Seg(" again when the room is free.", Theme.Muted)),
    ];

    /// <summary>How the update ended well.</summary>
    /// <param name="dropped">The agents who were in the room when the host stopped, or null when it was not running.</param>
    /// <param name="alreadyInstalled">Another update installed it first.</param>
    public static List<Line> Done(Caps caps, string version, IReadOnlyList<string>? dropped, bool alreadyInstalled = false)
    {
        var g = caps.Glyphs;
        var rows = new List<Line>
        {
            new(new Seg($"{g.Ok} ", Theme.Ok), new Seg(alreadyInstalled ? $"b-speak {version} was already installed" : $"b-speak {version} is installed.", Theme.Bold),
                new Seg(alreadyInstalled ? ": another update got there first." : "", Theme.Bold)),
        };
        if (dropped is { Count: > 0 })
        {
            rows.Add(new Line(new Seg("  ")).Add(Names(dropped)).Add(dropped.Count == 1 ? " joins again on its next command," : " join again on their next command,", Theme.Text));
            rows.Add(new Line(new Seg("  and the host starts by itself when they do.", Theme.Text)));
        }
        else rows.Add(new Line(new Seg("  The host starts by itself the next time an agent needs it.", Theme.Text)));
        return rows;
    }

    /// <summary>How the update failed, in one sentence; whether b-speak is unchanged; what to do next.</summary>
    /// <param name="headline">What failed, in one sentence.</param>
    /// <param name="detail">The error itself, shown muted.</param>
    /// <param name="installed">The version installed now, read after the failure.</param>
    public static List<Line> Failed(Caps caps, string headline, string? detail, string from, string? installed, bool hostStopped)
    {
        var g = caps.Glyphs;
        var width = WidthOf(caps);
        var rows = new List<Line> { new(new Seg($"{g.Fail} ", Theme.Fail), new Seg(headline, Theme.Bold)) };
        if (!string.IsNullOrWhiteSpace(detail))
            foreach (var line in Wrap.Lines(detail, width - 2)) rows.Add(new Line(new Seg($"  {line}", Theme.Muted)));
        if (installed is null || installed == from)
            rows.Add(new Line(new Seg("  b-speak is unchanged and still works on ", Theme.Text), new Seg(from, Theme.Bold), new Seg(".", Theme.Text)));
        else
            rows.Add(new Line(new Seg($"  b-speak {installed} is installed, but the update did not finish cleanly.", Theme.Warn)));
        if (hostStopped) rows.Add(new Line(new Seg("  The host stopped; it starts by itself the next time an agent needs it.", Theme.Text)));
        rows.Add(new Line(new Seg("  Try again with ", Theme.Text), new Seg("bspeak update", Theme.Command), new Seg(". If it keeps failing, rerunning the", Theme.Text)));
        rows.Add(new Line(new Seg("  install line from INSTALL.md also updates b-speak.", Theme.Text)));
        return rows;
    }

    /// <summary>Nothing newer: the version and channel, and the note when there is one (an edge build on stable).</summary>
    public static List<Line> UpToDate(Caps caps, UpdateStatus status)
    {
        var g = caps.Glyphs;
        var rows = new List<Line>();
        if (status.Latest is null)
        {
            rows.Add(new Line(new Seg($"{g.Warn} ", Theme.Warn), new Seg("Could not reach GitHub to check for a newer release.", Theme.Bold)));
            rows.Add(new Line(new Seg($"  b-speak is {status.Current} on the {UpdateChannel.Normalize(status.Channel)} channel. Try again later.", Theme.Text)));
            return rows;
        }
        rows.Add(new Line(new Seg($"{g.Ok} ", Theme.Ok), new Seg("b-speak is up to date: ", Theme.Bold), new Seg(status.Current, Theme.Accent.Strong),
            new Seg($" on the {UpdateChannel.Normalize(status.Channel)} channel.", Theme.Bold)));
        if (status.Note is { } note)
            foreach (var line in Wrap.Lines(note, WidthOf(caps) - 2)) rows.Add(new Line(new Seg($"  {line}", Theme.Muted)));
        return rows;
    }

    /// <summary><c>bspeak update check</c> with a newer release out: versions, channel, what changed, how to install.</summary>
    public static List<Line> Available(Caps caps, UpdateStatus status, ReleaseNotes? notes)
    {
        var rows = Header(caps, "Update available", status.Current, status.Latest!, status.Channel);
        rows.Add(new Line());
        var what = Notes(caps, notes, status.ReleaseUrl);
        if (what.Count > 0)
        {
            rows.AddRange(what);
            rows.Add(new Line());
        }
        if (status.Method == "source")
        {
            rows.Add(new Line(new Seg("This copy was built from source. ", Theme.Text), new Seg("bspeak update", Theme.Command), new Seg(" explains how to update it.", Theme.Text)));
        }
        else
        {
            rows.Add(new Line(new Seg("Install it with ", Theme.Text), new Seg("bspeak update", Theme.Command), new Seg(".", Theme.Text)));
            if (status.Auto) rows.Add(new Line(new Seg("Or leave it: b-speak installs it by itself the next time nobody is using it.", Theme.Muted)));
        }
        return rows;
    }

    /// <summary>A source install: what that is, how to update it, and how to switch to a release install that updates itself.</summary>
    public static List<Line> SourceInstall(Caps caps, UpdateStatus status, string repo, string configPath, bool windows)
    {
        var g = caps.Glyphs;
        var install = windows
            ? $"irm https://raw.githubusercontent.com/{repo}/main/install.ps1 | iex"
            : $"curl -fsSL https://raw.githubusercontent.com/{repo}/main/install.sh | sh";
        var latest = status.Latest is { } l
            ? $"The latest {UpdateChannel.Normalize(status.Channel)} release is {l}."
            : "";
        var rows = new List<Line>
        {
            new(new Seg($"{g.Warn} ", Theme.Warn), new Seg("This copy of b-speak was built from source, so it does not update itself.", Theme.Bold)),
            new(new Seg($"  It is {status.Current}. {latest}".TrimEnd(), Theme.Muted)),
            new(),
            new(new Seg("To update it", Theme.Heading), new Seg(", in your clone of b-speak:", Theme.Text)),
            new(new Seg("  "), new Seg("git pull", Theme.Command)),
            new(new Seg("  "), new Seg("bash scripts/install-from-source.sh", Theme.Command)),
            new(),
            new(new Seg("To switch to a release install", Theme.Heading), new Seg(" that keeps itself up to date:", Theme.Text)),
            // The Windows line is 82 columns. It stays whole, unindented, so it copies as one command.
            new(new Seg(windows ? "" : "  "), new Seg(install, Theme.Command)),
            new(new Seg("  Then choose a channel in ", Theme.Text), new Seg(configPath, Theme.Accent), new Seg(":", Theme.Text)),
            new(new Seg("  "), new Seg("\"updates\": { \"channel\": \"stable\" } ", Theme.Option), new Seg("  tagged releases, the default", Theme.Muted)),
            new(new Seg("  "), new Seg("\"updates\": { \"channel\": \"edge\" }   ", Theme.Option), new Seg("  a build of every merge to main", Theme.Muted)),
            new(new Seg("  "), new Seg("\"updates\": { \"channel\": \"nightly\" }", Theme.Option), new Seg("  a build of main, once a night", Theme.Muted)),
        };
        return rows;
    }
}
