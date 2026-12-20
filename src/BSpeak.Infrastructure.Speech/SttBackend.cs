using System.Text.Json.Serialization;

namespace BSpeak.Infrastructure.Speech;

/// <summary>Where local speech to text runs, and when that is the CPU, why and what to do about it.</summary>
/// <param name="Setting">stt.backend as it applies: auto, vulkan or cpu.</param>
/// <param name="Uses">vulkan, metal, cuda, or cpu: what Whisper really runs on, or will when it has not loaded yet.</param>
/// <param name="Device">The GPU's name, when one is in use and it is known.</param>
/// <param name="Why">On the CPU, a code for the reason: see <see cref="SttBackend"/>. Null on a GPU.</param>
/// <param name="Detail">The same reason as a sentence.</param>
/// <param name="Fix">What to do about it, as a sentence with its command in backticks, or null when there is nothing to do.</param>
public sealed record SttBackendStatus(string Setting, string Uses, string? Device, string? Why, string? Detail, string? Fix)
{
    [JsonIgnore]
    public bool OnCpu => Uses == SttBackend.Cpu;

    /// <summary>
    /// Worth telling someone: the CPU is in use although they did not choose it and this platform could do better.
    /// </summary>
    [JsonIgnore]
    public bool Unexpected => OnCpu && Why is not (SttBackend.Chosen or SttBackend.NotSupported);
}

/// <summary>
/// Decides whether local Whisper may use the GPU backend, and says why when it may not. Nothing here ever stops
/// speech to text from starting: every answer ends in a working backend, the CPU at worst.
/// </summary>
public static class SttBackend
{
    // stt.backend
    public const string Auto = "auto", Vulkan = "vulkan", Cpu = "cpu";
    public static readonly IReadOnlyList<string> Settings = [Auto, Vulkan, Cpu];

    // What it can run on besides those.
    public const string Metal = "metal", Cuda = "cuda";

    // Why it is on the CPU.
    public const string Chosen = "chosen", NotSupported = "not-supported", NoDevice = "no-device", NotDownloaded = "not-downloaded",
        Damaged = "damaged", DownloadFailed = "download-failed", Downloading = "downloading", Restart = "restart-needed", LoadFailed = "load-failed";

    /// <summary>The backend a setting names; anything unknown counts as auto, so a typo never costs the GPU.</summary>
    public static string Normalize(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        Vulkan => Vulkan,
        Cpu => Cpu,
        _ => Auto,
    };

    public static bool IsLocal(SttOptions stt) => !stt.Provider.Equals("openai", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the GPU backend should be downloaded. <c>auto</c> asks only where Vulkan offers a GPU, so a machine
    /// without one downloads nothing it cannot use; <c>vulkan</c> downloads it anyway, for a driver still to come.
    /// </summary>
    public static bool Wants(SttOptions stt, GpuBackend gpu, VulkanDevices? devices = null) =>
        IsLocal(stt) && gpu.Supported && Normalize(stt.Backend) switch
        {
            Cpu => false,
            Vulkan => true,
            _ => (devices ?? VulkanProbe.Devices).Gpus.Any(),
        };

    /// <summary>What speech to text will run on, judged before anything loads. Null when speech to text is remote.</summary>
    /// <param name="devices">The machine's Vulkan devices; asked when not given.</param>
    public static SttBackendStatus? Plan(SttOptions stt, GpuBackend gpu, VulkanDevices? devices = null)
    {
        if (!IsLocal(stt)) return null;
        var setting = Normalize(stt.Backend);
        if (setting == Cpu) return OnCpu(setting, Chosen);
        if (!gpu.Supported)
            // The only GPU b-speak can use elsewhere is Apple's, which the standard build for Apple silicon includes.
            return gpu.Runtime == "macos-arm64" ? new SttBackendStatus(setting, Metal, null, null, null, null) : OnCpu(setting, NotSupported);
        devices ??= VulkanProbe.Devices;
        if (!devices.Gpus.Any())
            return OnCpu(setting, NoDevice, !devices.Loader ? "No Vulkan driver was found"
                : devices.Devices.FirstOrDefault() is { } software ? $"The only Vulkan device is {software.Name}, which is software running on the CPU"
                : "Vulkan found no GPU");
        return gpu.Check() switch
        {
            GpuBackendState.Ready => new SttBackendStatus(setting, Vulkan, devices.Gpus.First().Name, null, null, null),
            GpuBackendState.Damaged => OnCpu(setting, Damaged),
            _ => OnCpu(setting, NotDownloaded),
        };
    }

    /// <param name="detail">The reason in words, without its full stop, when it says more than the code.</param>
    public static SttBackendStatus OnCpu(string setting, string why, string? detail = null)
    {
        const string download = "Download it with `bspeak model pull`, then restart the host: `bspeak host delete`.";
        var (text, fix) = why switch
        {
            Chosen => ("stt.backend is set to cpu", null),
            NotSupported => ("There is no GPU build of Whisper for this platform", null),
            NoDevice => (detail ?? "Vulkan found no GPU", "If this machine has a GPU, install or update its driver."),
            NotDownloaded => ("The GPU backend is not downloaded", download),
            Damaged => ("The GPU backend failed its checksum", download),
            DownloadFailed => ($"The GPU backend did not download{(detail is null ? "" : $" ({detail})")}", download),
            Downloading => ("The GPU backend is still downloading", "The next host start uses it."),
            Restart => ("The GPU backend finished downloading after this host started", "Restart the host to use it: `bspeak host delete`."),
            LoadFailed => ($"The GPU backend did not load{(detail is null ? "" : $" ({detail})")}", "Update the graphics driver, then check with `bspeak selftest`."),
            _ => (detail ?? why, (string?)null),
        };
        return new SttBackendStatus(setting, Cpu, null, why, text + ".", fix);
    }
}
