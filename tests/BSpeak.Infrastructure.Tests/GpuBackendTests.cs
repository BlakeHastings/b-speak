using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BSpeak.Infrastructure.Audio;
using BSpeak.Host;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Infrastructure.Tests;

/// <summary>The GPU build of Whisper, as a download: pinned, checked, kept through an update, and never required.</summary>
public sealed class GpuBackendTests : IDisposable
{
    private const string Runtime = "win-x64";
    private static readonly string[] Names = ["whisper.dll", "ggml-vulkan-whisper.dll"];
    private static readonly VulkanDevices OneGpu = new(true, [new VulkanDevice("Test GPU", false)]);

    private readonly string _dir = Directory.CreateTempSubdirectory("bspeak-gpu-").FullName;
    private string Models => Path.Combine(_dir, "models");
    private string Bin => Path.Combine(_dir, "bin");
    private string OldLibraries => Path.Combine(Bin, "runtimes", "vulkan", Runtime);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Content(string name) => Encoding.UTF8.GetBytes($"the library {name}");

    /// <summary>A package as nuget.org serves it, with small files.</summary>
    private static byte[] Nupkg()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in Names)
                using (var entry = zip.CreateEntry($"build/{Runtime}/{name}").Open()) entry.Write(Content(name));
        return stream.ToArray();
    }

    private static GpuBackendPackage Package(string url = "http://127.0.0.1:1/none", string? sha = null, string version = "1.2.3") => new(version, url, sha ?? "",
        new Dictionary<string, IReadOnlyList<GpuBackendFile>> { [Runtime] = [.. Names.Select(n => new GpuBackendFile(n, Sha(Content(n))))] });

    private GpuBackend Backend(GpuBackendPackage? package = null, string runtime = Runtime) => new(Models, NullLogger.Instance, package ?? Package(), runtime);

    private void PutOldLibraries(string suffix = "")
    {
        Directory.CreateDirectory(OldLibraries);
        foreach (var name in Names) File.WriteAllBytes(Path.Combine(OldLibraries, name + suffix), Content(name));
    }

    /// <summary>Serves one file once per connection, for as long as the test runs.</summary>
    private sealed class OneFile : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Requests;
        public string Url { get; }

        public OneFile(byte[] body)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/package.nupkg";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref Requests);
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(body);
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }

    // ---- the pin ----

    /// <summary>
    /// The managed Whisper.net and the native GPU build must be the same version: the native interface changes between
    /// them. When this fails, Whisper.net was upgraded: update GpuBackendPackage (its comment says how).
    /// </summary>
    [Fact]
    public void The_backend_is_pinned_to_the_version_of_Whisper_net_this_build_uses()
    {
        var pinned = GpuBackendPackage.Current.Version;
        var assembly = typeof(Whisper.net.WhisperFactory).Assembly.GetName().Version!;
        Assert.Equal(pinned, assembly.ToString(3));
        Assert.Contains($"/{pinned}/", GpuBackendPackage.Current.Url);

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src"))) root = root.Parent;
        var references = new[] { "src", "tools" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root!.FullName, d), "*.csproj", SearchOption.AllDirectories))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"Include=""(Whisper\.net[\w.]*)"" Version=""([^""]+)""").Select(m => (Project: Path.GetFileName(f), Package: m.Groups[1].Value, Version: m.Groups[2].Value)))
            .ToList();
        Assert.Contains(references, r => r.Package == "Whisper.net");
        Assert.All(references, r => Assert.Equal((r.Project, r.Package, pinned), r));
        // A release must not carry the GPU build again: only the download does.
        Assert.DoesNotContain(references, r => r.Package.Contains("Vulkan") && r.Project.StartsWith("BSpeak.Infrastructure"));
    }

    [Fact]
    public void Both_platforms_name_the_five_libraries_with_a_checksum_each()
    {
        Assert.Equal(["linux-x64", "win-x64"], GpuBackendPackage.Current.Files.Keys.Order());
        Assert.All(GpuBackendPackage.Current.Files.Values, files =>
        {
            Assert.Equal(5, files.Count);
            Assert.All(files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        });
        Assert.Matches("^[0-9a-f]{64}$", GpuBackendPackage.Current.Sha256);
    }

    // ---- the download ----

    [Fact]
    public async Task Downloads_checks_and_unpacks_into_a_folder_with_its_version()
    {
        var body = Nupkg();
        using var server = new OneFile(body);
        var backend = Backend(Package(server.Url, Sha(body)));
        Assert.Equal(GpuBackendState.Missing, backend.Check());
        Directory.CreateDirectory(Path.Combine(Models, "whisper-vulkan-1.0.0"));

        await backend.EnsureAsync();

        Assert.Equal(GpuBackendState.Ready, backend.Check());
        Assert.Equal(Path.Combine(Models, "whisper-vulkan-1.2.3"), backend.Dir);
        Assert.Equal(Names.Order(), Directory.EnumerateFiles(Path.Combine(backend.Dir, "runtimes", "vulkan", Runtime)).Select(Path.GetFileName).Order());
        Assert.Contains("MIT License", File.ReadAllText(Path.Combine(backend.Dir, "LICENSE.txt")));
        // The download, the half-filled folder and the version before are gone.
        Assert.Equal([backend.Dir], Directory.EnumerateFileSystemEntries(Models));

        await backend.EnsureAsync();
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task A_download_with_the_wrong_checksum_is_thrown_away()
    {
        using var server = new OneFile(Nupkg());
        var backend = Backend(Package(server.Url, new string('0', 64)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => backend.EnsureAsync());
        Assert.Contains("checksum", error.Message);
        Assert.Equal(GpuBackendState.Missing, backend.Check());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Models));
    }

    [Fact]
    public async Task A_changed_file_counts_as_damaged_and_is_replaced()
    {
        var body = Nupkg();
        using var server = new OneFile(body);
        var backend = Backend(Package(server.Url, Sha(body)));
        await backend.EnsureAsync();
        File.AppendAllText(Path.Combine(backend.LibraryDir, "whisper.dll"), "!");
        Assert.Equal(GpuBackendState.Damaged, backend.Check());
        await backend.EnsureAsync();
        Assert.Equal(GpuBackendState.Ready, backend.Check());
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task A_failed_download_is_a_reason_not_an_exception()
    {
        var store = new ModelStore(Models, new SttOptions { Backend = "vulkan" }, new TtsOptions(), NullLogger.Instance);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        if (store.Gpu.Supported) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EnsureGpuBackendAsync(cancelled.Token)); // stopping is not a failure
        Assert.Null(await new ModelStore(Models, new SttOptions { Backend = "cpu" }, new TtsOptions(), NullLogger.Instance).EnsureGpuBackendAsync());
    }

    // ---- an update from a release that shipped it ----

    /// <summary>The old updater removes these files; the ones its own host has loaded it can only rename.</summary>
    [Theory]
    [InlineData(".old-20261219050743")]
    [InlineData("")]
    public void Keeps_the_backend_the_previous_build_had(string suffix)
    {
        PutOldLibraries(suffix);
        var backend = Backend();
        Assert.True(backend.Adopt(Bin));
        Assert.Equal(GpuBackendState.Ready, backend.Check());
        Assert.False(backend.Adopt(Bin)); // once
    }

    [Fact]
    public void Takes_the_copy_with_the_right_checksum_when_several_were_set_aside()
    {
        PutOldLibraries(".old-20261219050743");
        foreach (var name in Names) File.WriteAllText(Path.Combine(OldLibraries, name + ".old-20260101000000"), "an older version");
        Assert.True(Backend().Adopt(Bin));
        Assert.Equal(GpuBackendState.Ready, Backend().Check());
    }

    [Fact]
    public void Leaves_anything_else_next_to_the_executable_alone()
    {
        Assert.False(Backend().Adopt(Bin)); // nothing there at all
        Assert.False(Directory.Exists(Models));

        PutOldLibraries();
        File.WriteAllText(Path.Combine(OldLibraries, "whisper.dll"), "another version");
        Assert.False(Backend().Adopt(Bin));
        File.Delete(Path.Combine(OldLibraries, "whisper.dll")); // the updater got some of them
        Assert.False(Backend().Adopt(Bin));
        Assert.False(Directory.Exists(Models));
        Assert.False(Backend(runtime: "macos-arm64").Adopt(Bin));
    }

    // ---- what it runs on, and why ----

    private SttBackendStatus Plan(string setting, VulkanDevices devices, GpuBackend? backend = null) =>
        SttBackend.Plan(new SttOptions { Backend = setting }, backend ?? Backend(), devices)!;

    [Fact]
    public void Says_what_it_will_run_on_and_why_not_the_gpu()
    {
        Assert.Equal(SttBackend.NotDownloaded, Plan("auto", OneGpu).Why);
        Assert.Contains("bspeak model pull", Plan("auto", OneGpu).Fix);

        PutOldLibraries();
        Backend().Adopt(Bin);
        var plan = Plan("auto", OneGpu);
        Assert.Equal((SttBackend.Vulkan, "Test GPU", null), (plan.Uses, plan.Device, plan.Why));
        Assert.Equal(SttBackend.Vulkan, Plan("nonsense", OneGpu).Uses); // a typo never costs the GPU

        File.AppendAllText(Path.Combine(Backend().LibraryDir, "whisper.dll"), "!");
        Assert.Equal(SttBackend.Damaged, Plan("auto", OneGpu).Why);
        Assert.Contains("checksum", Plan("auto", OneGpu).Detail);
    }

    [Fact]
    public void Says_when_there_is_no_gpu_to_use()
    {
        var none = Plan("auto", new VulkanDevices(false, []));
        Assert.Equal((SttBackend.NoDevice, "No Vulkan driver was found."), (none.Why, none.Detail));
        var software = Plan("auto", new VulkanDevices(true, [new VulkanDevice("llvmpipe (LLVM 17)", true)]));
        Assert.Equal(SttBackend.NoDevice, software.Why);
        Assert.Contains("llvmpipe", software.Detail);
        Assert.True(software.Unexpected);
    }

    [Fact]
    public void Choosing_the_cpu_or_having_no_gpu_build_is_not_a_problem_to_report()
    {
        var chosen = Plan("cpu", OneGpu);
        Assert.Equal((SttBackend.Cpu, SttBackend.Chosen, false), (chosen.Uses, chosen.Why, chosen.Unexpected));
        Assert.False(Plan("auto", OneGpu, Backend(runtime: "linux-arm64")).Unexpected);
        var mac = Plan("auto", new VulkanDevices(false, []), Backend(runtime: "macos-arm64"));
        Assert.Equal((SttBackend.Metal, false), (mac.Uses, mac.OnCpu));
        Assert.Null(SttBackend.Plan(new SttOptions { Provider = "openai" }, Backend(), OneGpu));
    }

    [Theory]
    [InlineData("auto", true, true)]
    [InlineData("auto", false, false)] // nothing to use it on, so nothing to download
    [InlineData("vulkan", false, true)]
    [InlineData("cpu", true, false)]
    public void Downloads_only_where_it_can_be_used_or_was_asked_for(string setting, bool hasGpu, bool wants) =>
        Assert.Equal(wants, SttBackend.Wants(new SttOptions { Backend = setting }, Backend(), hasGpu ? OneGpu : new VulkanDevices(true, [])));

    [Fact]
    public void Nothing_is_downloaded_for_a_remote_endpoint_or_a_platform_without_a_build()
    {
        Assert.False(SttBackend.Wants(new SttOptions { Provider = "openai", Backend = "vulkan" }, Backend(), OneGpu));
        Assert.False(SttBackend.Wants(new SttOptions { Backend = "vulkan" }, Backend(runtime: "macos-arm64"), OneGpu));
    }

    // ---- the brief ----

    [Fact]
    public void Agents_hear_about_it_only_when_the_cpu_was_nobodys_choice()
    {
        var note = HostApp.SpeechToTextNote(SttBackend.OnCpu("auto", SttBackend.NotDownloaded))!;
        Assert.Contains("Tell the user once", note);
        Assert.Contains("bspeak model pull", note);
        Assert.Contains("bspeak model patch --backend cpu", note);
        Assert.DoesNotContain('\n', note);
        Assert.Null(HostApp.SpeechToTextNote(SttBackend.OnCpu("cpu", SttBackend.Chosen)));
        Assert.Null(HostApp.SpeechToTextNote(SttBackend.OnCpu("auto", SttBackend.NotSupported)));
        Assert.Null(HostApp.SpeechToTextNote(new SttBackendStatus("auto", SttBackend.Vulkan, "Test GPU", null, null, null)));
        Assert.Null(HostApp.SpeechToTextNote(null));
    }

    // ---- transcribing during the pause ----

    [Theory]
    [InlineData("cpu", 3700, false)] // a run would outlast the pause and hold up the next one
    [InlineData("cpu", 400, true)]
    [InlineData("vulkan", 3700, true)] // the first run on a GPU compiles its shaders; later ones are quick
    public void Transcribes_during_the_pause_only_when_a_run_fits_in_it(string uses, int ms, bool fits) =>
        Assert.Equal(fits, AudioRuntime.FitsInPause(new SttBackendStatus("auto", uses, null, null, null, null), TimeSpan.FromMilliseconds(ms), new AudioOptions()));
}
