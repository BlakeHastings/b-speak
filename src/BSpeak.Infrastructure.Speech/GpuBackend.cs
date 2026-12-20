using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Speech;

/// <param name="Sha256">Pinned, so a file is only ever loaded when it is exactly the one the package ships.</param>
public sealed record GpuBackendFile(string Name, string Sha256);

/// <summary>Where the GPU build of Whisper comes from, and what it must contain, for one Whisper.net version.</summary>
/// <param name="Version">The Whisper.net version it belongs to. Managed and native must match: the native interface changes between versions.</param>
/// <param name="Sha256">Of the whole package.</param>
/// <param name="Files">Per runtime (win-x64, linux-x64): the libraries in <c>build/&lt;runtime&gt;</c>.</param>
public sealed record GpuBackendPackage(string Version, string Url, string Sha256, IReadOnlyDictionary<string, IReadOnlyList<GpuBackendFile>> Files)
{
    private const string PinnedVersion = "1.9.1";

    /// <summary>
    /// The official Whisper.net.Runtime.Vulkan package (MIT). After a Whisper.net upgrade: change the version, then
    /// the checksums, which are <c>sha256sum</c> of the .nupkg and of the files under its build folder.
    /// </summary>
    public static readonly GpuBackendPackage Current = new(
        PinnedVersion,
        $"https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.vulkan/{PinnedVersion}/whisper.net.runtime.vulkan.{PinnedVersion}.nupkg",
        "25fbea771d8aaffc4588a1d6aa1345a7bbc74912a8ada895d1695bbacfc1135a",
        new Dictionary<string, IReadOnlyList<GpuBackendFile>>
        {
            ["win-x64"] =
            [
                new("ggml-base-whisper.dll", "0faff6ab28a1e10dfc7319dc92608259d1f68aacb897b8dbff60323dce46bcb8"),
                new("ggml-cpu-whisper.dll", "98120d5ebb99beb37a319d9de624ffdb61bfe528a9829f9a6a1a55af3dab06c5"),
                new("ggml-vulkan-whisper.dll", "e325725c18b88bed00443a2ca4ac3d6fdb7587fb055b52c623df3b04e87fb039"),
                new("ggml-whisper.dll", "4566056b3a710ffdf89c7627aa3ab7a73fb0f78374e14f13198628dcbf27cc2d"),
                new("whisper.dll", "56fe7c2e626fc0c981e87638d3e8c8bec39de8877636ac885929212b81ddb9ed"),
            ],
            ["linux-x64"] =
            [
                new("libggml-base-whisper.so", "def814632d7d30a85bb8a98a6d298c59e208d9f7e12892b62fab6ed50d70bf61"),
                new("libggml-cpu-whisper.so", "0b5dedcf39b42521740714c6528dddd018887104c96942cd433b3439ae8a468a"),
                new("libggml-vulkan-whisper.so", "d1b0f6c4b14fa452cacf3522f908186d77966958f626ab718cae252311c61593"),
                new("libggml-whisper.so", "1d0f644d1111374f159dde4400736b60e122ef289db70e1566f0301fb9fde11e"),
                new("libwhisper.so", "1e2e44c5ce1a5e16e427e4c8177b4e0886355e6c095626d2eabdea29644e1a73"),
            ],
        });
}

public enum GpuBackendState
{
    Missing,
    /// <summary>A file is missing or is not the one the package ships.</summary>
    Damaged,
    Ready,
}

/// <summary>
/// The Vulkan build of Whisper: 57 MB of native libraries most machines with a GPU want and the rest never load, so
/// it is a download into the profile's models folder instead of part of every release. Its folder carries its
/// version (<c>whisper-vulkan-1.9.1</c>), so an update can never pair a new b-speak with old native libraries.
/// Every file is checked against its pinned checksum each time before it is used (about 50 ms).
/// </summary>
public sealed class GpuBackend(string modelsDir, ILogger logger, GpuBackendPackage? package = null, string? runtime = null)
{
    /// <summary>What the download is called in the log and in progress.</summary>
    public const string What = "GPU backend";

    private const string FolderPrefix = "whisper-vulkan-";

    public GpuBackendPackage Package { get; } = package ?? GpuBackendPackage.Current;

    /// <summary>win-x64 or linux-x64, or whatever this process is. The package has no build for anything else.</summary>
    public string Runtime { get; } = runtime ?? CurrentRuntime;

    private static string CurrentRuntime =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "macos" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    /// <summary>There is a GPU build for this platform.</summary>
    public bool Supported => Package.Files.ContainsKey(Runtime);

    public string Name => $"Whisper Vulkan {Package.Version}";

    public string Dir => Path.Combine(modelsDir, FolderPrefix + Package.Version);

    /// <summary>Where the libraries are. Whisper.net looks for <c>runtimes/vulkan/&lt;runtime&gt;</c> under the folder it is given.</summary>
    public string LibraryDir => LibrariesUnder(Dir);

    private string LibrariesUnder(string dir) => Path.Combine(dir, "runtimes", "vulkan", Runtime);

    private IReadOnlyList<GpuBackendFile> Files => Package.Files.GetValueOrDefault(Runtime) ?? [];

    public long BytesOnDisk => Files.Select(f => new FileInfo(Path.Combine(LibraryDir, f.Name))).Where(f => f.Exists).Sum(f => f.Length);

    /// <summary>Whether the backend is here and every file is exactly the one the package ships.</summary>
    public GpuBackendState Check()
    {
        if (!Supported || !Directory.Exists(LibraryDir)) return GpuBackendState.Missing;
        return Verify(LibraryDir) ? GpuBackendState.Ready : GpuBackendState.Damaged;
    }

    private bool Verify(string dir) => Files.Count > 0 && Files.All(f => Matches(Path.Combine(dir, f.Name), f.Sha256));

    private static bool Matches(string path, string sha256)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexStringLower(SHA256.HashData(file)) == sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Downloads, checks and unpacks the backend unless a good copy is here. A damaged one is replaced.</summary>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (!Supported) throw new PlatformNotSupportedException($"There is no GPU build of Whisper for {Runtime}.");
        if (Check() == GpuBackendState.Ready) return;
        Directory.CreateDirectory(modelsDir);
        RemoveLeftovers();
        // A name of its own: the host may be downloading in the background while someone runs bspeak setup.
        var archive = Path.Combine(modelsDir, $"{FolderPrefix}{Package.Version}-{Environment.ProcessId}.nupkg");
        try
        {
            await ModelDownload.EnsureAsync(archive, What, token => ModelDownload.OpenUrl(Package.Url, token), logger, ct, Package.Sha256);
            await Task.Run(() => Install(target =>
            {
                using var zip = ZipFile.OpenRead(archive);
                foreach (var file in Files)
                {
                    var entry = zip.GetEntry($"build/{Runtime}/{file.Name}") ?? throw new InvalidDataException($"The {What} package has no {file.Name} for {Runtime}.");
                    entry.ExtractToFile(Path.Combine(target, file.Name));
                }
            }), ct);
        }
        finally { Delete(archive); Delete(archive + ".part"); }
        RemoveOldVersions();
    }

    /// <summary>
    /// Keeps the backend a release up to 0.3 shipped next to the executable, so updating from one costs nobody their
    /// GPU and needs no download. The updater that runs is the old build's: it removes the files the new build no
    /// longer has, but the ones it has loaded itself (the host installs updates as it stops, on Windows) it can only
    /// rename to <c>*.old-&lt;time&gt;</c>. So both names are looked for, and a file is taken only when its checksum is
    /// the pinned one. Must run before those set-aside files are cleaned up.
    /// </summary>
    /// <param name="binDir">The folder the executable is in.</param>
    /// <returns>True when the backend was adopted from there.</returns>
    public bool Adopt(string binDir)
    {
        if (!Supported) return false;
        try
        {
            var from = LibrariesUnder(binDir);
            // Usually there is nothing: this runs at the start of every command, so it must cost nothing then.
            if (!Directory.Exists(from) || !Directory.EnumerateFiles(from).Any()) return false;
            if (Directory.Exists(Dir)) return false;
            var found = new Dictionary<string, string>();
            foreach (var file in Files)
            {
                var candidates = new[] { Path.Combine(from, file.Name) }.Concat(Directory.EnumerateFiles(from, file.Name + ".old-*"));
                if (candidates.FirstOrDefault(c => Matches(c, file.Sha256)) is not { } match) return false;
                found[file.Name] = match;
            }
            Install(target => { foreach (var (name, path) in found) File.Copy(path, Path.Combine(target, name)); });
            logger.LogInformation("[models] kept the {What} the previous build had, in {Dir}", What, Dir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning("[models] could not keep the previous build's {What}: {Error}", What, ex.Message);
            return false; // the host downloads it instead
        }
    }

    /// <summary>Fills a new folder, checks every file in it, and only then puts it in place, so a half-copied backend is never used.</summary>
    private void Install(Action<string> fill)
    {
        var staging = Path.Combine(modelsDir, $"{FolderPrefix}{Package.Version}-{Environment.ProcessId}.part");
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(LibrariesUnder(staging));
            fill(LibrariesUnder(staging));
            if (!Verify(LibrariesUnder(staging))) throw new InvalidDataException($"The {What} failed its checksum.");
            File.WriteAllText(Path.Combine(staging, "LICENSE.txt"), License.ReplaceLineEndings("\n"));
            if (Check() == GpuBackendState.Ready) return; // another process finished first
            if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
            try { Directory.Move(staging, Dir); }
            catch (IOException) when (Check() == GpuBackendState.Ready) { }
        }
        finally { Delete(staging); }
    }

    /// <summary>Downloads that were cut off (the host stopped, the machine slept) leave their files behind.</summary>
    private void RemoveLeftovers()
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(modelsDir, FolderPrefix + "*"))
            if ((path.EndsWith(".part") || path.EndsWith(".nupkg")) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1)) Delete(path);
    }

    /// <summary>The backend of an earlier Whisper.net version is dead weight once this one is here.</summary>
    private void RemoveOldVersions()
    {
        foreach (var path in Directory.EnumerateDirectories(modelsDir, FolderPrefix + "*"))
            if (!path.EndsWith(".part") && Path.GetFileName(path) != Path.GetFileName(Dir)) Delete(path);
    }

    private static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: a later run gets it */ }
    }

    private const string License = """
        The libraries in this folder are the Vulkan build of whisper.cpp, from the NuGet package
        Whisper.net.Runtime.Vulkan (https://www.nuget.org/packages/Whisper.net.Runtime.Vulkan), downloaded by b-speak
        and unchanged. Whisper.net (https://github.com/sandrohanea/whisper.net), whisper.cpp
        (https://github.com/ggml-org/whisper.cpp) and ggml (https://github.com/ggml-org/ggml) are under the MIT License:

        Copyright (c) 2024 sandrohanea
        Copyright (c) 2023-2026 The ggml authors

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction, including without limitation the rights
        to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
        copies of the Software, and to permit persons to whom the Software is
        furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
        IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
        FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
        LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
        OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.
        """;
}
