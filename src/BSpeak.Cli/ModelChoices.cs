using BSpeak.Host;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli;

/// <summary>One thing that can be picked for a setting, in plain words.</summary>
/// <param name="What">What picking it means: speed, accuracy, what it needs.</param>
/// <param name="InUse">It is the current setting.</param>
/// <param name="Ready">It works now: nothing to download, nothing missing.</param>
/// <param name="Needs">What is missing when it is not ready: "download", or what it takes.</param>
/// <param name="Megabytes">Its download size, when it is one file.</param>
public sealed record Choice(string Name, string What, bool InUse, bool Ready, string? Needs = null, int? Megabytes = null);

/// <summary>What <c>bspeak model get</c> prints: the choices for speech to text, where it runs, and the voice engines.</summary>
/// <param name="Provider">stt.provider. When it is "openai", speech to text is remote and the model and backend do not apply.</param>
/// <param name="Now">What speech to text runs on: from the running host when there is one, else what the next one will use. Null when it is remote.</param>
/// <param name="Running">Now comes from a running host.</param>
/// <param name="Voices">The engines in the order they are tried.</param>
public sealed record ModelChoices(
    string Provider, string Model, IReadOnlyList<Choice> Models,
    string Backend, SttBackendStatus? Now, bool Running, IReadOnlyList<Choice> Backends,
    IReadOnlyList<string> Voices, IReadOnlyList<Choice> Engines)
{
    /// <summary>Speech to text runs here, so its model and backend are worth choosing.</summary>
    internal bool Local => SttBackend.IsLocal(new SttOptions { Provider = Provider });

    // Measured on a 4 second sentence: on a desktop CPU tiny.en takes 0.5 s, base.en 1.1 s and small.en 3.7 s; small.en
    // takes 0.25 s on its GPU. The sizes are the downloads'.
    private static readonly (string Name, int Megabytes, string What)[] Whisper =
    [
        ("tiny", 74, "fastest, gets the most words wrong"),
        ("base", 141, "quick even on a CPU, some words wrong"),
        ("small", 465, "good; quick on a GPU, seconds on a CPU"),
        ("medium", 1462, "better with accents and noise, for a GPU"),
        ("large-v3-turbo", 1549, "nearly the best, for a GPU"),
        ("large-v3", 2951, "the best and the slowest, for a strong GPU"),
    ];

    /// <summary>The choices on this machine, from its config.</summary>
    /// <param name="running">What the running host's speech to text uses, when there is one.</param>
    public static ModelChoices Of(BSpeakConfig config, ModelStore store, SttBackendStatus? running = null)
    {
        var stt = config.Stt;
        // The .en models hear English better at the same size, and nothing else; other languages need the plain ones.
        var english = stt.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var models = Whisper.Select(m =>
        {
            var name = english && !m.Name.StartsWith("large") ? m.Name + ".en" : m.Name;
            var here = store.HasWhisper(name);
            return new Choice(name, m.What, Same(name, stt.Model), here, here ? null : "download", m.Megabytes);
        }).ToList();
        if (!models.Any(m => m.InUse))
        {
            var here = store.HasWhisper(stt.Model);
            models.Insert(0, new Choice(stt.Model, "set in config.json", true, here, here ? null : "download"));
        }

        var local = SttBackend.IsLocal(stt);
        return new ModelChoices(stt.Provider, stt.Model, models,
            SttBackend.Normalize(stt.Backend), local ? running ?? SttBackend.Plan(stt, store.Gpu) : null, local && running is not null, BackendsFor(stt, store.Gpu),
            config.Tts.Providers, EnginesFor(config.Tts, store));
    }

    private static List<Choice> BackendsFor(SttOptions stt, GpuBackend gpu)
    {
        var setting = SttBackend.Normalize(stt.Backend);
        var anyGpu = gpu.Supported || gpu.Runtime == "macos-arm64";
        var backends = new List<Choice> { new(SttBackend.Auto, anyGpu ? "the GPU when there is one, else the CPU" : "the CPU: there is no GPU build for this platform", setting == SttBackend.Auto, true) };
        if (gpu.Supported)
        {
            var here = gpu.Check() == GpuBackendState.Ready;
            backends.Add(new Choice(SttBackend.Vulkan, "the same, and downloads the GPU backend even if no GPU is found", setting == SttBackend.Vulkan, here, here ? null : "download", 35));
        }
        else if (setting == SttBackend.Vulkan)
            backends.Add(new Choice(SttBackend.Vulkan, "the same as auto on this platform", true, false, "Windows or Linux on x64"));
        backends.Add(new Choice(SttBackend.Cpu, "never the GPU, which leaves it to other programs", setting == SttBackend.Cpu, true));
        return backends;
    }

    private static List<Choice> EnginesFor(TtsOptions tts, ModelStore store)
    {
        bool Uses(string name) => tts.Providers.Any(p => Same(p, name));
        var phonon = PhononTextToSpeech.CheckSupported(tts.Phonon) is null;
        var docker = OnPath("docker");
        var endpoint = !string.IsNullOrWhiteSpace(tts.OpenAi.Endpoint);
        return
        [
            new("phonon-server", "Phonon in Docker, starts speaking soonest", Uses("phonon-server"), docker, docker ? null : "Docker"),
            new("phonon", "Phonon without Docker, a little slower to start", Uses("phonon"), phonon && store.HasPhonon, !phonon ? "x64 Windows, or tts.phonon.path" : store.HasPhonon ? null : "download"),
            new("kokoro", "runs on any machine, slowest to start speaking", Uses("kokoro"), store.HasKokoro, store.HasKokoro ? null : "download"),
            new("openai", "an OpenAI-compatible speech server of yours", Uses("openai"), endpoint, endpoint ? null : "tts.openAi.endpoint"),
        ];
    }

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? program + ".exe" : program)));

    internal static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Setting">Its name in config.json.</param>
public sealed record SettingChange(string Setting, string From, string To);

/// <summary>What <c>bspeak model patch</c> prints.</summary>
/// <param name="Changed">What was written to config.json; empty when everything already was as asked.</param>
/// <param name="RestartNeeded">A host is running with the old settings.</param>
/// <param name="Missing">Files the new settings need that are not here yet, as <c>model list</c> names them.</param>
/// <param name="Next">What to do now, with commands in backticks, or null when there is nothing.</param>
public sealed record ModelPatched(IReadOnlyList<SettingChange> Changed, bool RestartNeeded, IReadOnlyList<string> Missing, string? Next, ModelChoices Choices);
