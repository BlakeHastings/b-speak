using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli.Ui;

/// <summary>
/// What <c>model get</c>, <c>model patch</c> and the questions in <c>setup</c> show, and the one way every screen says
/// where speech to text runs. Pure, so tests and previews can draw them.
/// </summary>
public static class ModelScreen
{
    /// <summary>"on the GPU (NVIDIA GeForce RTX 3090 Ti, Vulkan)", "on the CPU".</summary>
    public static string Where(SttBackendStatus now) => now.OnCpu ? "on the CPU" : $"on the GPU ({(now.Device is { } device ? $"{device}, " : "")}{BackendName(now.Uses)})";

    private static string BackendName(string uses) => uses switch
    {
        SttBackend.Metal => "Metal",
        SttBackend.Cuda => "CUDA",
        _ => "Vulkan",
    };

    /// <summary>The same as a sentence, with the reason when it is the CPU and nobody chose that.</summary>
    public static string NowText(SttBackendStatus now, bool running) =>
        !running && now.Why is SttBackend.NotDownloaded ? "There is a GPU. Using it takes one small download."
        : $"{(running ? "Running" : "Will run")} {Where(now)}.{(now.Unexpected ? $" {now.Detail}" : "")}";

    /// <summary>
    /// The warning when the CPU is in use and nobody chose it: why, and what to run. Nothing when all is as it should be.
    /// </summary>
    public static List<Line> Warning(Caps caps, SttBackendStatus? now)
    {
        if (now is not { Unexpected: true }) return [];
        return
        [
            Layout.Warn(caps, "Speech to text is on the CPU, which is much slower than a GPU."),
            .. Layout.Hint(caps, $"{now.Detail} {now.Fix}".Trim(), style: Theme.Text),
            .. Layout.Hint(caps, "If the CPU is fine, `bspeak model patch --backend cpu` stops this warning."),
        ];
    }

    /// <summary><c>model get</c>: each setting, its choices, the one in use marked, and how to change it.</summary>
    public static List<Line> Choices(Caps caps, ModelChoices choices)
    {
        var rows = new List<Line>();
        if (choices.Local)
        {
            rows.Add(Heading("Speech to text", "stt.model"));
            rows.AddRange(List(caps, choices.Models));
            rows.Add(new Line());
            rows.Add(Heading("Where it runs", "stt.backend"));
            rows.AddRange(List(caps, choices.Backends));
            if (choices.Now is { } now)
                rows.AddRange(now.Unexpected ? [new Line(), .. Warning(caps, now)] : Layout.Hint(caps, NowText(now, choices.Running)));
        }
        else
        {
            rows.Add(Heading("Speech to text", "stt.provider"));
            rows.AddRange(Layout.Hint(caps, "On an OpenAI-compatible server, so there is no local model to choose.", style: Theme.Text));
        }
        rows.Add(new Line());
        rows.Add(Heading("Voice", "tts.providers"));
        rows.AddRange(List(caps, choices.Engines, choices.Voices));
        rows.Add(new Line());
        rows.AddRange(Layout.Hint(caps, "`bspeak model patch` asks what to change. Or name it: `bspeak model patch --stt base.en --tts kokoro`", ""));
        return rows;
    }

    private static Line Heading(string title, string setting) => new(new Seg(title, Theme.Heading), new Seg($"  {setting}", Theme.Muted));

    private static List<Line> List(Caps caps, IReadOnlyList<Choice> choices, IReadOnlyList<string>? order = null) =>
        Rows(caps, choices, (c, _) => new Seg(c.InUse ? caps.Glyphs.On : caps.Glyphs.Off, c.InUse ? Theme.Ok : Theme.Muted), order);

    /// <summary>One question of the picker: what it is about and the numbered choices.</summary>
    /// <param name="order">For the voice engines: the order they are tried in.</param>
    public static List<Line> Question(Caps caps, string title, string about, IReadOnlyList<Choice> choices, string current, IReadOnlyList<string>? order = null) =>
    [
        new(new Seg(title, Theme.Heading)),
        .. Layout.Hint(caps, about, ""),
        .. Rows(caps, choices, (c, i) => new Seg($"{i + 1}", ModelChoices.Same(c.Name, current) ? Theme.Command : Theme.Option), order),
    ];

    /// <summary>What a question ends with, on the line the answer is typed on.</summary>
    public static Line Prompt(int count, string current) =>
        new(new Seg("  Pick ", Theme.Text), new Seg($"1-{count}", Theme.Option), new Seg(", or press Enter for ", Theme.Text), new Seg(current, Theme.Bold), new Seg(": ", Theme.Text));

    /// <summary>Marker, name, what it means and its state. The description wraps under itself, so nothing is cut.</summary>
    private static List<Line> Rows(Caps caps, IReadOnlyList<Choice> choices, Func<Choice, int, Seg> marker, IReadOnlyList<string>? order)
    {
        var name = choices.Max(c => c.Name.Length) + 2;
        var width = Layout.WidthOf(caps);
        var rows = new List<Line>();
        for (var i = 0; i < choices.Count; i++)
        {
            var c = choices[i];
            var row = new Line(new Seg(Layout.Indent), marker(c, i), new Seg("  "), new Seg(c.Name.PadRight(name), c.InUse ? Theme.Bold : Theme.Text));
            var gutter = new string(' ', row.Width);
            var lines = Wrap.Lines(c.What, width - gutter.Length);
            rows.Add(row.Add(lines[0], Theme.Text));
            rows.AddRange(lines.Skip(1).Select(more => new Line(new Seg(gutter), new Seg(more, Theme.Text))));

            var state = State(c, order is null || !c.InUse ? "in use" : $"tried {Ordinal(order, c.Name)}");
            var style = c is { InUse: true, Ready: false } ? Theme.Warn : c.InUse ? Theme.Ok : Theme.Muted;
            if (rows[^1].Width + 2 + state.Length <= width) rows[^1].Add("  ").Add(state, style);
            else rows.Add(new Line(new Seg(gutter), new Seg(state, style)));
        }
        return rows;
    }

    private static string Ordinal(IReadOnlyList<string> order, string name) =>
        order.ToList().FindIndex(o => ModelChoices.Same(o, name)) switch { 0 => "first", 1 => "second", 2 => "third", _ => "last" };

    /// <summary>"in use", "ready", "download 141 MB", "needs Docker", "in use, needs a download (141 MB)".</summary>
    private static string State(Choice c, string inUse)
    {
        var size = c.Megabytes is { } mb ? mb >= 1000 ? $" {mb / 1024.0:0.0} GB" : $" {mb} MB" : "";
        return c switch
        {
            { InUse: true, Needs: null } => inUse,
            { InUse: true, Needs: "download" } => $"{inUse}, needs a download{(size.Length > 0 ? $" ({size.Trim()})" : "")}",
            { InUse: true } => $"{inUse}, needs {c.Needs}",
            { Needs: null } => "ready",
            { Needs: "download" } => $"download{size}",
            _ => $"needs {c.Needs}",
        };
    }

    /// <summary><c>model patch</c>: what changed, and what it still needs.</summary>
    public static List<Line> Patched(Caps caps, ModelPatched result)
    {
        var rows = new List<Line>();
        if (result.Changed.Count == 0) rows.Add(Layout.Off(caps, "Nothing to change: config.json already says that."));
        else
        {
            rows.Add(Layout.Done(caps, result.Changed.Count == 1 ? "Changed 1 setting in config.json." : $"Changed {result.Changed.Count} settings in config.json."));
            rows.AddRange(Changes(caps, result.Changed));
        }
        if (result.Missing.Count > 0) rows.AddRange(Layout.Hint(caps, $"Not downloaded yet: {string.Join(", ", result.Missing.Select(SetupScreen.PlainName))}."));
        if (result.Next is { } next) rows.AddRange(Layout.Hint(caps, next));
        return rows;
    }

    /// <summary>"stt.model  base.en (was small.en)", one row each.</summary>
    public static List<Line> Changes(Caps caps, IReadOnlyList<SettingChange> changes)
    {
        var card = new Card(caps, changes.Max(c => c.Setting.Length) + 2);
        foreach (var c in changes) card.Row(c.Setting, $"{c.To} (was {c.From})", Theme.Text);
        return card.Lines;
    }
}
