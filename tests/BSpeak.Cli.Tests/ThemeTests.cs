using System.Diagnostics;
using BSpeak.Cli.Tui;
using BSpeak.Cli.Ui;

namespace BSpeak.Cli.Tests;

/// <summary>What a stream can show, decided from the terminal and the environment.</summary>
public sealed class CapsTests
{
    private static Func<string, string?> Env(params (string Key, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Key == name).Value;

    [Fact]
    public void A_pipe_gets_no_color_and_no_animation()
    {
        var caps = Caps.Detect(terminal: false, Env(("WT_SESSION", "1"), ("COLORTERM", "truecolor")), windows: true, vt: false, 120);
        Assert.Equal(ColorDepth.None, caps.Depth);
        Assert.False(caps.Live);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    public void NO_COLOR_turns_color_off_on_a_terminal(string value)
    {
        var caps = Caps.Detect(terminal: true, Env(("NO_COLOR", value), ("WT_SESSION", "1")), windows: true, vt: true, 120);
        Assert.Equal(ColorDepth.None, caps.Depth);
        Assert.True(caps.Live);
    }

    [Fact]
    public void An_empty_NO_COLOR_does_not_count() =>
        Assert.True(Caps.Detect(true, Env(("NO_COLOR", ""), ("WT_SESSION", "1")), windows: true, vt: true, 120).Color);

    [Fact]
    public void A_dumb_terminal_gets_plain_text() =>
        Assert.Equal(Caps.Plain(80, unicode: false) with { Width = 80 }, Caps.Detect(true, Env(("TERM", "dumb")), windows: false, vt: true, 80));

    [Fact]
    public void A_Windows_console_without_VT_processing_gets_no_color() =>
        Assert.False(Caps.Detect(true, Env(), windows: true, vt: false, 80).Color);

    [Fact]
    public void Windows_Terminal_gets_24_bit_color_and_unicode()
    {
        var caps = Caps.Detect(true, Env(("WT_SESSION", "abc")), windows: true, vt: true, 120);
        Assert.Equal(ColorDepth.TrueColor, caps.Depth);
        Assert.True(caps.Unicode);
    }

    [Fact]
    public void The_classic_Windows_console_gets_ascii_glyphs()
    {
        var caps = Caps.Detect(true, Env(), windows: true, vt: true, 120);
        Assert.True(caps.Color);
        Assert.False(caps.Unicode);
        Assert.Equal("+", caps.Glyphs.Ok);
    }

    [Theory]
    [InlineData("xterm-256color", "en_US.UTF-8", ColorDepth.Ansi256, true)]
    [InlineData("xterm", "C", ColorDepth.Ansi16, false)]
    [InlineData("linux", "en_US.UTF-8", ColorDepth.Ansi16, false)]
    public void Unix_terminals_by_TERM_and_locale(string term, string lang, ColorDepth depth, bool unicode)
    {
        var caps = Caps.Detect(true, Env(("TERM", term), ("LANG", lang)), windows: false, vt: true, 100);
        Assert.Equal(depth, caps.Depth);
        Assert.Equal(unicode, caps.Unicode);
    }

    [Fact]
    public void BSPEAK_ASCII_forces_ascii_glyphs() =>
        Assert.False(Caps.Detect(true, Env(("WT_SESSION", "1"), ("BSPEAK_ASCII", "1")), windows: true, vt: true, 100).Unicode);
}

/// <summary>Styled output becomes escape codes only where color is allowed, and plain text everywhere else.</summary>
public sealed class PlainOutputTests
{
    private static readonly Caps Color = new(ColorDepth.TrueColor, Unicode: true, Live: true, Width: 80);
    private static readonly Caps Piped = Caps.Plain(80);

    private static IEnumerable<List<Line>> Surfaces(Caps caps) =>
    [
        Help.Root(caps, "1.2.3", seed: 1),
        .. Help.Commands.Select(c => Help.Page(c, caps)),
        Welcome.Render(caps, "1.2.3", 1, new RoomSummary(true, Agents: ["Atlas", "Nova"], Listening: false, Shared: "Studio")),
        Welcome.Render(caps, "1.2.3", 1, new RoomSummary(false)),
        [Progress.Frame(caps, "Downloading Whisper base", null, 40 << 20, 148 << 20, 3), Progress.Finished(caps, "Silero VAD", "2 MB", ok: true)],
        RoomDemo.At(38, TimeZoneInfo.Utc).Render(RoomDemo.Start.AddSeconds(38), 100, 30, caps.Glyphs),
    ];

    [Fact]
    public void Nothing_carries_an_escape_code_when_color_is_off()
    {
        foreach (var lines in Surfaces(Piped))
            Assert.All(lines, line => Assert.DoesNotContain('\x1b', Ansi.Render(line, Piped)));
    }

    [Fact]
    public void Color_comes_out_as_escape_codes_on_a_terminal() =>
        Assert.Contains("\x1b[38;2;", Ansi.Render(Help.Root(Color, "1.2.3", 1)[0], Color));

    [Fact]
    public void The_256_and_16_color_fallbacks_use_their_own_codes()
    {
        var line = new Line(new Seg("x", Theme.Accent));
        Assert.Equal("\x1b[38;5;30mx\x1b[0m", Ansi.Render(line, Color with { Depth = ColorDepth.Ansi256 }));
        Assert.Equal("\x1b[36mx\x1b[0m", Ansi.Render(line, Color with { Depth = ColorDepth.Ansi16 }));
    }

    [Fact]
    public void The_mark_is_only_drawn_on_a_terminal()
    {
        Assert.DoesNotContain(Help.Root(Piped, "1.2.3", 1), l => l.Plain.Contains('▇') || l.Plain.Contains('█'));
        Assert.DoesNotContain(Welcome.Render(Piped, "1.2.3", 1, new RoomSummary(false)), l => l.Plain.Contains('▇') || l.Plain.Contains('█'));
        Assert.Contains(Welcome.Render(Color, "1.2.3", 1, new RoomSummary(false)), l => l.Plain.IndexOfAny(['▁', '▂', '▃', '▄', '▅', '▆', '▇', '█']) >= 0);
    }

    [Fact]
    public void The_mark_is_seeded_two_rows_and_never_flat()
    {
        Assert.Equal(Mark.Heights(42), Mark.Heights(42));
        Assert.NotEqual(Mark.Heights(1), Mark.Heights(2));
        Assert.All(Mark.Heights(7), h => Assert.InRange(h, 1, 16));
        Assert.Contains(Mark.Heights(7), h => h > 8);
    }

    [Fact]
    public void Ascii_glyphs_have_no_characters_outside_ascii()
    {
        var ascii = Glyphs.Ascii;
        var all = string.Concat(ascii.Ok, ascii.Fail, ascii.Warn, ascii.Talking, ascii.UpNext, ascii.Waiting, ascii.Hand, ascii.On, ascii.Off, ascii.Arrow, ascii.Dot, ascii.Rule, ascii.Levels, ascii.Ellipsis);
        Assert.All(all, ch => Assert.True(ch < 128, $"'{ch}' is not ASCII"));
        var frame = RoomDemo.At(38, TimeZoneInfo.Utc).Render(RoomDemo.Start.AddSeconds(38), 100, 30, ascii);
        Assert.All(frame.Where(l => !l.Plain.Contains('\'') ), l => Assert.All(l.Plain.Where(c => c >= 128), c => Assert.Fail($"'{c}' in: {l.Plain}")));
    }
}

/// <summary>The help: grouped by who runs a command, every command documented, readable at 80 columns.</summary>
public sealed class HelpTests
{
    private static readonly Caps Piped = Caps.Plain(80);
    private static readonly Caps Wide = new(ColorDepth.TrueColor, true, true, 200);

    // Every resource Cli.RunAsync dispatches on.
    public static readonly TheoryData<string> Resources = new(
        "serve", "model", "version", "update", "skill", "setup", "selftest", "device", "config", "room", "host",
        "brief", "participant", "voice", "volume", "utterance", "speech", "turns", "listening", "event", "inbox", "handoff");

    [Theory]
    [MemberData(nameof(Resources))]
    public void Every_command_has_a_page_with_an_example(string resource)
    {
        var doc = Help.Find(resource);
        Assert.NotNull(doc);
        Assert.NotEmpty(doc.Examples);
        var page = Help.Page(doc, Piped).Select(l => l.Plain).ToList();
        Assert.Contains(page, l => l.StartsWith("Example"));
        Assert.All(doc.Usages, u => Assert.StartsWith($"bspeak {resource}", u.Text));
    }

    [Fact]
    public void Nothing_is_wider_than_80_columns_even_on_a_wide_terminal()
    {
        var all = new List<Line>(Help.Root(Wide, "1.2.3-alpha.0.11", 5));
        foreach (var doc in Help.Commands) all.AddRange(Help.Page(doc, Wide));
        all.AddRange(Welcome.Render(Wide, "1.2.3-alpha.0.11", 5, new RoomSummary(true, Agents: ["Atlas", "Nova", "Orion", "Vega", "Lyra", "Kestrel", "Wren"], Shared: "Studio")));
        Assert.All(all, l => Assert.True(l.Width <= 80, $"{l.Width} columns: {l.Plain}"));
    }

    [Fact]
    public void A_narrow_terminal_wraps_the_help_to_fit()
    {
        var narrow = Piped with { Width = 60 };
        Assert.All(Help.Root(narrow, "1.2.3", 1).Concat(Help.Page(Help.Find("handoff")!, narrow)),
            l => Assert.True(l.Width <= 60, $"{l.Width} columns: {l.Plain}"));
    }

    [Fact]
    public void The_root_help_lists_what_you_run_apart_from_what_agents_run()
    {
        var text = Help.Root(Piped, "1.2.3").Select(l => l.Plain).ToList();
        var yours = text.IndexOf("Commands you run");
        var agents = text.IndexOf("Commands your agents run");
        Assert.True(yours >= 0 && agents > yours);
        var yourSection = text[yours..agents];
        foreach (var human in new[] { "setup", "room tui", "room list", "host post", "update", "config get", "device list", "selftest", "volume", "listening", "turns" })
            Assert.Contains(yourSection, l => l.TrimStart().StartsWith(human + " "));
        foreach (var agentCommand in new[] { "brief", "participant", "utterance", "inbox", "handoff", "speech", "event" })
        {
            Assert.DoesNotContain(yourSection, l => l.Contains(agentCommand));
            Assert.Contains(agentCommand, text[agents + 1]);
        }
        Assert.Contains(text, l => l.Contains("bspeak brief get"));
    }

    [Fact]
    public void Serve_keeps_its_page_but_leaves_the_root_help_to_host_post()
    {
        var root = Help.Root(Piped, "1.2.3").Select(l => l.Plain).ToList();
        Assert.DoesNotContain(root, l => l.Contains("serve"));
        Assert.Contains(root, l => l.TrimStart().StartsWith("host post "));
        var host = string.Join("\n", Help.Page(Help.Find("host")!, Piped).Select(l => l.Plain));
        Assert.Contains("bspeak host post", host);
        Assert.Contains("bspeak host patch --network on|off", host);
        Assert.Contains("bspeak serve is the old name for host post --foreground", host);
        Assert.Contains("host post --foreground", string.Join("\n", Help.Page(Help.Find("serve")!, Piped).Select(l => l.Plain)));
    }

    [Fact]
    public void Long_usage_lines_wrap_at_whole_options()
    {
        var lines = Help.UsageLines("bspeak handoff patch <id> --status working|done|failed [--note \"<spoken result>\"] [--by <who>]", 60).Select(l => l.Plain).ToList();
        Assert.True(lines.Count > 1);
        Assert.All(lines.Skip(1), l => Assert.StartsWith("      ", l));
        Assert.Contains(lines, l => l.Contains("[--note \"<spoken result>\"]"));
    }
}

/// <summary>The real executable, piped as an agent would run it: plain help, and NO_COLOR respected.</summary>
[Collection("Processes")]
public sealed class PipedHelpTests
{
    private static (int Code, string Stdout) Run(string[] args, params (string, string)[] env)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak"))
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // A profile with no host, so bare bspeak reports the room as not running rather than reaching a real one.
        psi.Environment["BSPEAK_HOME"] = Path.Combine(Path.GetTempPath(), $"bspeak-help-{Guid.NewGuid():N}");
        psi.Environment.Remove("BSPEAK_ROOM");
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, stdout);
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("speech", "--help")]
    [InlineData("help", "room")]
    [InlineData()]
    public void Piped_help_and_welcome_are_plain_text(params string[] args)
    {
        var (code, stdout) = Run(args, ("WT_SESSION", "1"), ("COLORTERM", "truecolor"));
        Assert.Equal(0, code);
        Assert.DoesNotContain('\x1b', stdout);
        Assert.Contains("b", stdout);
        Assert.All(stdout.Split('\n'), l => Assert.True(l.TrimEnd('\r').Length <= 80, l));
    }

    [Fact]
    public void A_command_page_names_its_options()
    {
        var (_, stdout) = Run(["help", "speech"], ("NO_COLOR", "1"));
        Assert.Contains("--reply-to", stdout);
        Assert.Contains("Example", stdout);
    }

    [Fact]
    public void An_unknown_help_topic_is_a_usage_error() => Assert.Equal(2, Run(["help", "nonsense"]).Code);
}

/// <summary>A progress session: ticks for finished steps, and the live line cleared before anything reaches stdout.</summary>
[Collection("Processes")]
public sealed class ProgressTests
{
    [Fact]
    public void Steps_tick_off_and_stdout_never_lands_on_the_live_line()
    {
        var err = new StringWriter();
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            using (Progress.BeginFor(Caps.Plain(80, unicode: false) with { Live = true }, err))
            {
                Progress.Step("Downloading Silero VAD");
                Progress.Bytes(1 << 20, 2 << 20);
                Progress.Done("Silero VAD");
                Progress.Step("Loading the speech engines");
                Progress.Warn("kokoro is slow on this machine");
                Console.WriteLine("{\"ok\": true}");
            }
            Assert.Equal("{\"ok\": true}" + Environment.NewLine, captured.ToString());
        }
        finally { Console.SetOut(stdout); }

        var text = err.ToString();
        Assert.DoesNotContain('\x1b', text);
        Assert.Contains("+ Silero VAD", text);
        Assert.Contains("! kokoro is slow on this machine", text);
        // The unfinished step was cleared, not ticked, when the result was printed.
        Assert.DoesNotContain("+ Loading the speech engines", text);
    }

    [Fact]
    public void Nothing_happens_without_a_session()
    {
        Progress.Step("nobody is watching");
        Progress.Done();
        Progress.Warn("still nobody");
    }

    [Fact]
    public void A_download_bar_fills_with_the_fraction_done()
    {
        var caps = new Caps(ColorDepth.TrueColor, true, true, 80);
        var bar = Progress.Bar(caps, "Whisper base", 0.5, 24);
        Assert.Equal(24, bar.Width);
        Assert.Equal(12, bar.Segs[0].Text.Length);
        Assert.Matches(@"50%\s+74 MB of 148 MB", Progress.Frame(caps, "Whisper base", null, 74L << 20, 148L << 20, 0).Plain);
    }
}
