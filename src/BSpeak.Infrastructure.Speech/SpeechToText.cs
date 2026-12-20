using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using BSpeak.Application;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace BSpeak.Infrastructure.Speech;

/// <summary>Cleans a raw transcript: drops Whisper's bracketed annotations and its stock hallucinations on noise.</summary>
public static partial class TranscriptCleaner
{
    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*")]
    private static partial Regex Annotation();

    private static readonly HashSet<string> NoiseOnly =
        ["you", "thank you", "thanks for watching", "thank you for watching", "bye", "the end", "so"];

    public static string Clean(string raw, double audioSeconds)
    {
        var text = Regex.Replace(Annotation().Replace(raw, " "), @"\s+", " ").Trim();
        var normalized = Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}' ]", "").Trim();
        if (normalized.Length == 0) return "";
        if (audioSeconds < 1.5 && NoiseOnly.Contains(normalized)) return "";
        return text;
    }
}

/// <summary>
/// Local Whisper (whisper.cpp through Whisper.net), on the GPU when the <see cref="GpuBackend"/> is here and works,
/// otherwise on the CPU. Whisper.net loads one native library per process, for good: the first instance decides.
/// </summary>
public sealed class WhisperSpeechToText : ISpeechToText, IAsyncDisposable
{
    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="plan">
    /// Where to run, from <see cref="SttBackend.Plan"/>. Without one, whatever Whisper.net finds next to the executable.
    /// </param>
    public WhisperSpeechToText(string modelPath, string language, SttBackendStatus? plan = null, GpuBackend? gpu = null)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("Whisper model is missing. Run: bspeak model pull", modelPath);
        var loadError = new LoadError();
        if (plan is not null && RuntimeOptions.LoadedLibrary is null)
        {
            // Whisper.net takes the folder of LibraryPath and looks for runtimes/vulkan/<runtime> in it. Vulkan is only in
            // the order when the checked backend is to be used, so a stray copy elsewhere is never loaded.
            if (plan.Uses == SttBackend.Vulkan && gpu is not null) RuntimeOptions.LibraryPath = Path.Combine(gpu.Dir, "whisper");
            RuntimeOptions.RuntimeLibraryOrder =
            [
                .. plan.Setting == SttBackend.Auto ? [RuntimeLibrary.Cuda, RuntimeLibrary.Cuda12] : Array.Empty<RuntimeLibrary>(),
                .. plan.Uses == SttBackend.Vulkan ? [RuntimeLibrary.Vulkan] : Array.Empty<RuntimeLibrary>(),
                .. plan.Setting == SttBackend.Auto ? [RuntimeLibrary.CoreML, RuntimeLibrary.OpenVino] : Array.Empty<RuntimeLibrary>(),
                RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx,
            ];
        }

        var useGpu = plan?.Setting != SttBackend.Cpu;
        using (LogProvider.AddLogger(loadError.Read))
        {
            try { (_factory, _processor) = Load(modelPath, language, useGpu); }
            catch (Exception ex) when (useGpu && RuntimeOptions.LoadedLibrary is RuntimeLibrary.Vulkan or RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12)
            {
                // The library loaded but the GPU would not take the model (no memory left on it, for one). The same library runs on the CPU too.
                loadError.Text = ex.Message;
                useGpu = false;
                (_factory, _processor) = Load(modelPath, language, useGpu);
            }
        }
        Backend = plan is null ? null : Actual(plan, gpu, useGpu, loadError.Text);
        _runtime = Backend?.Uses switch
        {
            SttBackend.Cpu when RuntimeOptions.LoadedLibrary is not RuntimeLibrary.CpuNoAvx => "Cpu",
            SttBackend.Metal => "Metal",
            _ => null,
        };
    }

    private static (WhisperFactory, WhisperProcessor) Load(string modelPath, string language, bool useGpu)
    {
        var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = useGpu });
        try
        {
            return (factory, factory.CreateBuilder()
                .WithLanguage(language)
                .WithNoContext()
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 4, 16))
                .Build());
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    /// <summary>What Whisper really runs on, now that it is loaded: the plan, corrected by what the library says.</summary>
    private static SttBackendStatus Actual(SttBackendStatus plan, GpuBackend? gpu, bool useGpu, string? loadError)
    {
        var loaded = RuntimeOptions.LoadedLibrary;
        if (loaded is RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12 && useGpu) return new SttBackendStatus(plan.Setting, SttBackend.Cuda, null, null, null, null);
        var onVulkan = loaded is RuntimeLibrary.Vulkan && gpu is not null;
        var runtime = gpu?.Runtime ?? "";
        var (known, device) = useGpu
            ? GgmlDevices.FirstGpu(onVulkan ? gpu!.LibraryDir : Path.Combine(AppContext.BaseDirectory, "runtimes", runtime))
            : (Known: true, Gpu: null);
        if (onVulkan)
        {
            if (device is not null || !known) return new SttBackendStatus(plan.Setting, SttBackend.Vulkan, device ?? plan.Device, null, null, null);
            return !useGpu ? SttBackend.OnCpu(plan.Setting, SttBackend.LoadFailed, loadError)
                : SttBackend.OnCpu(plan.Setting, SttBackend.NoDevice, "Vulkan has a GPU, but not one Whisper can use");
        }
        // Apple silicon: the standard build carries Metal and uses it unless told not to.
        if (device is not null || (!known && plan.Uses == SttBackend.Metal)) return new SttBackendStatus(plan.Setting, SttBackend.Metal, device, null, null, null);
        if (plan.Uses == SttBackend.Vulkan) return SttBackend.OnCpu(plan.Setting, SttBackend.LoadFailed, loadError);
        return plan.OnCpu ? plan : SttBackend.OnCpu(plan.Setting, SttBackend.NotSupported);
    }

    /// <summary>Where it runs and, on the CPU, why. Null when it was not told where to run.</summary>
    public SttBackendStatus? Backend { get; }

    private static string? _runtime;

    /// <summary>What whisper.cpp runs on (Vulkan, Cuda, Metal, Cpu), once the first model is loaded.</summary>
    public static string Runtime => _runtime ?? RuntimeOptions.LoadedLibrary?.ToString() ?? "unknown";

    /// <summary>Keeps the first reason Whisper.net gives for not loading a library, which it otherwise only logs before trying the next.</summary>
    private sealed class LoadError
    {
        public string? Text;

        public void Read(WhisperLogLevel level, string? message)
        {
            if (Text is not null || message is null) return;
            foreach (var marker in new[] { "Received: ", "Error: " })
                if (message.StartsWith("Couldn't load dependency") || message.StartsWith("Failed to load whisper library"))
                    if (message.IndexOf(marker, StringComparison.Ordinal) is >= 0 and var at) { Text = message[(at + marker.Length)..].Split(". PInvokeError")[0].Trim().TrimEnd('.'); return; }
        }
    }

    public async Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var parts = new List<string>();
            await foreach (var segment in _processor.ProcessAsync(audio16k, ct))
                if (!string.IsNullOrWhiteSpace(segment.Text)) parts.Add(segment.Text.Trim());
            return TranscriptCleaner.Clean(string.Join(" ", parts), audio16k.Length / 16_000.0);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _processor.DisposeAsync();
        _factory.Dispose();
    }
}

/// <summary>Any OpenAI-compatible <c>/v1/audio/transcriptions</c> endpoint (OpenAI, a LiteLLM gateway, faster-whisper-server).</summary>
public sealed class OpenAiSpeechToText(SttOptions options, HttpClient http) : ISpeechToText
{
    public async Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.Endpoint)) throw new InvalidOperationException("stt.endpoint is required for the openai provider.");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(WavAudio.EncodePcm16(audio16k, 16_000));
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "utterance.wav");
        form.Add(new StringContent(options.RemoteModel), "model");
        form.Add(new StringContent(options.Language), "language");
        form.Add(new StringContent("json"), "response_format");

        using var request = new HttpRequestMessage(HttpMethod.Post, options.Endpoint.TrimEnd('/') + "/audio/transcriptions") { Content = form };
        if (!string.IsNullOrEmpty(options.ApiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return TranscriptCleaner.Clean(text, audio16k.Length / 16_000.0);
    }
}
