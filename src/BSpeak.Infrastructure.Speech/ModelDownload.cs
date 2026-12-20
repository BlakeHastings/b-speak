using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Speech;

/// <summary>Downloads one file the way every model is downloaded: to a .part file, with progress, checked, then renamed.</summary>
internal static class ModelDownload
{
    /// <summary>Downloads <paramref name="path"/> unless it is already here, reporting progress through <paramref name="logger"/>.</summary>
    public static async Task EnsureAsync(string path, string what, Func<CancellationToken, Task<(Stream Body, long? Length)>> open, ILogger logger, CancellationToken ct, string? sha256 = null)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0) return;
        logger.LogInformation("[models] downloading {What} to {Path}", what, path);
        var tmp = path + ".part";
        var (src, length) = await open(ct);
        await using (src)
        await using (var dst = File.Create(tmp))
        {
            var buffer = new byte[1 << 20];
            long total = 0, nextLog = 50L << 20;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
                // Progress for a person watching (bspeak model pull at a terminal); below the console logger's level otherwise.
                logger.LogDebug("[models] {What}: {Bytes} of {Total} bytes", what, total, length);
                if (total >= nextLog) { logger.LogInformation("[models] {What}: {Mb} MB", what, total >> 20); nextLog += 50L << 20; }
            }
        }
        if (sha256 is not null)
        {
            var hash = await Sha256Async(tmp, ct);
            if (hash != sha256)
            {
                File.Delete(tmp);
                throw new InvalidDataException($"The {what} download failed its checksum ({hash}).");
            }
        }
        File.Move(tmp, path, overwrite: true);
        logger.LogInformation("[models] {What} ready", what);
    }

    public static async Task<(Stream Body, long? Length)> OpenUrl(string url, CancellationToken ct)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStreamAsync(ct), response.Content.Headers.ContentLength);
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }
}
