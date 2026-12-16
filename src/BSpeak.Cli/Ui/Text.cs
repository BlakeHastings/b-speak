using System.Runtime.InteropServices;
using System.Text;

namespace BSpeak.Cli.Ui;

/// <summary>A run of text in one style, or the terminal's own.</summary>
public readonly record struct Seg(string Text, Style? Style = null);

/// <summary>One row of output, made of styled runs. Every human-facing surface renders to these.</summary>
public sealed class Line(params Seg[] segs)
{
    public List<Seg> Segs { get; } = [.. segs];
    public string Plain => string.Concat(Segs.Select(s => s.Text));
    public int Width => Segs.Sum(s => s.Text.Length);

    public Line Add(string text, Style? style = null)
    {
        Segs.Add(new Seg(text, style));
        return this;
    }

    public Line Add(Line other)
    {
        Segs.AddRange(other.Segs);
        return this;
    }

    /// <summary>Pads with spaces to <paramref name="width"/> columns.</summary>
    public Line PadTo(int width) => Width < width ? Add(new string(' ', width - Width)) : this;

    /// <summary>A copy cut to <paramref name="width"/> columns, ending in an ellipsis when something was cut.</summary>
    public Line Fit(int width, Glyphs glyphs)
    {
        if (Width <= width) return this;
        var cut = new Line();
        var left = Math.Max(0, width - glyphs.Ellipsis.Length);
        foreach (var seg in Segs)
        {
            if (left <= 0) break;
            var text = seg.Text.Length > left ? seg.Text[..left] : seg.Text;
            cut.Add(text, seg.Style);
            left -= text.Length;
        }
        return cut.Add(glyphs.Ellipsis, Theme.Muted);
    }
}

/// <summary>Turns styled lines into text for one output stream: with escape codes when it can show color, plain otherwise.</summary>
public static class Ansi
{
    public const string Reset = "\x1b[0m";

    public static string Sgr(Style style, ColorDepth depth)
    {
        if (depth == ColorDepth.None) return "";
        var codes = new List<string>();
        if (style.Bold) codes.Add("1");
        if (style.Fg is { } c)
            codes.Add(depth switch
            {
                ColorDepth.TrueColor => $"38;2;{c.R};{c.G};{c.B}",
                ColorDepth.Ansi256 => $"38;5;{To256(c)}",
                _ => style.Ansi16.ToString(),
            });
        else if (style.Ansi16 != 0) codes.Add(style.Ansi16.ToString());
        return codes.Count == 0 ? "" : $"\x1b[{string.Join(';', codes)}m";
    }

    /// <summary>The nearest color in the xterm 256-color cube or gray ramp.</summary>
    public static int To256(Rgb c)
    {
        static int Level(byte v) => v < 48 ? 0 : v < 115 ? 1 : (v - 35) / 40;
        int r = Level(c.R), g = Level(c.G), b = Level(c.B);
        int[] steps = [0, 95, 135, 175, 215, 255];
        var cube = 16 + 36 * r + 6 * g + b;
        var cubeDist = Dist(c, steps[r], steps[g], steps[b]);
        var grayLevel = Math.Clamp((int)Math.Round(((c.R + c.G + c.B) / 3.0 - 8) / 10), 0, 23);
        var grayValue = 8 + grayLevel * 10;
        return Dist(c, grayValue, grayValue, grayValue) < cubeDist ? 232 + grayLevel : cube;

        static int Dist(Rgb c, int r, int g, int b) => (c.R - r) * (c.R - r) + (c.G - g) * (c.G - g) + (c.B - b) * (c.B - b);
    }

    /// <summary>One line as text, cut to <paramref name="width"/> columns when given.</summary>
    public static string Render(Line line, Caps caps, int? width = null)
    {
        var sb = new StringBuilder();
        var left = width ?? int.MaxValue;
        foreach (var seg in line.Segs)
        {
            if (left <= 0) break;
            var text = seg.Text.Length > left ? seg.Text[..left] : seg.Text;
            left -= text.Length;
            var sgr = seg.Style is { } s ? Sgr(s, caps.Depth) : "";
            if (sgr.Length == 0) sb.Append(text);
            else sb.Append(sgr).Append(text).Append(Reset);
        }
        return sb.ToString();
    }

    public static string Render(IEnumerable<Line> lines, Caps caps) =>
        string.Join(Environment.NewLine, lines.Select(l => Render(l, caps).TrimEnd()));
}

/// <summary>Word wrapping that keeps bracketed groups like <c>[--as &lt;name&gt;]</c> and quoted text together.</summary>
public static class Wrap
{
    /// <summary>Splits on spaces outside brackets, angle brackets and quotes.</summary>
    public static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        int depth = 0;
        var quoted = false;
        foreach (var ch in text)
        {
            if (ch == '"') quoted = !quoted;
            else if (!quoted && ch is '[' or '<') depth++;
            else if (!quoted && ch is ']' or '>') depth = Math.Max(0, depth - 1);
            if (ch == ' ' && depth == 0 && !quoted)
            {
                if (sb.Length > 0) tokens.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(ch);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    /// <summary>Wraps plain text to <paramref name="width"/> columns. A word longer than the width is cut.</summary>
    public static List<string> Lines(string text, int width)
    {
        width = Math.Max(8, width);
        var lines = new List<string>();
        var current = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var w = word;
            while (w.Length > width)
            {
                if (current.Length > 0) { lines.Add(current.ToString()); current.Clear(); }
                lines.Add(w[..width]);
                w = w[width..];
            }
            if (current.Length > 0 && current.Length + 1 + w.Length > width) { lines.Add(current.ToString()); current.Clear(); }
            if (current.Length > 0) current.Append(' ');
            current.Append(w);
        }
        if (current.Length > 0 || lines.Count == 0) lines.Add(current.ToString());
        return lines;
    }
}

/// <summary>The real terminal: what stdout and stderr can show, decided once per run.</summary>
public static class Term
{
    private static Caps? _out, _err;
    private static bool? _vt;

    public static Caps Out => _out ??= Detect(!Console.IsOutputRedirected || Forced);
    public static Caps Err => _err ??= Detect(!Console.IsErrorRedirected || Forced);

    /// <summary>
    /// <c>BSPEAK_TERMINAL=1</c> treats stdout and stderr as a terminal even when they are captured, so tests and
    /// recordings can see exactly what a person would. Nothing else sets it.
    /// </summary>
    public static bool Forced => Environment.GetEnvironmentVariable("BSPEAK_TERMINAL") == "1";

    /// <summary>For tests and previews: replaces what was detected.</summary>
    public static void Override(Caps? stdout, Caps? stderr)
    {
        _out = stdout;
        _err = stderr;
    }

    /// <summary>The terminal's width in columns, or 80 when there is no terminal to ask.</summary>
    public static int WindowWidth
    {
        get
        {
            try { return Console.WindowWidth is > 0 and var w ? w : 80; }
            catch (IOException) { return 80; }
            catch (PlatformNotSupportedException) { return 80; }
        }
    }

    private static Caps Detect(bool terminal) =>
        Caps.Detect(terminal, Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), terminal && (EnableVt() || Forced), terminal ? WindowWidth : 80);

    /// <summary>Turns on VT processing for both console handles on Windows. True when escape codes will render.</summary>
    public static bool EnableVt()
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (_vt is { } known) return known;
        var any = false;
        foreach (var id in new[] { -11, -12 }) // STD_OUTPUT_HANDLE, STD_ERROR_HANDLE
        {
            var handle = GetStdHandle(id);
            if (GetConsoleMode(handle, out var mode) && SetConsoleMode(handle, mode | 0x0004 /* ENABLE_VIRTUAL_TERMINAL_PROCESSING */))
                any = true;
        }
        return (_vt = any).Value;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleMode(IntPtr handle, uint mode);
}
