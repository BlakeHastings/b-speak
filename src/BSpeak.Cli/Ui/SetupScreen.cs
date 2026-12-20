using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli.Ui;

/// <summary>
/// What <c>bspeak setup</c> and <c>bspeak selftest</c> show a person at a terminal: what setup does, one line per
/// model, the self-test steps, a short result and how it ended. Pure, so tests and previews can draw every screen.
/// The steps in between are <see cref="Progress"/> lines. Agents never see any of this: piped, or with --json, both
/// commands print the JSON they always did.
/// </summary>
public static class SetupScreen
{
    /// <summary>Model names are padded to this, so the sizes after them line up.</summary>
    public const int NameWidth = 34;

    // The self-test's steps, as they run and once they are done.
    public const string Loading = "Loading the speech engines", Loaded = "Loaded the speech engines";
    public const string Speaking = "Speaking a test sentence", Spoke = "Spoke a test sentence";
    public const string Hearing = "Hearing it back", Heard = "Heard it back", HeardWrong = "Heard something else", HeardNothing = "Heard nothing back";
    public const string Playing = "Playing it", Played = "Played it through the speakers";

    private static int WidthOf(Caps caps) => Math.Min(Help.MaxWidth, caps.Width);

    public static string Pad(string name) => name.PadRight(NameWidth);

    /// <summary>"Setting up b-speak" and what that means, in one line.</summary>
    public static List<Line> Header(Caps caps, bool play)
    {
        var rows = new List<Line>
        {
            new(new Seg("Setting up b-speak", Theme.Heading)),
            new(new Seg("Downloads the speech models once, then checks b-speak can speak and hear.", Theme.Muted)),
        };
        if (play) rows.Add(new Line(new Seg("It plays the test sentence through your speakers, so you hear the voice.", Theme.Muted)));
        return rows;
    }

    /// <summary>"Checking b-speak" and what the self-test does.</summary>
    public static List<Line> SelfTestHeader(Caps caps, bool play)
    {
        var rows = new List<Line>
        {
            new(new Seg("Checking b-speak", Theme.Heading)),
            new(new Seg("Speaks a test sentence and listens to it, with no microphone.", Theme.Muted)),
        };
        if (play) rows.Add(new Line(new Seg("Then it plays the sentence through your speakers, so you hear the voice.", Theme.Muted)));
        return rows;
    }

    /// <summary>The heading over the self-test's steps, when setup runs it after the models.</summary>
    public static Line SelfTestHeading() => new(new Seg("Checking that b-speak can speak and hear", Theme.Heading));

    /// <summary>
    /// A plain name for a model the store lists: "speech to text (Whisper small.en)" reads as
    /// "Speech to text: Whisper small.en".
    /// </summary>
    public static string PlainName(string name)
    {
        var open = name.IndexOf(" (", StringComparison.Ordinal);
        if (open < 0 || !name.EndsWith(')')) return Capitalize(name);
        var kind = name[..open];
        var detail = name[(open + 2)..^1];
        return kind switch
        {
            "voice activity" => "Voice activity",
            "speech to text" => $"Speech to text: {detail}",
            "text to speech runner" => $"Voice runner: {detail}",
            "text to speech" => $"Voice: {detail}",
            "end of turn" => $"End of turn: {detail}",
            "GPU backend" => $"GPU backend: {detail}",
            _ => $"{Capitalize(kind)}: {detail}",
        };
    }

    /// <summary>
    /// The same plain name for a file the store is downloading, from the name it logs: "Silero VAD", "Whisper small.en",
    /// "Phonon model.q8.gguf" (one of the Phonon voice's files), "Gradium ptts 0.7.1", "Kokoro fp32", "Smart Turn v3.2".
    /// </summary>
    public static string PlainDownload(string what) =>
        what.StartsWith("Silero", StringComparison.OrdinalIgnoreCase) ? "Voice activity"
        : what.StartsWith("Whisper ", StringComparison.OrdinalIgnoreCase) ? $"Speech to text: {what}"
        : what.StartsWith("Gradium ptts", StringComparison.OrdinalIgnoreCase) ? $"Voice runner: {what}"
        : what.StartsWith("Phonon ", StringComparison.OrdinalIgnoreCase) ? "Voice: Phonon 31M English"
        : what.StartsWith("Kokoro ", StringComparison.OrdinalIgnoreCase) ? $"Voice: {what}"
        : what.StartsWith("Smart Turn", StringComparison.OrdinalIgnoreCase) ? $"End of turn: {what}"
        : what == GpuBackend.What ? $"GPU backend: Whisper Vulkan {GpuBackendPackage.Current.Version}"
        : Capitalize(what);

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>A model's note: its size, right-aligned, and what happened to it.</summary>
    public static string Note(long bytes, string state) => $"{(bytes > 0 ? Progress.Size(bytes) : ""),7}  {state}";

    /// <summary>A model that was already on this machine.</summary>
    public static Line Present(Caps caps, string name, long bytes) => Progress.Finished(caps, Pad(name), Note(bytes, "already here"), ok: true);

    /// <summary>A model downloaded just now.</summary>
    public static Line Downloaded(Caps caps, string name, long bytes, TimeSpan took) => Progress.Finished(caps, Pad(name), Note(bytes, $"downloaded in {Took(took)}"), ok: true);

    /// <summary>A model whose download failed. The reason is in the ending.</summary>
    public static Line DownloadFailed(Caps caps, string name) => Progress.Finished(caps, Pad(name), Note(0, "did not download"), ok: false);

    /// <summary>"6 models, 878 MB, all here", or how many are still missing.</summary>
    public static Line Total(int count, int present, long bytes)
    {
        var text = count == 1 ? $"1 model, {Progress.Size(bytes)}" : $"{count} models, {Progress.Size(bytes)}";
        if (present < count) text += $", {count - present} missing";
        else if (count > 1) text += ", all here";
        return new Line(new Seg($"  {text}", Theme.Muted));
    }

    /// <summary>
    /// What the self-test found, for a person: what it said and heard, which voice and engines, and the two timings
    /// that matter in a conversation.
    /// </summary>
    public static List<Line> Result(Caps caps, SelfTestResult r)
    {
        var g = caps.Glyphs;
        var width = WidthOf(caps) - 11;
        var rows = new List<Line>();
        void Row(string label, string text, Style? style = null, Line? after = null)
        {
            var lines = Wrap.Lines(text, width);
            rows.Add(new Line(new Seg($"  {label,-9}", Theme.Muted), new Seg(lines[0], style ?? Theme.Text)));
            foreach (var rest in lines.Skip(1)) rows.Add(new Line(new Seg("           "), new Seg(rest, style ?? Theme.Text)));
            // The verdict follows the text, or goes under it when the line is full.
            if (after is null) return;
            if (rows[^1].Width + after.Width <= WidthOf(caps)) rows[^1].Add(after);
            else rows.Add(new Line(new Seg("         ")).Add(after));
        }

        Row("Said", r.Said);
        var heard = r.Heard.Trim();
        var verdict = r.Ok
            ? new Line(new Seg($"  {g.Ok} same words", Theme.Ok))
            : new Line(new Seg($"  {g.Fail} {(heard.Length == 0 ? "nothing" : "different")}", Theme.Fail));
        Row("Heard", heard.Length == 0 ? "(nothing)" : heard, heard.Length == 0 ? Theme.Muted : null, verdict);
        Row("Voice", $"{r.Voice}, on {EngineName(r.TtsProvider)}");
        foreach (var skipped in r.TtsSkipped) Row("", $"skipped {skipped}", Theme.Muted);
        Row("Hearing", r.SttBackend is { } backend ? $"Whisper {ModelScreen.Where(backend)}" : HearingText(r.WhisperRuntime), r.SttBackend is { Unexpected: true } ? Theme.Warn : null);
        var timings = new List<string>();
        if (r.FirstAudioMs >= 0) timings.Add($"first sound after {Ms(r.FirstAudioMs)}");
        if (r.TurnDetected) timings.Add($"a sentence transcribed in {Ms(r.SttMs)}");
        if (timings.Count > 0) Row("Speed", string.Join(", ", timings));
        return rows;
    }

    /// <summary>The text to speech provider in plain words.</summary>
    public static string EngineName(string provider) => provider.ToLowerInvariant() switch
    {
        "phonon-server" => "Phonon (its local server)",
        "phonon" => "Phonon",
        "kokoro" => "Kokoro",
        "openai" => "an OpenAI-compatible server",
        "none" => "no voice engine",
        _ => provider,
    };

    /// <summary>Where speech to text ran: "Whisper on the GPU (Vulkan)", "Whisper on the CPU".</summary>
    public static string HearingText(string? runtime) => runtime switch
    {
        null => "speech to text on an OpenAI-compatible server",
        _ when runtime.StartsWith("Cpu", StringComparison.OrdinalIgnoreCase) => "Whisper on the CPU",
        "Cuda" => "Whisper on the GPU (CUDA)",
        "Vulkan" => "Whisper on the GPU (Vulkan)",
        "CoreML" => "Whisper on the GPU (Core ML)",
        "OpenVino" => "Whisper with OpenVINO",
        "unknown" => "Whisper",
        _ => $"Whisper ({runtime})",
    };

    public static string Ms(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms / 1000.0:0.0} s";

    public static string Took(TimeSpan t) => t.TotalSeconds < 10 ? $"{t.TotalSeconds:0.0}s" : t.TotalMinutes < 1 ? $"{t.TotalSeconds:0}s" : $"{(int)t.TotalMinutes}m{t.Seconds:00}s";

    /// <summary>The GPU is not in use and nobody chose that: why, and what to do, after a blank line. Nothing otherwise.</summary>
    public static List<Line> Backend(Caps caps, SelfTestResult r) => r.SttBackend is { Unexpected: true } backend ? [new Line(), .. ModelScreen.Warning(caps, backend)] : [];

    /// <summary>What setup ended up using, and how to change it: "Using Whisper small.en (GPU) and Phonon."</summary>
    public static string Using(IReadOnlyList<ModelFile> models, SelfTestResult r)
    {
        const string Stt = "speech to text (";
        var whisper = models.FirstOrDefault(m => m.Name.StartsWith(Stt))?.Name[Stt.Length..^1];
        var hearing = whisper is null ? HearingText(null) : r.SttBackend is { } backend ? $"{whisper} ({(backend.OnCpu ? "CPU" : "GPU")})" : whisper;
        var voice = r.TtsProvider == "phonon-server" ? "Phonon" : EngineName(r.TtsProvider);
        return $"Using {hearing} and {voice}. `bspeak model patch` changes it.";
    }

    /// <summary>How it ended well: b-speak is ready, and what to do next.</summary>
    /// <param name="using">After setup, what it uses (<see cref="Using"/>).</param>
    public static List<Line> Ready(Caps caps, string? @using = null) =>
    [
        new(new Seg($"{caps.Glyphs.Ok} ", Theme.Ok), new Seg("b-speak is ready.", Theme.Bold)),
        .. @using is null ? [] : Layout.Hint(caps, @using, style: Theme.Text),
        new(new Seg("  Start a room with ", Theme.Text), new Seg("bspeak host post", Theme.Command), new Seg(", and watch it with ", Theme.Text), new Seg("bspeak room tui", Theme.Command), new Seg(".", Theme.Text)),
        new(new Seg("  Agents join through the b-speak skill. To give it to Claude Code:", Theme.Text)),
        new(new Seg("  "), new Seg("bspeak skill install --claude", Theme.Command)),
    ];

    /// <summary>A model did not download.</summary>
    public static List<Line> DownloadFailure(Caps caps, string? model, string error)
    {
        var rows = Failure(caps, model is null ? "A model did not download, so b-speak is not ready yet." : $"{model} did not download, so b-speak is not ready yet.", error);
        rows.Add(new Line(new Seg("  The models already here stay. Run ", Theme.Text), new Seg("bspeak setup", Theme.Command), new Seg(" again to fetch the rest.", Theme.Text)));
        rows.Add(new Line(new Seg("  If it keeps failing, check that github.com and huggingface.co can be reached.", Theme.Text)));
        return rows;
    }

    /// <summary>The engines did not start, so nothing was spoken or heard.</summary>
    public static List<Line> EngineFailure(Caps caps, string error)
    {
        var rows = Failure(caps, "The speech engines did not start, so b-speak is not ready yet.", error);
        rows.Add(new Line(new Seg("  The warnings above say which engine could not start. On Linux, b-speak needs", Theme.Text)));
        rows.Add(new Line(new Seg("  libgomp1 (speech to text) and libasound2 (audio). Then run ", Theme.Text), new Seg("bspeak selftest", Theme.Command), new Seg(".", Theme.Text)));
        return rows;
    }

    /// <summary>The engines ran, but what came back was not what was said.</summary>
    public static List<Line> HeardFailure(Caps caps, SelfTestResult r)
    {
        var headline = r.Heard.Trim().Length == 0
            ? "b-speak spoke the sentence but heard nothing back, so it is not ready yet."
            : "b-speak heard different words than it said, so it is not ready yet.";
        var rows = Failure(caps, headline, null);
        rows.Add(new Line(new Seg("  Hear the voice with ", Theme.Text), new Seg("bspeak selftest --play", Theme.Command), new Seg(", and see which engines are set", Theme.Text)));
        rows.Add(new Line(new Seg("  with ", Theme.Text), new Seg("bspeak config get", Theme.Command), new Seg(". A larger Whisper model (stt.model) hears better.", Theme.Text)));
        return rows;
    }

    private static List<Line> Failure(Caps caps, string headline, string? detail)
    {
        var head = Wrap.Lines(headline, WidthOf(caps) - 2);
        var rows = new List<Line> { new(new Seg($"{caps.Glyphs.Fail} ", Theme.Fail), new Seg(head[0], Theme.Bold)) };
        foreach (var more in head.Skip(1)) rows.Add(new Line(new Seg("  "), new Seg(more, Theme.Bold)));
        if (!string.IsNullOrWhiteSpace(detail))
            foreach (var line in Wrap.Lines(detail.ReplaceLineEndings(" "), WidthOf(caps) - 2)) rows.Add(new Line(new Seg($"  {line}", Theme.Muted)));
        return rows;
    }
}
