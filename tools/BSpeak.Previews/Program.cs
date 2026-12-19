using System.Globalization;
using System.Security;
using System.Text;
using BSpeak.Cli;
using BSpeak.Cli.Tui;
using BSpeak.Host;
using BSpeak.Cli.Ui;

// Renders the CLI's human-facing surfaces to SVG, on a dark and a light terminal background, so the look can be
// reviewed without a terminal. Each surface goes through the same ANSI writer the terminal gets, and the SVG is drawn
// from those escape codes. Everything is seeded and clocked, so a rerun draws the same pictures.
//   dotnet run --project tools/BSpeak.Previews -- docs/cli-previews
// A captured run (BSPEAK_TERMINAL=1 bspeak ... > out.txt 2>&1) can be drawn the same way, from its final screen:
//   dotnet run --project tools/BSpeak.Previews -- docs/cli-previews --capture out.txt update-e2e
var dir = args.Length > 0 ? args[0] : "docs/cli-previews";
Directory.CreateDirectory(dir);
if (args.Length > 3 && args[1] == "--capture")
{
    var screen = Capture.FinalScreen(File.ReadAllText(args[2]));
    foreach (var (bg, theme) in new[] { ("dark", Palette.Dark), ("light", Palette.Light) })
        File.WriteAllText(Path.Combine(dir, $"{args[3]}-{bg}.svg"), Svg.Render(screen, 80, theme));
    Console.WriteLine($"Wrote {args[3]} to {Path.GetFullPath(dir)}");
    return;
}

var color = new Caps(ColorDepth.TrueColor, Unicode: true, Live: true, Width: 80);
var ascii = color with { Unicode = false };
const int Seed = 20261215;
const string Version = "0.4.0";

var progress = new List<Line>
{
    Progress.Finished(color, "Silero VAD", "2 MB  0.4s", ok: true),
    Progress.Finished(color, "Smart Turn v3.2", "8 MB  1.1s", ok: true),
    Progress.Frame(color, "Downloading Kokoro fp32", null, 132L << 20, 310L << 20, frame: 9),
    new(),
    Progress.Finished(color, "Loading the speech engines", "2.3s", ok: true),
    Progress.Frame(color, "Speaking a test sentence", "kokoro", 0, null, frame: 4),
};

// The update, at four moments of bspeak update --demo, and update check.
var demo = UpdateCommand.DemoStatus;
var notes = UpdateCommand.DemoNotes;
List<Line> UpdateTop()
{
    var top = UpdateScreen.Header(color, "Updating b-speak", demo.Current, demo.Latest!, demo.Channel);
    top.Add(new Line());
    top.AddRange(UpdateScreen.Notes(color, notes, null));
    top.Add(new Line());
    var question = UpdateScreen.Question(color, ["Atlas", "Nova"]);
    question[^1].Add("y");
    top.AddRange(question);
    top.Add(new Line());
    return top;
}
Line Tick(string label, string note) => Progress.Finished(color, UpdateScreen.Pad(label), note, ok: true);
var downloaded = Tick("Downloaded", "112 MB  5.0s");
var verified = Tick("Checksum verified", "sha256 3f2a9c81d0b4");
var updating = UpdateTop();
updating.Add(Progress.Frame(color, "Downloading", null, 61L << 20, 112L << 20, frame: 7, perSecond: 21.4 * (1 << 20)));
var done = UpdateTop();
done.AddRange([downloaded, verified, Tick("Unpacked", "214 files"), Tick("Stopped the host", "Atlas and Nova were in the room"), Tick("Installed 0.5.0", "0.9s"),
    Tick("Skill refreshed", "1 folder"), Tick("Cleaned up old files", "3 files the new build no longer has"), new Line()]);
done.AddRange(UpdateScreen.Done(color, "0.5.0", ["Atlas", "Nova"]));
var failed = UpdateTop();
failed.AddRange([downloaded, Progress.Finished(color, UpdateScreen.Pad("Checksum did not match"), "", ok: false), new Line()]);
failed.AddRange(UpdateScreen.Failed(color, "The download did not match its checksum, so nothing was installed.", UpdateCommand.DemoChecksumError, demo.Current, demo.Current, hostStopped: false));
var upToDate = UpdateScreen.UpToDate(color, demo with { Available = false, Current = "0.2.1-alpha.0.12", Latest = "0.2.0",
    Note = "This build (0.2.1-alpha.0.12) is newer than the latest stable release (0.2.0). It stays until a stable release newer than it ships; b-speak never moves back to an older version." });
var source = UpdateScreen.SourceInstall(color, demo with { Current = "0.2.1-alpha.0.15", Latest = "0.2.0", Method = "source" }, "BlakeHastings/b-speak", @"C:\Users\you\.bspeak\config.json", windows: true);
var updatedWelcome = Welcome.Render(color, "0.5.0", Seed, new RoomSummary(true, Agents: ["Atlas", "Nova"]), new UpdateNews("0.4.0", UpdateNews.LinkFor("0.5.0", "BlakeHastings/b-speak")));

// The setup, at the moments bspeak setup --demo and the self-test reach.
var setupModels = SetupCommand.DemoModels.Select(m => (Name: SetupScreen.PlainName(m.Name), m.Bytes)).ToList();
List<Line> SetupTop(int downloaded)
{
    var top = SetupScreen.Header(color, play: false);
    top.Add(new Line());
    for (var i = 0; i < downloaded; i++)
        top.Add(SetupCommand.DemoModels[i].Present
            ? SetupScreen.Present(color, setupModels[i].Name, setupModels[i].Bytes)
            : SetupScreen.Downloaded(color, setupModels[i].Name, setupModels[i].Bytes, TimeSpan.FromSeconds(new[] { 0, 0, 3.8, 2.9, 21.6, 0.7 }[i])));
    return top;
}
List<Line> SelfTestSteps(bool heard) =>
[
    SetupScreen.SelfTestHeading(),
    Progress.Finished(color, SetupScreen.Loaded, "3.1s", ok: true),
    Progress.Finished(color, SetupScreen.Spoke, "5.8s", ok: true),
    heard ? Progress.Finished(color, SetupScreen.Heard, "1.2s", ok: true) : Progress.Finished(color, SetupScreen.HeardWrong, "1.3s", ok: false),
    new(),
];
var setupReady = SetupTop(6);
setupReady.AddRange([SetupScreen.Total(6, 6, 878L << 20), new Line()]);
setupReady.AddRange(SelfTestSteps(heard: true));
setupReady.AddRange([.. SetupScreen.Result(color, SetupCommand.DemoResult), new Line(), .. SetupScreen.Ready(color)]);
var setupDownloading = SetupTop(4);
setupDownloading.Add(Progress.Frame(color, setupModels[4].Name, null, 131L << 20, setupModels[4].Bytes, frame: 6, perSecond: 14.6 * (1 << 20), barWidth: 12));
var setupFailed = SetupTop(4);
setupFailed.AddRange([SetupScreen.DownloadFailed(color, setupModels[4].Name), new Line()]);
setupFailed.AddRange(SetupScreen.DownloadFailure(color, setupModels[4].Name, SetupCommand.DemoDownloadError));
var heardWrong = SetupCommand.DemoResult with { Ok = false, Heard = " Alice, please run the test and tell me what breaks." };
var selftestDone = SetupScreen.SelfTestHeader(color, play: true);
selftestDone.Add(new Line());
selftestDone.AddRange([.. SelfTestSteps(heard: true).Skip(1).SkipLast(1), Progress.Finished(color, SetupScreen.Played, "3.6s", ok: true), new Line()]);
selftestDone.AddRange([.. SetupScreen.Result(color, SetupCommand.DemoResult with { Played = true }), new Line(), .. SetupScreen.Ready(color)]);
var selftestFailed = SetupScreen.SelfTestHeader(color, play: false);
selftestFailed.Add(new Line());
selftestFailed.AddRange(SelfTestSteps(heard: false).Skip(1));
selftestFailed.AddRange([.. SetupScreen.Result(color, heardWrong), new Line(), .. SetupScreen.HeardFailure(color, heardWrong)]);

var surfaces = new (string Name, List<Line> Lines, int Columns)[]
{
    ("setup-ready", setupReady, 80),
    ("setup-downloading", setupDownloading, 80),
    ("setup-download-failed", setupFailed, 80),
    ("selftest-done", selftestDone, 80),
    ("selftest-failed", selftestFailed, 80),
    ("update-progress", updating, 80),
    ("update-done", done, 80),
    ("update-failed", failed, 80),
    ("update-check-available", UpdateScreen.Available(color, demo, notes), 80),
    ("update-check-up-to-date", upToDate, 80),
    ("update-source", source, 84),
    ("welcome-updated", updatedWelcome, 80),
    ("welcome", Welcome.Render(color, Version, Seed, new RoomSummary(true, Agents: ["Atlas", "Nova", "Orion"])), 80),
    ("help", Help.Root(color, Version, Seed), 80),
    ("help-speech", Help.Page(Help.Find("speech")!, color), 80),
    ("room-tui", Frame(38, 100, 30), 100),
    ("room-tui-interrupted", Frame(17.4, 100, 24), 100),
    ("room-tui-remote", Frame(61, 100, 24), 100),
    ("room-tui-narrow", Frame(36, 60, 24), 60),
    ("progress", progress, 80),
};

foreach (var (name, lines, columns) in surfaces)
    foreach (var (bg, theme) in new[] { ("dark", Palette.Dark), ("light", Palette.Light) })
        File.WriteAllText(Path.Combine(dir, $"{name}-{bg}.svg"), Svg.Render(lines.Select(l => Ansi.Render(l, color)), columns, theme));

// The ASCII fallback, as the classic Windows console shows it.
File.WriteAllText(Path.Combine(dir, "room-tui-ascii-dark.svg"), Svg.Render(Frame(38, 100, 30, Glyphs.Ascii).Select(l => Ansi.Render(l, ascii)), 100, Palette.Dark));
Console.WriteLine($"Wrote previews to {Path.GetFullPath(dir)}");

static List<Line> Frame(double at, int width, int height, Glyphs? glyphs = null) =>
    RoomDemo.At(at, TimeZoneInfo.Utc).Render(RoomDemo.Start.AddSeconds(at), width, height, glyphs ?? Glyphs.Unicode);

/// <summary>What a captured terminal run leaves on screen: each row keeps what follows its last carriage return.</summary>
static class Capture
{
    public static IEnumerable<string> FinalScreen(string stream) =>
        stream.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
            .Select(row => row.Split('\r')[^1].Replace("\x1b[K", ""));
}

sealed record Palette(string Background, string Foreground)
{
    public static readonly Palette Dark = new("#15191d", "#d5dbe1");
    public static readonly Palette Light = new("#fbfbf8", "#1f2328");
}

/// <summary>
/// Draws ANSI text as an SVG terminal: it reads the escape codes (24-bit color and bold), puts text in fixed cells,
/// and draws the level glyphs (the mark, meters and bars) as exact rectangles, so they look as they do in a
/// terminal whatever font the viewer has.
/// </summary>
static class Svg
{
    private const double Cell = 8.4, Row = 18, Pad = 14, FontSize = 14;

    public static string Render(IEnumerable<string> ansiLines, int columns, Palette palette)
    {
        var lines = ansiLines.ToList();
        var width = columns * Cell + 2 * Pad;
        var height = lines.Count * Row + 2 * Pad;
        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width:0}\" height=\"{height:0}\" viewBox=\"0 0 {width:0.#} {height:0.#}\">\n");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"100%\" height=\"100%\" rx=\"8\" fill=\"{palette.Background}\"/>\n");
        svg.Append(CultureInfo.InvariantCulture, $"<g font-family=\"Cascadia Mono, Consolas, Menlo, monospace\" font-size=\"{FontSize}\" xml:space=\"preserve\">\n");
        for (var r = 0; r < lines.Count; r++)
        {
            var top = Pad + r * Row;
            var col = 0;
            var runStart = 0;
            string? fg = null;
            var bold = false;
            var run = new StringBuilder();

            void Flush()
            {
                var text = run.ToString();
                var lead = text.Length - text.TrimStart().Length;
                var trimmed = text.Trim();
                // Spaces are left out and each run is pinned to its cells, so the font's own width cannot drift it.
                if (trimmed.Length > 0)
                    svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{Pad + (runStart + lead) * Cell:0.##}\" y=\"{top + Row * 0.75:0.##}\" textLength=\"{trimmed.Length * Cell:0.##}\" lengthAdjust=\"spacingAndGlyphs\" fill=\"{fg ?? palette.Foreground}\"{(bold ? " font-weight=\"700\"" : "")}>{SecurityElement.Escape(trimmed)}</text>\n");
                run.Clear();
                runStart = col;
            }

            var line = lines[r];
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '\x1b' && i + 1 < line.Length && line[i + 1] == '[')
                {
                    var end = line.IndexOf('m', i);
                    Flush();
                    var codes = line[(i + 2)..end].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                    for (var c = 0; c < codes.Length; c++)
                    {
                        if (codes[c] == 0) { fg = null; bold = false; }
                        else if (codes[c] == 1) bold = true;
                        else if (codes[c] == 38 && codes[c + 1] == 2) { fg = $"#{codes[c + 2]:x2}{codes[c + 3]:x2}{codes[c + 4]:x2}"; c += 4; }
                    }
                    i = end;
                    continue;
                }
                var ch = line[i];
                var level = ch is >= '▁' and <= '█' ? ch - '▀' : 0;
                if (level > 0)
                {
                    Flush();
                    var h = Row * level / 8.0;
                    svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{Pad + col * Cell:0.##}\" y=\"{top + Row - h:0.##}\" width=\"{Cell + 0.05:0.##}\" height=\"{h + 0.05:0.##}\" fill=\"{fg ?? palette.Foreground}\"/>\n");
                    col++;
                    runStart = col;
                    continue;
                }
                if (run.Length == 0) runStart = col;
                run.Append(ch);
                col++;
            }
            Flush();
        }
        svg.Append("</g>\n</svg>\n");
        return svg.ToString();
    }
}
