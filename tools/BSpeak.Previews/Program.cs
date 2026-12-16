using System.Globalization;
using System.Security;
using System.Text;
using BSpeak.Cli.Tui;
using BSpeak.Cli.Ui;

// Renders the CLI's human-facing surfaces to SVG, on a dark and a light terminal background, so the look can be
// reviewed without a terminal. Each surface goes through the same ANSI writer the terminal gets, and the SVG is drawn
// from those escape codes. Everything is seeded and clocked, so a rerun draws the same pictures.
//   dotnet run --project tools/BSpeak.Previews -- docs/cli-previews
var dir = args.Length > 0 ? args[0] : "docs/cli-previews";
Directory.CreateDirectory(dir);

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

var surfaces = new (string Name, List<Line> Lines, int Columns)[]
{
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
