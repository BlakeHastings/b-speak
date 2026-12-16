namespace BSpeak.Cli.Ui;

/// <summary>A 24-bit color.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Hex(string hex) => new(
        Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));

    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";

    /// <summary>Mixes toward <paramref name="other"/>: 0 is this color, 1 is the other.</summary>
    public Rgb Mix(Rgb other, double t) => new(
        (byte)Math.Round(R + (other.R - R) * t), (byte)Math.Round(G + (other.G - G) * t), (byte)Math.Round(B + (other.B - B) * t));
}

/// <summary>
/// How a run of text looks: a foreground color with its 16-color fallback, and bold.
/// A null <see cref="Fg"/> is the terminal's own text color.
/// </summary>
/// <param name="Ansi16">The SGR code to use on a 16-color terminal (30-37, 90-97), or 0 for the default color.</param>
public sealed record Style(Rgb? Fg, int Ansi16, bool Bold = false)
{
    public Style Strong => this with { Bold = true };
}

/// <summary>
/// The b-speak palette and its semantic styles. Every human-facing surface (help, the welcome, the room view,
/// progress) styles from here; nothing else writes color codes. See docs/cli-style.md.
/// </summary>
/// <remarks>
/// Every color sits at the same perceived lightness (OKLCH L 0.60), the middle of the scale, so each one reads on
/// a dark and on a light background at roughly 3.6:1 to 5:1. No agent is louder than another: equal lightness,
/// different hue.
/// </remarks>
public static class Theme
{
    /// <summary>Signal teal: the brand, the person at the microphone, keys and commands.</summary>
    public static readonly Rgb Teal = Rgb.Hex("#059488");
    /// <summary>The second end of the mark's gradient.</summary>
    public static readonly Rgb Sky = Rgb.Hex("#0c8bbb");
    public static readonly Rgb Gray = Rgb.Hex("#7a828c");
    public static readonly Rgb Green = Rgb.Hex("#2e9848");
    public static readonly Rgb Amber = Rgb.Hex("#b17000");
    public static readonly Rgb Red = Rgb.Hex("#ca564d");

    public static readonly Style Text = new(null, 0);
    public static readonly Style Bold = new(null, 0, Bold: true);
    public static readonly Style Accent = new(Teal, 36);
    public static readonly Style Muted = new(Gray, 90);
    public static readonly Style Ok = new(Green, 32);
    public static readonly Style Warn = new(Amber, 33);
    public static readonly Style Fail = new(Red, 31);

    /// <summary>The person at the microphone.</summary>
    public static readonly Style You = Accent.Strong;
    /// <summary>The room itself: mode changes, joins and leaves.</summary>
    public static readonly Style Room = Muted;
    public static readonly Style Heading = Bold;
    public static readonly Style Command = Accent.Strong;
    public static readonly Style Option = Accent;
    public static readonly Style Placeholder = Muted;
    public static readonly Style Key = Accent.Strong;

    /// <summary>
    /// Agents' name colors, in the order agents get them: each next hue is far from the last, so the first few
    /// agents in a room never look alike. Teal is kept for you.
    /// </summary>
    public static readonly IReadOnlyList<Style> Agents =
    [
        new(Rgb.Hex("#4c7dd9"), 34), // blue
        new(Rgb.Hex("#9e7b0b"), 33), // gold
        new(Rgb.Hex("#a55fb9"), 35), // orchid
        new(Rgb.Hex("#669014"), 32), // lime
        new(Rgb.Hex("#c95a37"), 31), // coral
        new(Rgb.Hex("#0c8bbb"), 94), // sky
        new(Rgb.Hex("#c25485"), 95), // rose
    ];

    public static Style Agent(int slot) => Agents[((slot % Agents.Count) + Agents.Count) % Agents.Count];
}

/// <summary>The symbols b-speak draws with, in Unicode and in plain ASCII for terminals whose font lacks them.</summary>
public sealed record Glyphs(
    string Ok, string Fail, string Warn, string Talking, string UpNext, string Waiting, string Hand,
    string On, string Off, string Arrow, string Dot, string Rule, string Levels, string Ellipsis, string Bullet)
{
    public static readonly Glyphs Unicode = new("✓", "✗", "!", "▶", "»", "…", "↑", "●", "○", "→", "·", "─", " ▁▂▃▄▅▆▇█", "…", "•");
    public static readonly Glyphs Ascii = new("+", "x", "!", ">", ">>", "~", "^", "*", "o", "->", "-", "-", " ..::|||#", "...", "-");

    public static Glyphs For(bool unicode) => unicode ? Unicode : Ascii;

    /// <summary>A bar from 0 (blank) to 8 (full cell).</summary>
    public string Level(int eighths) => Levels[Math.Clamp(eighths, 0, 8)].ToString();
}

public enum ColorDepth { None, Ansi16, Ansi256, TrueColor }

/// <summary>What one output stream can show.</summary>
/// <param name="Live">The stream is a terminal: spinners may animate and lines may be redrawn.</param>
public sealed record Caps(ColorDepth Depth, bool Unicode, bool Live, int Width)
{
    public bool Color => Depth != ColorDepth.None;
    public Glyphs Glyphs => Glyphs.For(Unicode);

    /// <summary>Plain text: no escape codes, no animation.</summary>
    public static Caps Plain(int width = 80, bool unicode = true) => new(ColorDepth.None, unicode, false, width);

    /// <summary>
    /// Decides what a stream can show. Pure, so the rules can be tested: no color when the stream is not a terminal,
    /// when NO_COLOR is set (to anything), when TERM is dumb, or on a Windows console without VT processing.
    /// </summary>
    public static Caps Detect(bool terminal, Func<string, string?> env, bool windows, bool vt, int width)
    {
        bool Set(string name) => env(name) is { Length: > 0 };
        var term = env("TERM") ?? "";
        var live = terminal && term != "dumb";
        var color = live && !Set("NO_COLOR") && (!windows || vt);

        var depth = !color ? ColorDepth.None
            : (env("COLORTERM") ?? "") is "truecolor" or "24bit" || Set("WT_SESSION") ? ColorDepth.TrueColor
            : env("TERM_PROGRAM") == "Apple_Terminal" ? ColorDepth.Ansi256
            : Set("TERM_PROGRAM") ? ColorDepth.TrueColor
            : windows ? ColorDepth.TrueColor // the Windows console renders 24-bit color once VT processing is on
            : term.Contains("256") ? ColorDepth.Ansi256
            : ColorDepth.Ansi16;

        var locale = env("LC_ALL") is { Length: > 0 } all ? all : env("LC_CTYPE") is { Length: > 0 } ctype ? ctype : env("LANG") ?? "";
        var unicode = !Set("BSPEAK_ASCII") && (windows
            // Windows Terminal, VS Code, ConEmu and mintty fonts have the glyphs; the classic console's often lacks them.
            ? Set("WT_SESSION") || Set("TERM_PROGRAM") || Set("ConEmuANSI") || term.Length > 0
            : term != "linux" && (locale.Contains("UTF-8", StringComparison.OrdinalIgnoreCase) || locale.Contains("utf8", StringComparison.OrdinalIgnoreCase) || Set("TERM_PROGRAM")));

        return new Caps(depth, unicode, live, Math.Max(20, width));
    }
}
