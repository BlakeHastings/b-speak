using System.Diagnostics;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Cli;

/// <summary>
/// <c>bspeak setup</c> and <c>bspeak selftest</c> for a person at a terminal: what setup does, a line per model, the
/// self-test as it runs, a short result and a plain ending. Piped or with --json the commands keep their JSON
/// (<c>Cli.SetupAsync</c> and <see cref="SelfTest.RunAsync"/>), so agents see no change.
/// </summary>
/// <remarks>Every outside effect is a seam, so tests and <c>--demo</c> run the same flow against fakes.</remarks>
public sealed class SetupCommand
{
    public required Caps Caps { get; init; }

    /// <summary>The models the configured engines use, and whether each is here.</summary>
    public required Func<IReadOnlyList<ModelFile>> Models { get; init; }

    /// <summary>Downloads whatever is missing, reporting each file through the logger as the model store does.</summary>
    public required Func<ILogger, Task> Download { get; init; }

    /// <summary>Runs the self-test, reporting its steps as progress lines, and downloads through the logger.</summary>
    public required Func<ILogger, Task<SelfTestResult>> Test { get; init; }

    /// <summary>Asks which models and backend to use, and writes the answers. Null when there is nobody to ask.</summary>
    public Func<Task<IReadOnlyList<SettingChange>>>? Choose { get; init; }

    /// <summary>The self-test also plays the sentence through the speakers.</summary>
    public bool Play { get; init; }

    /// <summary>Where the screens go. Console.Out by default, looked up at each write, since progress wraps it.</summary>
    public TextWriter? Output { get; init; }

    private TextWriter Out => Output ?? Console.Out;

    /// <summary>A person is at a terminal and did not ask for JSON: show the themed screens.</summary>
    public static bool ForPerson(Args args) => UpdateCommand.ForPerson(args);

    /// <summary>The real thing, against this machine's profile.</summary>
    /// <param name="ask">Offer the choice of models and backend first.</param>
    public static SetupCommand ForThisMachine(bool play, string? provider = null, bool ask = false)
    {
        // The config is read again at each step: the answers change it.
        static ModelStore Store(ILogger logger)
        {
            var config = Profile.LoadConfig();
            return new ModelStore(Profile.ModelsDir, config.Stt, config.Tts, logger, config.Turn);
        }
        return new SetupCommand
        {
            Caps = Term.Out,
            Play = play,
            Choose = ask ? async () =>
            {
                var now = await ModelCommand.ChoicesAsync();
                return ModelCommand.Apply(now, new Picker(Term.Out).Ask(now));
            } : null,
            Models = () => Store(NullLogger.Instance).List(),
            Download = logger => Store(logger).EnsureAsync(),
            Test = logger => SelfTest.MeasureAsync(play, provider, logger),
        };
    }

    /// <summary>The models, then the self-test.</summary>
    public async Task<int> SetupAsync()
    {
        Print(SetupScreen.Header(Caps, Play));
        if (Choose is not null)
        {
            Print(SetupScreen.ChooseIntro(Caps));
            var changed = await Choose();
            if (changed.Count > 0) Print([new Line(), Layout.Done(Caps, "Saved in config.json."), .. ModelScreen.Changes(Caps, changed)]);
        }
        Print([new Line()]);

        var before = Models();
        foreach (var model in before.Where(m => m.Present)) Print([SetupScreen.Present(Caps, SetupScreen.PlainName(model.Name), model.Bytes)]);
        if (before.Any(m => !m.Present))
        {
            var downloads = new Downloads();
            Exception? failure = null;
            using (Progress.Begin())
            {
                try
                {
                    await Download(downloads);
                    downloads.Finish();
                }
                catch (Exception ex)
                {
                    failure = ex;
                    downloads.Fail();
                }
            }
            if (failure is not null)
            {
                Print([new Line(), .. SetupScreen.DownloadFailure(Caps, downloads.Current, failure.Message)]);
                return ExitCodes.Rule;
            }
        }
        var after = Models();
        Print([SetupScreen.Total(after.Count, after.Count(m => m.Present), after.Sum(m => m.Bytes)), new Line(), SetupScreen.SelfTestHeading()]);
        return await TestAsync();
    }

    /// <summary>The self-test on its own.</summary>
    public async Task<int> SelfTestAsync()
    {
        Print([.. SetupScreen.SelfTestHeader(Caps, Play), new Line()]);
        return await TestAsync();
    }

    private async Task<int> TestAsync()
    {
        SelfTestResult result;
        var downloads = new Downloads();
        using (Progress.Begin())
        {
            try
            {
                result = await Test(downloads);
            }
            catch (Exception ex)
            {
                // A download that broke is named; anything else is an engine that did not start.
                if (downloads.Active) downloads.Fail();
                else Progress.Failed();
                Print([new Line(), .. downloads.Active ? SetupScreen.DownloadFailure(Caps, downloads.Current, ex.Message) : SetupScreen.EngineFailure(Caps, ex.Message)]);
                return ExitCodes.Rule;
            }
        }
        Print([new Line(), .. SetupScreen.Result(Caps, result), .. SetupScreen.Backend(Caps, result), new Line()]);
        Print(result.Ok ? SetupScreen.Ready(Caps) : SetupScreen.HeardFailure(Caps, result));
        return result.Ok ? ExitCodes.Ok : ExitCodes.Rule;
    }

    private void Print(IEnumerable<Line> lines)
    {
        foreach (var line in lines) Out.WriteLine(Ansi.Render(line, Caps).TrimEnd());
        Out.Flush();
    }

    /// <summary>
    /// Turns the model store's log into progress: a line per model with a waveform bar while it downloads, then a
    /// tick with its size. A model made of several files (Phonon) is one line. Warnings stay on screen.
    /// </summary>
    private sealed class Downloads : ILogger
    {
        private readonly Stopwatch _clock = new();
        private long _finished;
        private long _bytes;

        /// <summary>The model downloading now, or the last one, until it is ticked off.</summary>
        public string? Current { get; private set; }

        /// <summary>A file is downloading now: started and not yet ready.</summary>
        public bool Active { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            object? Value(string key) => values.FirstOrDefault(v => v.Key == key).Value;
            var format = Value("{OriginalFormat}") as string ?? "";

            if (format.StartsWith("[models] downloading"))
            {
                var model = SetupScreen.PlainDownload(Value("What")?.ToString() ?? "");
                if (model != Current)
                {
                    Finish();
                    Current = model;
                    _finished = 0;
                    _clock.Restart();
                    // The model is the label: the bar, the sizes and the speed say it is downloading.
                    Progress.Step(model);
                    Progress.Detail("downloading");
                }
                _bytes = 0;
                Active = true;
            }
            else if (format.EndsWith("{What} ready")) { _finished += _bytes; _bytes = 0; Active = false; }
            else if (Value("Bytes") is long bytes)
            {
                _bytes = bytes;
                Progress.Bytes(bytes, Value("Total") as long?);
            }
            else if (logLevel >= LogLevel.Warning)
            {
                // The GPU backend is optional: its download failing is a cross and a warning, and setup goes on.
                if (Active && Value("What") as string == GpuBackend.What)
                {
                    Fail();
                    Current = null;
                    Active = false;
                }
                Progress.Warn(Strip(formatter(state, exception)));
            }
            else if (logLevel == LogLevel.Information && !format.StartsWith("[models]")) Progress.Detail(Strip(formatter(state, exception)));
        }

        /// <summary>Ticks off the model downloaded last.</summary>
        public void Finish()
        {
            if (Current is null) return;
            Progress.Done(SetupScreen.Pad(Current), SetupScreen.Note(_finished + _bytes, $"downloaded in {SetupScreen.Took(_clock.Elapsed)}"));
            Current = null;
        }

        /// <summary>Marks the model downloading now as failed; the reason goes in the ending.</summary>
        public void Fail()
        {
            if (Current is null) return;
            Progress.Failed(SetupScreen.Pad(Current), SetupScreen.Note(0, "did not download"));
        }

        // "[models] Whisper base: 50 MB" reads as "Whisper base: 50 MB".
        private static string Strip(string message) =>
            message.StartsWith('[') && message.IndexOf("] ", StringComparison.Ordinal) is > 0 and var end ? message[(end + 2)..] : message;
    }

    // ---- the demo: the same flow, against fake models and a fake self-test, touching nothing ----

    /// <summary>
    /// <c>bspeak setup --demo</c>: a scripted setup of about fifteen seconds. The questions answer themselves with Enter. Two models are here, the GPU backend and the rest download, and the
    /// self-test passes. Nothing is downloaded, played or written. <c>--fail</c> fails a download instead.
    /// </summary>
    public static Task<int> DemoAsync(bool fail) => Demo(Term.Out, fail, Progress.Interactive).SetupAsync();

    /// <summary>The demo's models: name as the store lists it, the name it logs while downloading, size, and whether it is here at the start.</summary>
    public static readonly IReadOnlyList<(string Name, string[] Files, long Bytes, bool Present)> DemoModels =
    [
        ("voice activity (Silero)", ["Silero VAD"], 2L << 20, true),
        ("speech to text (Whisper small.en)", ["Whisper small.en"], 465L << 20, true),
        ($"GPU backend (Whisper Vulkan {GpuBackendPackage.Current.Version})", [GpuBackend.What], 57L << 20, false),
        ("text to speech (Phonon 31M English)", ["Phonon config.json", "Phonon model.q8.gguf"], 52L << 20, false),
        ("text to speech runner (Gradium ptts 0.7.1)", ["Gradium ptts 0.7.1"], 41L << 20, false),
        ("text to speech (Kokoro fp32)", ["Kokoro fp32"], 310L << 20, false),
        ("end of turn (Smart Turn v3.2)", ["Smart Turn v3.2"], 8L << 20, false),
    ];

    public const string DemoDownloadError = "Response status code does not indicate success: 503 (Service Unavailable).";

    /// <summary>The demo's self-test result: it heard what it said, on the GPU.</summary>
    public static readonly SelfTestResult DemoResult = new(
        Ok: true, Said: "Atlas, please run the tests and tell me what breaks.", Heard: " Atlas, please run the tests and tell me what breaks.",
        Voice: "Miles", SpeechSeconds: 3.42, VoiceDetected: true, TurnDetected: true,
        LoadMs: 3120, FirstTtsMs: 2210, TtsMs: 640, ShortTtsMs: 180, FirstAudioMs: 290, FirstSttMs: 1240, SttMs: 410,
        WhisperRuntime: "Vulkan", TtsProvider: "phonon-server", TtsSkipped: [], Played: false,
        SttBackend: new SttBackendStatus(SttBackend.Auto, SttBackend.Vulkan, "NVIDIA GeForce RTX 4070", null, null, null));

    /// <summary>The demo's choices, for a machine with a GPU and without Docker.</summary>
    public static ModelChoices DemoChoices(bool backendHere) => new("whisper", "small.en",
        [
            new("tiny.en", "fastest, gets the most words wrong", false, false, "download", 74),
            new("base.en", "quick even on a CPU, some words wrong", false, false, "download", 141),
            new("small.en", "good; quick on a GPU, seconds on a CPU", true, true, null, 465),
            new("medium.en", "better with accents and noise, for a GPU", false, false, "download", 1462),
            new("large-v3-turbo", "nearly the best, for a GPU", false, true, null, 1549),
            new("large-v3", "the best and the slowest, for a strong GPU", false, false, "download", 2951),
        ],
        SttBackend.Auto, backendHere ? DemoResult.SttBackend : SttBackend.OnCpu(SttBackend.Auto, SttBackend.NotDownloaded), false,
        [
            new(SttBackend.Auto, "the GPU when there is one, else the CPU", true, true),
            new(SttBackend.Vulkan, "as auto, but downloads the backend even with no GPU", false, backendHere, backendHere ? null : "download", 35),
            new(SttBackend.Cpu, "never the GPU, which leaves it to other programs", false, true),
        ],
        ["phonon-server", "phonon", "kokoro"],
        [
            new("phonon-server", "Phonon in Docker, starts speaking soonest", true, false, "Docker"),
            new("phonon", "Phonon without Docker, a little slower to start", true, backendHere, backendHere ? null : "download"),
            new("kokoro", "runs on any machine, slowest to start speaking", true, backendHere, backendHere ? null : "download"),
            new("openai", "an OpenAI-compatible speech server of yours", false, false, "tts.openAi.endpoint"),
        ]);

    public static SetupCommand Demo(Caps caps, bool fail, bool paced, TextWriter? output = null)
    {
        async Task Wait(double seconds) { if (paced) await Task.Delay(TimeSpan.FromSeconds(seconds)); }
        var here = DemoModels.Where(m => m.Present).Select(m => m.Name).ToHashSet();
        return new SetupCommand
        {
            Caps = caps,
            Output = output,
            Choose = () =>
            {
                new Picker(caps, output, () =>
                {
                    if (paced) Thread.Sleep(1500);
                    (output ?? Console.Out).WriteLine(); // the Enter a person would press
                    return "";
                }).Ask(DemoChoices(backendHere: false));
                return Task.FromResult<IReadOnlyList<SettingChange>>([]);
            },
            Models = () => [.. DemoModels.Select(m => new ModelFile(m.Name, $"models/{m.Files[^1]}", "demo", here.Contains(m.Name), here.Contains(m.Name) ? m.Bytes : 0))],
            Download = async logger =>
            {
                foreach (var model in DemoModels.Where(m => !here.Contains(m.Name)))
                {
                    for (var f = 0; f < model.Files.Length; f++)
                    {
                        var what = model.Files[f];
                        // A small file first, then the big one, as Phonon's config and checkpoint are.
                        var total = model.Files.Length > 1 && f == 0 ? 2L << 10 : model.Bytes - (model.Files.Length > 1 ? 2L << 10 : 0);
                        logger.LogInformation("[models] downloading {What} to {Path}", what, $"models/{what}");
                        var clock = Stopwatch.StartNew();
                        var seconds = Math.Clamp(total / (double)(120L << 20), 0.3, 2.6);
                        for (var done = 0L; done < total;)
                        {
                            await Wait(0.09);
                            done = paced ? Math.Min(total, (long)(total * Math.Pow(clock.Elapsed.TotalSeconds / seconds, 1.08))) : total;
                            if (fail && model.Name.Contains("Kokoro") && done > total * 0.4)
                            {
                                logger.LogDebug("[models] {What}: {Bytes} of {Total} bytes", what, (long)(total * 0.4), total);
                                await Wait(0.8);
                                throw new HttpRequestException(DemoDownloadError);
                            }
                            logger.LogDebug("[models] {What}: {Bytes} of {Total} bytes", what, done, (long?)total);
                        }
                        logger.LogInformation("[models] {What} ready", what);
                    }
                    here.Add(model.Name);
                }
            },
            Test = async _ =>
            {
                Progress.Step(SetupScreen.Loading);
                await Wait(1.6);
                Progress.Done(SetupScreen.Loaded);
                Progress.Step(SetupScreen.Speaking);
                Progress.Detail("phonon-server");
                await Wait(1.4);
                Progress.Done(SetupScreen.Spoke);
                Progress.Step(SetupScreen.Hearing);
                await Wait(1.1);
                Progress.Done(SetupScreen.Heard);
                return DemoResult;
            },
        };
    }
}
