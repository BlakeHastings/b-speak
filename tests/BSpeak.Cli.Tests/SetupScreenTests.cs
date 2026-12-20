using BSpeak.Cli.Ui;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;

namespace BSpeak.Cli.Tests;

/// <summary>
/// <c>bspeak setup</c> and <c>bspeak selftest</c> at a terminal: a line per model, the self-test as it runs, a short
/// result and a plain ending. Against fakes, so nothing is downloaded, spoken or played.
/// </summary>
[Collection("Processes")]
public sealed class SetupFlowTests
{
    private static readonly Caps Plain = Caps.Plain(80, unicode: false);

    private sealed class Fake
    {
        public readonly StringWriter Out = new();
        public readonly HashSet<string> Here = ["voice activity (Silero)"];
        public Exception? DownloadFails;
        public Exception? TestThrows;
        public SelfTestResult Result = SetupCommand.DemoResult;
        public int Downloads;

        public SetupCommand Command(bool play = false) => new()
        {
            Caps = Plain,
            Output = Out,
            Play = play,
            Models = () =>
            [
                new("voice activity (Silero)", "m/silero", "x", Here.Contains("voice activity (Silero)"), 2L << 20),
                new("text to speech (Phonon 31M English)", "m/phonon", "x", Here.Contains("text to speech (Phonon 31M English)"), Here.Contains("text to speech (Phonon 31M English)") ? 52L << 20 : 0),
            ],
            Download = logger =>
            {
                Downloads++;
                foreach (var file in new[] { "Phonon config.json", "Phonon model.q8.gguf" })
                {
                    logger.LogInformation("[models] downloading {What} to {Path}", file, "m/" + file);
                    logger.LogDebug("[models] {What}: {Bytes} of {Total} bytes", file, 26L << 20, (long?)(26L << 20));
                    if (DownloadFails is { } ex) throw ex;
                    logger.LogInformation("[models] {What} ready", file);
                }
                Here.Add("text to speech (Phonon 31M English)");
                return Task.CompletedTask;
            },
            Test = _ =>
            {
                Progress.Step(SetupScreen.Loading);
                if (TestThrows is { } ex) throw ex;
                Progress.Done(SetupScreen.Loaded);
                return Task.FromResult(Result);
            },
        };
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(Fake fake, Func<SetupCommand, Task<int>> run)
    {
        var err = new StringWriter();
        int code;
        using (Progress.BeginFor(Plain with { Live = true }, err))
            code = await run(fake.Command());
        return (code, fake.Out.ToString(), err.ToString());
    }

    [Fact]
    public async Task Setup_shows_each_model_the_total_and_that_b_speak_is_ready()
    {
        var fake = new Fake();
        var (code, text, err) = await RunAsync(fake, c => c.SetupAsync());
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Setting up b-speak", text);
        Assert.Contains("+ Voice activity                         2 MB  already here", text);
        // Phonon's files are one model, so one line.
        Assert.Single(err.Split('\n'), l => l.Contains("+ Voice: Phonon 31M English"));
        Assert.Contains("52 MB  downloaded in", err);
        Assert.Contains("2 models, 54 MB, all here", text);
        Assert.Contains("Heard    Atlas, please run the tests and tell me what breaks.  + same words", text);
        Assert.Contains("Whisper on the GPU (NVIDIA GeForce RTX 4070, Vulkan)", text);
        Assert.Contains("first sound after 290 ms, a sentence transcribed in 410 ms", text);
        Assert.Contains("b-speak is ready.", text);
        Assert.Contains("bspeak host post", text);
        Assert.Contains("bspeak skill install --claude", text);
        // Paths and sources are for --json.
        Assert.DoesNotContain("m/silero", text + err);
    }

    /// <summary>Fails the test if anything reads it.</summary>
    private sealed class NobodyThere : TextReader
    {
        public override int Peek() => throw new InvalidOperationException("setup read the input");
        public override int Read() => throw new InvalidOperationException("setup read the input");
        public override string? ReadLine() => throw new InvalidOperationException("setup read the input");
    }

    [Fact]
    public async Task Setup_reads_nothing_and_says_what_it_uses_and_how_to_change_it()
    {
        var input = Console.In;
        Console.SetIn(new NobodyThere());
        try
        {
            var (code, text, _) = await RunAsync(new Fake(), c => c.SetupAsync());
            Assert.Equal(ExitCodes.Ok, code);
            Assert.DoesNotContain("press Enter", text);

            var demo = new StringWriter();
            Assert.Equal(ExitCodes.Ok, await SetupCommand.Demo(Plain, fail: false, paced: false, demo).SetupAsync());
            Assert.DoesNotContain("press Enter", demo.ToString());
            Assert.Contains("  Using Whisper small.en (GPU) and Phonon. bspeak model patch changes it.", demo.ToString().ReplaceLineEndings("\n").Split('\n'));
        }
        finally { Console.SetIn(input); }
    }

    [Fact]
    public void What_setup_uses_names_the_model_where_it_runs_and_the_voice()
    {
        ModelFile[] models = [new("speech to text (Whisper large-v3-turbo)", "m", "x", true, 1)];
        var result = SetupCommand.DemoResult;
        Assert.StartsWith("Using Whisper large-v3-turbo (GPU) and Phonon.", SetupScreen.Using(models, result));
        Assert.StartsWith("Using Whisper large-v3-turbo (CPU) and Kokoro.", SetupScreen.Using(models, result with { TtsProvider = "kokoro", SttBackend = SttBackend.OnCpu("cpu", SttBackend.Chosen) }));
        Assert.StartsWith("Using speech to text on an OpenAI-compatible server and Phonon.", SetupScreen.Using([], result with { SttBackend = null }));
    }

    [Fact]
    public async Task Nothing_is_downloaded_when_every_model_is_here()
    {
        var fake = new Fake();
        fake.Here.Add("text to speech (Phonon 31M English)");
        var (code, text, _) = await RunAsync(fake, c => c.SetupAsync());
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(0, fake.Downloads);
        Assert.Contains("+ Voice: Phonon 31M English             52 MB  already here", text);
    }

    [Fact]
    public async Task A_failed_download_names_the_model_the_reason_and_what_to_do()
    {
        var fake = new Fake { DownloadFails = new HttpRequestException(SetupCommand.DemoDownloadError) };
        var (code, text, err) = await RunAsync(fake, c => c.SetupAsync());
        Assert.Equal(ExitCodes.Rule, code);
        Assert.Contains("x Voice: Phonon 31M English", err);
        Assert.Contains("did not download", err);
        Assert.Contains("Voice: Phonon 31M English did not download, so b-speak is not ready yet.", text);
        Assert.Contains("503 (Service Unavailable)", text);
        Assert.Contains("Run bspeak setup again", text);
        Assert.DoesNotContain("Checking that b-speak", text);
    }

    [Fact]
    public async Task Engines_that_do_not_start_say_so_and_what_to_try()
    {
        var fake = new Fake { TestThrows = new InvalidOperationException("No text to speech provider could start: kokoro: boom") };
        fake.Here.Add("text to speech (Phonon 31M English)");
        var (code, text, err) = await RunAsync(fake, c => c.SelfTestAsync());
        Assert.Equal(ExitCodes.Rule, code);
        Assert.Contains("Checking b-speak", text);
        Assert.Contains("x Loading the speech engines", err);
        Assert.Contains("The speech engines did not start", text);
        Assert.Contains("kokoro: boom", text);
        Assert.Contains("libgomp1", text);
    }

    [Fact]
    public async Task Hearing_different_words_is_a_failure_with_what_was_heard()
    {
        var fake = new Fake { Result = SetupCommand.DemoResult with { Ok = false, Heard = " Alice, please run the test." } };
        var (code, text, _) = await RunAsync(fake, c => c.SelfTestAsync());
        Assert.Equal(ExitCodes.Rule, code);
        Assert.Contains("Heard    Alice, please run the test.  x different", text);
        Assert.Contains("heard different words than it said", text);
        Assert.Contains("bspeak selftest --play", text);
        Assert.DoesNotContain("b-speak is ready", text);
    }

    [Fact]
    public async Task Play_says_it_will_use_the_speakers()
    {
        var fake = new Fake();
        await RunAsync(fake, _ => fake.Command(play: true).SelfTestAsync());
        Assert.Contains("through your speakers", fake.Out.ToString());
    }

    [Fact]
    public async Task The_demo_plays_through_without_touching_anything()
    {
        var ok = new StringWriter();
        Assert.Equal(ExitCodes.Ok, await SetupCommand.Demo(Plain, fail: false, paced: false, ok).SetupAsync());
        Assert.Contains("7 models, 913 MB, all here", ok.ToString());
        var failed = new StringWriter();
        Assert.Equal(ExitCodes.Rule, await SetupCommand.Demo(Plain, fail: true, paced: false, failed).SetupAsync());
        Assert.Contains("Voice: Kokoro fp32 did not download", failed.ToString());
    }

    [Theory]
    [InlineData("voice activity (Silero)", "Voice activity")]
    [InlineData("speech to text (Whisper small.en)", "Speech to text: Whisper small.en")]
    [InlineData("text to speech runner (Gradium ptts 0.7.1)", "Voice runner: Gradium ptts 0.7.1")]
    [InlineData("text to speech (Phonon 31M English)", "Voice: Phonon 31M English")]
    [InlineData("text to speech (Kokoro fp32)", "Voice: Kokoro fp32")]
    [InlineData("end of turn (Smart Turn v3.2)", "End of turn: Smart Turn v3.2")]
    [InlineData("GPU backend (Whisper Vulkan 1.9.1)", "GPU backend: Whisper Vulkan 1.9.1")]
    [InlineData("something new", "Something new")]
    public void Models_have_plain_names(string listed, string plain) => Assert.Equal(plain, SetupScreen.PlainName(listed));

    [Theory]
    [InlineData("Silero VAD", "Voice activity")]
    [InlineData("Whisper small.en", "Speech to text: Whisper small.en")]
    [InlineData("Phonon tokenizer.json", "Voice: Phonon 31M English")]
    [InlineData("Gradium ptts 0.7.1", "Voice runner: Gradium ptts 0.7.1")]
    [InlineData("GPU backend", "GPU backend: Whisper Vulkan 1.9.1")]
    [InlineData("Kokoro fp32", "Voice: Kokoro fp32")]
    [InlineData("Smart Turn v3.2", "End of turn: Smart Turn v3.2")]
    public void Downloads_have_the_same_plain_names(string logged, string plain) => Assert.Equal(plain, SetupScreen.PlainDownload(logged));

    [Theory]
    [InlineData("Vulkan", "Whisper on the GPU (Vulkan)")]
    [InlineData("Cuda", "Whisper on the GPU (CUDA)")]
    [InlineData("Cpu", "Whisper on the CPU")]
    [InlineData("CpuNoAvx", "Whisper on the CPU")]
    [InlineData(null, "speech to text on an OpenAI-compatible server")]
    public void Says_where_speech_to_text_ran(string? runtime, string text) => Assert.Equal(text, SetupScreen.HearingText(runtime));

    [Fact]
    public void Every_screen_fits_80_columns()
    {
        var caps = new Caps(ColorDepth.TrueColor, true, true, 80);
        var long_ = SetupCommand.DemoResult with
        {
            Ok = false,
            Heard = "Atlas, please run the tests and tell me what breaks, and then tell me again, louder, twice over.",
            TtsSkipped = ["phonon-server: the server did not start within 20 seconds (ptts-openai-server exited with code 1)"],
        };
        var screens = new List<Line>();
        screens.AddRange(SetupScreen.Header(caps, play: true));
        screens.AddRange(SetupScreen.SelfTestHeader(caps, play: true));
        screens.Add(SetupScreen.Present(caps, "Speech to text: Whisper large-v3-turbo", 1_550L << 20));
        screens.Add(SetupScreen.Downloaded(caps, "Voice runner: Gradium ptts 0.7.1", 41L << 20, TimeSpan.FromSeconds(83)));
        screens.Add(SetupScreen.DownloadFailed(caps, "Voice: Kokoro fp32"));
        screens.Add(SetupScreen.Total(6, 5, 878L << 20));
        screens.AddRange(SetupScreen.Result(caps, SetupCommand.DemoResult));
        screens.AddRange(SetupScreen.Result(caps, long_));
        screens.AddRange(SetupScreen.Ready(caps));
        screens.AddRange(SetupScreen.DownloadFailure(caps, "Voice runner: Gradium ptts 0.7.1", "The Gradium ptts 0.7.1 download failed its checksum (3f2a9c81d0b4e6f1a7c23f2a9c81d0b4e6f1a7c23f2a9c81d0b4e6f1a7c2)."));
        screens.AddRange(SetupScreen.EngineFailure(caps, "No text to speech provider could start: phonon-server: did not start; phonon: needs Windows; kokoro: the model file is damaged."));
        screens.AddRange(SetupScreen.HeardFailure(caps, long_));
        screens.AddRange(SetupScreen.HeardFailure(caps, long_ with { Heard = "" }));
        Assert.All(screens, l => Assert.True(l.Width <= 80, l.Plain));
    }
}
