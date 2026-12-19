namespace BSpeak.Cli.Ui;

/// <summary>
/// The pieces every command screen is built from, so they look like one product: a headline with its glyph, a card
/// of labelled rows, a table, and a muted hint that can name a command. Everything fits in 80 columns, or the
/// terminal's width when it is narrower. See docs/cli-style.md.
/// </summary>
public static class Layout
{
    /// <summary>Rows under a headline are indented by this much.</summary>
    public const string Indent = "  ";

    public static int WidthOf(Caps caps) => Math.Min(Help.MaxWidth, caps.Width);

    /// <summary>A bold headline after a glyph: ✓ done, ✗ failed, ! attention, ● on, ○ off.</summary>
    public static Line Headline(string glyph, Style glyphStyle, string text) =>
        new(new Seg($"{glyph} ", glyphStyle), new Seg(text, Theme.Bold));

    public static Line Done(Caps caps, string text) => Headline(caps.Glyphs.Ok, Theme.Ok, text);
    public static Line Warn(Caps caps, string text) => Headline(caps.Glyphs.Warn, Theme.Warn, text);
    public static Line Off(Caps caps, string text) => Headline(caps.Glyphs.Off, Theme.Muted, text);

    /// <summary>A failure: the message in one bold line (wrapped when long), with the glyph in red.</summary>
    public static List<Line> Failed(Caps caps, string message)
    {
        var lines = Wrap.Lines(message, WidthOf(caps) - 2);
        var rows = new List<Line> { Headline(caps.Glyphs.Fail, Theme.Fail, lines[0]) };
        rows.AddRange(lines.Skip(1).Select(l => new Line(new Seg(Indent), new Seg(l, Theme.Bold))));
        return rows;
    }

    /// <summary>
    /// Muted text, wrapped, where anything in backticks is a command shown in teal: <c>"Start it with `bspeak host post`."</c>
    /// A command is never split across lines.
    /// </summary>
    public static List<Line> Hint(Caps caps, string text, string indent = Indent, Style? style = null)
    {
        style ??= Theme.Muted;
        var width = WidthOf(caps) - indent.Length;
        var rows = new List<Line>();
        var line = new Line(new Seg(indent));
        var used = 0;
        var parts = text.Split('`');
        // Words outside backticks wrap one by one; a command inside them is one unit.
        var units = new List<(string Text, bool Command)>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 1) { units.Add((parts[i], true)); continue; }
            var words = parts[i].Split(' ');
            for (var w = 0; w < words.Length; w++)
            {
                // Keep track of where the spaces were, so "run `x`." glues the full stop to the command.
                var word = words[w];
                if (w > 0) units.Add((" ", false));
                if (word.Length > 0) units.Add((word, false));
            }
        }
        foreach (var (unit, command) in units)
        {
            if (unit == " ")
            {
                if (used > 0) { line.Add(" ", style); used++; }
                continue;
            }
            if (used > 0 && used + unit.Length > width)
            {
                rows.Add(Trim(line));
                line = new Line(new Seg(indent));
                used = 0;
            }
            line.Add(unit, command ? Theme.Command : style);
            used += unit.Length;
        }
        rows.Add(Trim(line));
        return rows;

        static Line Trim(Line l)
        {
            while (l.Segs.Count > 1 && l.Segs[^1].Text == " ") l.Segs.RemoveAt(l.Segs.Count - 1);
            return l;
        }
    }

    /// <summary>"Atlas, Nova and Orion", each in their agent color, in the order given.</summary>
    public static Line Names(IReadOnlyList<string> names) => UpdateScreen.Names(names);

    /// <summary>How long, in the largest unit that fits: 40 seconds, 3 minutes, 2 hours, 5 days.</summary>
    public static string Duration(TimeSpan span)
    {
        static string Of(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")}";
        if (span < TimeSpan.FromMinutes(1)) return Of(Math.Max(0, (int)span.TotalSeconds), "second");
        if (span < TimeSpan.FromHours(1)) return Of((int)span.TotalMinutes, "minute");
        if (span < TimeSpan.FromDays(1)) return Of((int)span.TotalHours, "hour");
        return Of((int)span.TotalDays, "day");
    }
}

/// <summary>
/// Labelled rows under a headline: <c>  Audio      on</c>. Labels are padded so the values line up; a value that is
/// text wraps under itself, and a styled value is cut to fit.
/// </summary>
public sealed class Card(Caps caps, int labelWidth = 13)
{
    private readonly List<Line> _rows = [];
    private int Width => Layout.WidthOf(caps);
    private string Gutter => new(' ', Layout.Indent.Length + labelWidth);

    public List<Line> Lines => _rows;

    /// <summary>A row whose value is plain text in one style, wrapped under itself.</summary>
    public Card Row(string label, string text, Style? style = null)
    {
        var wrapped = Wrap.Lines(text, Width - Gutter.Length);
        _rows.Add(Label(label).Add(wrapped[0], style));
        foreach (var rest in wrapped.Skip(1)) _rows.Add(new Line(new Seg(Gutter), new Seg(rest, style)));
        return this;
    }

    /// <summary>A row whose value stays whole on one line however long, such as a path someone may copy.</summary>
    public Card Whole(string label, string text, Style? style = null)
    {
        _rows.Add(Label(label).Add(text, style));
        return this;
    }

    /// <summary>A row whose value is already styled. It is cut with an ellipsis if it does not fit.</summary>
    public Card Row(string label, Line value)
    {
        _rows.Add(Label(label).Add(value).Fit(Width, caps.Glyphs));
        return this;
    }

    /// <summary>A line under the last value, lined up with it.</summary>
    public Card More(Line value)
    {
        _rows.Add(new Line(new Seg(Gutter)).Add(value).Fit(Width, caps.Glyphs));
        return this;
    }

    /// <summary>Muted text under the last value, lined up with it; backticks mark a command.</summary>
    public Card Note(string text)
    {
        _rows.AddRange(Layout.Hint(caps, text, Gutter));
        return this;
    }

    /// <summary>Any lines at all, such as a warning that belongs with the card.</summary>
    public Card Add(IEnumerable<Line> lines)
    {
        _rows.AddRange(lines);
        return this;
    }

    private Line Label(string label) => new(new Seg(Layout.Indent), new Seg(label.PadRight(labelWidth), Theme.Muted));
}

/// <summary>
/// A simple table: a muted header row and columns two spaces apart. When it is too wide, the column marked
/// flexible gives up space and its cells are cut with an ellipsis.
/// </summary>
public static class Table
{
    /// <param name="headers">Column titles. An empty title leaves the header cell blank.</param>
    /// <param name="rows">Each row's cells, styled.</param>
    /// <param name="flex">The column that shrinks to fit, usually a name.</param>
    /// <param name="right">Columns aligned to the right, such as numbers.</param>
    public static List<Line> Render(Caps caps, string[] headers, IReadOnlyList<Line[]> rows, int flex, ISet<int>? right = null, bool header = true)
    {
        var width = Layout.WidthOf(caps);
        var cols = headers.Length;
        var widths = new int[cols];
        for (var c = 0; c < cols; c++)
            widths[c] = Math.Max(header ? headers[c].Length : 0, rows.Count == 0 ? 0 : rows.Max(r => r[c].Width));
        var total = Layout.Indent.Length + widths.Sum() + 2 * (cols - 1);
        if (total > width) widths[flex] = Math.Max(8, widths[flex] - (total - width));

        var lines = new List<Line>();
        if (header)
        {
            var head = new Line(new Seg(Layout.Indent));
            for (var c = 0; c < cols; c++)
                head.Add(Cell(new Line(new Seg(headers[c], Theme.Muted)), c));
            lines.Add(head);
        }
        foreach (var row in rows)
        {
            var line = new Line(new Seg(Layout.Indent));
            for (var c = 0; c < cols; c++) line.Add(Cell(row[c], c));
            lines.Add(line);
        }
        return lines;

        Line Cell(Line value, int c)
        {
            var fitted = value.Fit(widths[c], caps.Glyphs);
            var pad = new string(' ', Math.Max(0, widths[c] - fitted.Width));
            var cell = right?.Contains(c) == true ? new Line(new Seg(pad)).Add(fitted) : new Line().Add(fitted).Add(pad);
            return c < cols - 1 ? cell.Add("  ") : cell;
        }
    }
}
