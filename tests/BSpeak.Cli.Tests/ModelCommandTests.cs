using System.Text.Json;
using System.Text.Json.Nodes;
using BSpeak.Cli.Tui;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging;

namespace BSpeak.Cli.Tests;

/// <summary><c>model get</c>, <c>model patch</c>, the questions, and where the screens say speech to text runs.</summary>
public sealed class ModelCommandTests
{
    private static readonly Caps Plain = Caps.Plain();
    private static readonly SttBackendStatus Gpu = new(SttBackend.Auto, SttBackend.Vulkan, "Test GPU", null, null, null);
    private static readonly SttBackendStatus NoBackend = SttBackend.OnCpu(SttBackend.Auto, SttBackend.NotDownloaded);
    private static readonly SttBackendStatus Chosen = SttBackend.OnCpu(SttBackend.Cpu, SttBackend.Chosen);

    private static ModelChoices Choices(SttBackendStatus? now = null, string provider = "whisper") => new(
        provider, "small.en",
        [new("base.en", "quick", false, false, "download", 141), new("small.en", "good", true, true, null, 465)],
        "auto", now ?? Gpu, false,
        [new("auto", "the GPU when there is one", true, true), new("cpu", "never the GPU", false, true)],
        ["phonon", "kokoro"],
        [new("phonon", "Phonon", true, false, "download"), new("kokoro", "runs anywhere", true, true), new("openai", "yours", false, false, "tts.openAi.endpoint")]);

    private static string Text(IEnumerable<Line> lines) => string.Join("\n", lines.Select(l => l.Plain.TrimEnd()));

    private static (Wanted Wanted, string Screen) Ask(ModelChoices choices, params string?[] answers)
    {
        var queue = new Queue<string?>(answers);
        var output = new StringWriter();
        var wanted = new Picker(Plain, output, () => queue.Count > 0 ? queue.Dequeue() : null).Ask(choices);
        return (wanted, output.ToString());
    }

    // ---- the questions ----

    [Fact]
    public void Enter_through_every_question_changes_nothing()
    {
        Assert.True(Ask(Choices(), "", "", "").Wanted.Nothing);
        Assert.True(Ask(Choices()).Wanted.Nothing); // and so does the end of the input
    }

    [Fact]
    public void A_number_or_a_name_picks_and_the_other_voices_stay_behind_the_first()
    {
        var (wanted, screen) = Ask(Choices(), "1", "CPU", "2");
        Assert.Equal(("base.en", "cpu"), (wanted.Model, wanted.Backend));
        Assert.Equal(["kokoro", "phonon"], wanted.Voices!);
        Assert.Contains("Pick 1-2, or press Enter for small.en: ", screen);
        Assert.Contains("Will run on the GPU (Test GPU, Vulkan).", screen);
    }

    [Fact]
    public void Asks_again_after_an_answer_it_cannot_use()
    {
        var (wanted, screen) = Ask(Choices(), "9", "big", "1", "", "");
        Assert.Equal("base.en", wanted.Model);
        Assert.Equal(2, screen.Split("Type a number from 1 to 2").Length - 1);
    }

    [Fact]
    public void Asks_nothing_about_a_model_or_backend_that_does_not_apply()
    {
        var remote = Ask(Choices(provider: "openai"), "2").Wanted;
        Assert.Equal((null, null, "kokoro"), (remote.Model, remote.Backend, remote.Voices![0]));
        Assert.DoesNotContain("Where it runs", Ask(Choices(SttBackend.OnCpu("auto", SttBackend.NotSupported)), "", "").Screen);
    }

    [Theory]
    [InlineData(true, "", "", true)]
    [InlineData(false, "", "", false)] // piped
    [InlineData(true, "--json", "", false)]
    [InlineData(true, "--yes", "", false)]
    [InlineData(true, "", "CLAUDECODE", false)]
    [InlineData(true, "", "CI", false)]
    [InlineData(true, "", "BSPEAK_AS", false)]
    public void Asks_only_a_person_at_a_terminal(bool terminal, string flag, string variable, bool asks) =>
        Assert.Equal(asks, Picker.CanAsk(Args.Parse(flag == "" ? ["setup"] : ["setup", flag]), terminal, name => name == variable ? "1" : null));

    // ---- the options ----

    [Fact]
    public void Options_are_checked_before_anything_is_written()
    {
        var wanted = ModelCommand.Parse(Args.Parse(["model", "patch", "--stt", "Base.en", "--backend", "CPU", "--tts", "kokoro, phonon,kokoro"]));
        Assert.Equal(("base.en", "cpu"), (wanted.Model, wanted.Backend));
        Assert.Equal(["kokoro", "phonon"], wanted.Voices!);
        Assert.True(ModelCommand.Parse(Args.Parse(["model", "patch"])).Nothing);
        foreach (var bad in new[] { new[] { "--stt", "huge" }, ["--backend", "cuda"], ["--tts", "espeak"], ["--tts", ","] })
            Assert.Throws<UsageException>(() => ModelCommand.Parse(Args.Parse(["model", "patch", .. bad])));
    }

    // ---- where it runs, on every screen ----

    [Fact]
    public void The_screen_marks_what_is_in_use_and_what_needs_a_download()
    {
        var text = Text(ModelScreen.Choices(Plain, Choices()));
        Assert.Contains("○  base.en   quick  download 141 MB", text);
        Assert.Contains("●  small.en  good  in use", text);
        Assert.Contains("tried first, needs a download", text);
        Assert.Contains("tried second", text);
        Assert.Contains("needs tts.openAi.endpoint", text);
        Assert.Contains("Will run on the GPU (Test GPU, Vulkan).", text);
    }

    [Fact]
    public void The_cpu_is_explained_only_when_nobody_chose_it()
    {
        var host = JsonNode.Parse("""{ "version": "1", "audio": { "state": "ready", "stt": "whisper small.en on Cpu" }, "room": {}, "network": {} }""")!;
        string Host(SttBackendStatus? status)
        {
            host["audio"]!["sttBackend"] = JsonSerializer.SerializeToNode(status, Json.Options.Info<SttBackendStatus?>());
            return Text(Screens.Host(Plain, host, null, DateTimeOffset.Now));
        }
        var screens = new Func<SttBackendStatus, string>[]
        {
            Host,
            s => Text(Screens.Models(Plain, [new("x", true, 1)], "m", s)),
            s => Text(ModelScreen.Choices(Plain, Choices(s))),
            s => Text([.. SetupScreen.Result(Plain, SetupCommand.DemoResult with { SttBackend = s }), .. SetupScreen.Backend(Plain, SetupCommand.DemoResult with { SttBackend = s })]),
        };
        Assert.All(screens, screen =>
        {
            Assert.Contains("on the GPU (Test GPU, Vulkan)", screen(Gpu));
            Assert.DoesNotContain("not downloaded", screen(Gpu));
            Assert.Contains("The GPU backend is not downloaded", screen(NoBackend));
            Assert.Contains("bspeak model pull", screen(NoBackend));
            Assert.Contains("on the CPU", screen(Chosen));
            Assert.DoesNotContain("slower than a GPU", screen(Chosen));
        });
        Assert.Contains("Hears with   whisper small.en on Cpu\n", Host(null));
        Assert.Contains("Hears with   whisper small.en, on the CPU\n", Host(Chosen));
    }

    [Fact]
    public void The_room_view_says_it_in_one_line()
    {
        var screen = new RoomScreen { Zone = TimeZoneInfo.Utc };
        string Render(SttBackendStatus status)
        {
            var host = new JsonObject { ["audio"] = new JsonObject { ["state"] = "ready", ["sttBackend"] = JsonSerializer.SerializeToNode(status, Json.Options.Info<SttBackendStatus>()) } };
            using var doc = JsonDocument.Parse(host.ToJsonString());
            screen.Sync(doc.RootElement);
            return Text(screen.Render(DateTimeOffset.UnixEpoch, 90, 20));
        }
        Assert.Contains("hearing on the GPU", Render(Gpu));
        Assert.Contains("! The GPU backend is not downloaded. What to do: bspeak host get", Render(NoBackend));
        Assert.Contains("! The GPU backend did not download. What to do: bspeak host get", Render(SttBackend.OnCpu("auto", SttBackend.DownloadFailed, "No such host is known.")));
        Assert.Contains("hearing on the CPU", Render(Chosen));
        Assert.DoesNotContain("What to do", Render(Chosen));
    }

    [Fact]
    public void Every_reason_fits_the_screens()
    {
        var caps = Plain with { Width = 80 };
        string[] reasons = [SttBackend.NotDownloaded, SttBackend.Damaged, SttBackend.DownloadFailed, SttBackend.Downloading, SttBackend.Restart, SttBackend.LoadFailed, SttBackend.NoDevice];
        foreach (var why in reasons)
        {
            var status = SttBackend.OnCpu("auto", why, why is SttBackend.DownloadFailed or SttBackend.LoadFailed ? "No such host is known. (api.nuget.org:443)" : null);
            Assert.True(status.Unexpected);
            Assert.NotNull(status.Fix);
            Assert.All([.. ModelScreen.Choices(caps, Choices(status)), .. Screens.Models(caps, [new("x", true, 1)], "m", status)], l => Assert.True(l.Width <= 80, l.Plain));
        }
        var patched = new ModelPatched([new("tts.providers", "phonon-server, phonon, kokoro", "kokoro, phonon-server, phonon")], true, ["GPU backend (Whisper Vulkan 1.9.1)"], "Restart: `bspeak host delete`.", Choices());
        Assert.All(ModelScreen.Patched(caps, patched), l => Assert.True(l.Width <= 80, l.Plain));
    }
}

/// <summary>The GPU backend is optional, so setup carries on without it and says so.</summary>
[Collection("Processes")]
public sealed class SetupWithoutTheBackendTests
{
    [Fact]
    public async Task A_backend_that_does_not_download_is_a_warning_and_setup_goes_on()
    {
        var plain = Caps.Plain(80, unicode: false);
        var output = new StringWriter();
        var err = new StringWriter();
        var order = new List<string>();
        var command = new SetupCommand
        {
            Caps = plain,
            Output = output,
            Choose = () => { order.Add("choose"); return Task.FromResult<IReadOnlyList<SettingChange>>([new("stt.model", "small.en", "base.en")]); },
            Models = () => { order.Add("models"); return [new("voice activity (Silero)", "m", "x", true, 2L << 20), new("GPU backend (Whisper Vulkan 1.9.1)", "g", "x", false, 0)]; },
            Download = logger =>
            {
                logger.LogInformation("[models] downloading {What} to {Path}", GpuBackend.What, "g");
                logger.LogWarning("[models] {What} did not download: {Error}. Speech to text runs on the CPU until it does", GpuBackend.What, "no network");
                return Task.CompletedTask;
            },
            Test = _ => Task.FromResult(SetupCommand.DemoResult with { WhisperRuntime = "Cpu", SttBackend = SttBackend.OnCpu("auto", SttBackend.NotDownloaded) }),
        };
        int code;
        using (Progress.BeginFor(plain with { Live = true }, err)) code = await command.SetupAsync();

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(["choose", "models"], order.Take(2)); // the answers decide what is downloaded
        Assert.Contains("base.en (was small.en)", output.ToString());
        Assert.Contains("x GPU backend: Whisper Vulkan 1.9.1", err.ToString());
        Assert.DoesNotContain("+ GPU backend", err.ToString());
        Assert.Contains("no network", err.ToString());
        Assert.Contains("1 missing", output.ToString());
        Assert.Contains("The GPU backend is not downloaded.", output.ToString());
        Assert.Contains("b-speak is ready.", output.ToString());
    }
}
