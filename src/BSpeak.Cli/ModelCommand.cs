using System.Text.Json;
using System.Text.Json.Nodes;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Cli;

/// <summary>
/// <c>bspeak model get</c> and <c>bspeak model patch</c>: see and change the speech to text model, where it runs and
/// the voice engines, without editing config.json. Every choice is an option (<c>--stt</c>, <c>--backend</c>,
/// <c>--tts</c>); at a terminal, patch with none of them asks instead, and so does <c>bspeak setup</c>.
/// </summary>
internal static class ModelCommand
{
    private static readonly string[] Engines = ["phonon-server", "phonon", "kokoro", "openai"];

    public static async Task<int> GetAsync(bool person)
    {
        var choices = await ChoicesAsync();
        if (person) Screens.Print(ModelScreen.Choices(Term.Out, choices));
        else Console.WriteLine(Json.Of(choices));
        return ExitCodes.Ok;
    }

    public static async Task<int> PatchAsync(Args args, bool person)
    {
        var wanted = Parse(args);
        var before = await ChoicesAsync();
        if (wanted.Nothing)
        {
            if (!person || !Picker.CanAsk(args))
                throw new UsageException("Say what to change: --stt <model>, --backend auto|vulkan|cpu or --tts <engine,engine>.\nSee the choices with bspeak model get. At a terminal, bspeak model patch on its own asks.");
            wanted = new Picker(Term.Out).Ask(before);
            Console.WriteLine();
        }
        if (!before.Local && (wanted.Model ?? wanted.Backend) is not null)
            throw new UsageException("Speech to text is on an OpenAI-compatible server (stt.provider in config.json), so --stt and --backend have nothing to change.");

        var changed = Apply(before, wanted);
        var config = Load();
        var store = StoreFor(config);
        var missing = store.List().Where(f => !f.Present).Select(f => f.Name).ToList();
        var running = await RunningAsync();
        var restart = changed.Count > 0 && running.Host;
        var next = (restart, missing.Count > 0) switch
        {
            (true, true) => "Download what is missing with `bspeak model pull`, then restart the host to use it: `bspeak host delete`.",
            (true, false) => "The running host keeps its old settings until it restarts: `bspeak host delete`.",
            (false, true) => "Fetch what is missing now with `bspeak model pull`, or the host does when it starts.",
            _ => null,
        };
        var result = new ModelPatched(changed, restart, missing, next, ModelChoices.Of(config, store, running.Backend));
        if (person) Screens.Print(ModelScreen.Patched(Term.Out, result));
        else Console.WriteLine(Json.Of(result));
        return ExitCodes.Ok;
    }

    /// <summary>The choices as they are now, with what the running host's speech to text really uses when there is one.</summary>
    public static async Task<ModelChoices> ChoicesAsync()
    {
        var config = Load();
        return ModelChoices.Of(config, StoreFor(config), (await RunningAsync()).Backend);
    }

    private static ModelStore StoreFor(BSpeakConfig config) => new(Profile.ModelsDir, config.Stt, config.Tts, NullLogger.Instance, config.Turn);

    /// <summary>Whether this machine's host is running, and what its speech to text runs on. Never starts one.</summary>
    public static async Task<(bool Host, SttBackendStatus? Backend)> RunningAsync()
    {
        if (Profile.ReadHostInfo() is not { } info || !await HostApp.IsAliveAsync(info.Port)) return (false, null);
        try
        {
            var (_, body) = await HostClient.Local(info.Port).RawAsync(HttpMethod.Get, "/api/host");
            return (true, JsonNode.Parse(body)?["audio"]?["sttBackend"]?.Deserialize(Json.Options.Info<SttBackendStatus>()));
        }
        catch (Exception ex) when (ex is HostUnavailableException or JsonException) { return (true, null); }
    }

    /// <summary>Writes what differs from the current settings to config.json, and only that.</summary>
    public static List<SettingChange> Apply(ModelChoices now, Wanted wanted)
    {
        var changes = new List<SettingChange>();
        void Set(string name, string from, string to, string json)
        {
            ConfigFile.Set(name, json);
            changes.Add(new SettingChange(name, from, to));
        }
        if (wanted.Model is { } model && !ModelChoices.Same(model, now.Model)) Set("stt.model", now.Model, model, Quote(model));
        if (wanted.Backend is { } backend && backend != now.Backend) Set("stt.backend", now.Backend, backend, Quote(backend));
        if (wanted.Voices is { } voices && !voices.SequenceEqual(now.Voices, StringComparer.OrdinalIgnoreCase))
            Set("tts.providers", string.Join(", ", now.Voices), string.Join(", ", voices), $"[{string.Join(", ", voices.Select(Quote))}]");
        return changes;
    }

    private static string Quote(string name) => $"\"{JsonEncodedText.Encode(name)}\"";

    /// <summary>The options, checked: an unknown model, backend or engine is refused with the names that exist.</summary>
    internal static Wanted Parse(Args args)
    {
        var model = args.Get("stt")?.Trim().ToLowerInvariant();
        if (model is not null)
        {
            try { ModelStore.GgmlTypeFor(model); }
            catch (ArgumentException ex) { throw new UsageException(ex.Message); }
        }
        var backend = args.Get("backend")?.Trim().ToLowerInvariant();
        if (backend is not null && !SttBackend.Settings.Contains(backend)) throw new UsageException("Use --backend auto, --backend vulkan or --backend cpu.");
        List<string>? voices = null;
        if (args.Get("tts") is { } tts)
        {
            voices = [.. tts.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
            if (voices.Count == 0 || voices.Any(v => !Engines.Contains(v)))
                throw new UsageException($"--tts is the voice engines to try, in order, separated by commas: {string.Join(", ", Engines)}. For example: --tts kokoro");
        }
        return new Wanted(model, backend, voices);
    }

    private static BSpeakConfig Load()
    {
        try { return Profile.LoadConfig(); }
        catch (JsonException ex) { throw new UsageException($"config.json does not parse, so nothing was changed: {ex.Message}\nFix it in {Profile.ConfigPath}"); }
    }
}

/// <summary>What someone asked for. Null leaves a setting as it is.</summary>
internal sealed record Wanted(string? Model = null, string? Backend = null, IReadOnlyList<string>? Voices = null)
{
    public bool Nothing => Model is null && Backend is null && Voices is null;
}

/// <summary>
/// Asks the questions, one numbered list each. Enter keeps what is set, and so does the end of the input, so a person
/// can go through it with Enter alone. Only ever used when <see cref="CanAsk(Args)"/>.
/// </summary>
internal sealed class Picker(Caps caps, TextWriter? output = null, Func<string?>? read = null)
{
    private TextWriter Out => output ?? Console.Out;
    private readonly Func<string?> _read = read ?? Console.ReadLine;

    /// <summary>
    /// Whether there is a person to answer: the output and the input are a terminal, nobody asked for JSON or said
    /// --yes, and no agent or CI runner is driving the terminal.
    /// </summary>
    public static bool CanAsk(Args args) => CanAsk(args, Progress.Interactive && !Console.IsInputRedirected, Environment.GetEnvironmentVariable);

    internal static bool CanAsk(Args args, bool terminal, Func<string, string?> env) =>
        terminal && !args.Has("json") && !args.Has("yes") && !DrivenBy.Any(name => env(name) is { Length: > 0 });

    // What agent harnesses set for the commands they run, what CI runners set, b-speak's own name for an agent, and the
    // setting that only pretends there is a terminal, for recordings.
    private static readonly string[] DrivenBy = ["CLAUDECODE", "CURSOR_AGENT", "GEMINI_CLI", "CODEX_SANDBOX", "OPENCODE", "CI", "BSPEAK_AS", "BSPEAK_TERMINAL"];

    public Wanted Ask(ModelChoices now)
    {
        var wanted = new Wanted();
        if (now.Local)
        {
            if (Pick("Speech to text model", "Bigger models get more words right and take longer.", now.Models, now.Model) is { } model) wanted = wanted with { Model = model };
            // Where there is no GPU build, there is nothing to choose.
            if (now.Now is { } backendNow && backendNow.Why != SttBackend.NotSupported
                && Pick("Where it runs", ModelScreen.NowText(backendNow, now.Running), now.Backends, now.Backend) is { } backend) wanted = wanted with { Backend = backend };
        }
        // The first engine is the voice; the others stay behind it, for when it cannot run.
        if (now.Voices.Count > 0 && Pick("Voice", "The first engine that works speaks. Which one goes first?", now.Engines, now.Voices[0], now.Voices) is { } voice)
            wanted = wanted with { Voices = [voice, .. now.Voices.Where(v => !ModelChoices.Same(v, voice))] };
        return wanted;
    }

    /// <summary>One question. Returns the name picked, or null to keep the current one.</summary>
    private string? Pick(string title, string about, IReadOnlyList<Choice> choices, string current, IReadOnlyList<string>? order = null)
    {
        Print([new Line(), .. ModelScreen.Question(caps, title, about, choices, current, order)]);
        while (true)
        {
            Out.Write(Ansi.Render(ModelScreen.Prompt(choices.Count, current), caps));
            Out.Flush();
            if (_read() is not { } answer)
            {
                Out.WriteLine();
                return null;
            }
            answer = answer.Trim();
            if (answer.Length == 0) return null;
            var picked = int.TryParse(answer, out var n) && n >= 1 && n <= choices.Count ? choices[n - 1] : choices.FirstOrDefault(c => ModelChoices.Same(c.Name, answer));
            if (picked is not null) return ModelChoices.Same(picked.Name, current) ? null : picked.Name;
            Print(Layout.Hint(caps, $"Type a number from 1 to {choices.Count}, or press Enter to keep {current}.", Layout.Indent, Theme.Warn));
        }
    }

    private void Print(IEnumerable<Line> lines)
    {
        foreach (var line in lines) Out.WriteLine(Ansi.Render(line, caps).TrimEnd());
    }
}
