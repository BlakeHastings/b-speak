using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// Writes one session to disk: a mono 32-bit float WAV of the endpointer's input and a JSONL file of events
/// stamped in the same time base (sample offsets into that WAV). Callers only queue work; a single writer task
/// does all file IO, so the capture thread never waits on the disk. The WAV header is patched every second and
/// on close, so a crash loses at most the last second from the header's point of view, and
/// <see cref="SessionWav.Read"/> reads to the end of the file regardless.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    public const int SampleRate = 16_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = SessionJson.Default,
    };

    private sealed record EventItem(object Payload);

    private readonly Channel<object> _queue = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SessionWavWriter _wav;
    private readonly StreamWriter _events;
    private readonly ILogger _logger;
    private readonly Task _writer;
    private volatile bool _failed;
    private int _disposed;

    public string WavPath { get; }
    public string EventsPath { get; }

    private SessionRecorder(string wavPath, string eventsPath, ILogger logger)
    {
        WavPath = wavPath;
        EventsPath = eventsPath;
        _logger = logger;
        _wav = new SessionWavWriter(wavPath, SampleRate);
        _events = new StreamWriter(new FileStream(eventsPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>
    /// Creates <paramref name="directory"/> if needed and opens <c>session-yyyyMMdd-HHmmss.wav</c> and <c>.jsonl</c>
    /// in it, named by <paramref name="startedAt"/> in local time. Nothing is written anywhere else.
    /// </summary>
    public static SessionRecorder Start(string directory, DateTimeOffset startedAt, ILogger logger)
    {
        Directory.CreateDirectory(directory);
        var stem = $"session-{startedAt.ToLocalTime():yyyyMMdd-HHmmss}";
        var name = stem;
        for (var i = 2; File.Exists(Path.Combine(directory, name + ".wav")) || File.Exists(Path.Combine(directory, name + ".jsonl")); i++)
            name = $"{stem}-{i}";
        return new SessionRecorder(Path.Combine(directory, name + ".wav"), Path.Combine(directory, name + ".jsonl"), logger);
    }

    /// <summary>Queues 16 kHz samples. The array is kept, not copied: the caller must not change it afterwards.</summary>
    public void Audio(float[] samples)
    {
        if (!_failed) _queue.Writer.TryWrite(samples);
    }

    /// <summary>Queues one JSONL line, one of the records in SessionEvents.cs. The payload is serialized on the writer task.</summary>
    public void Event(object payload)
    {
        if (!_failed) _queue.Writer.TryWrite(new EventItem(payload));
    }

    private async Task WriteLoopAsync()
    {
        var lastPatch = DateTime.UtcNow;
        try
        {
            while (await _queue.Reader.WaitToReadAsync())
            {
                while (_queue.Reader.TryRead(out var item))
                {
                    if (item is float[] samples) _wav.Write(samples);
                    else if (item is EventItem e) _events.WriteLine(JsonSerializer.Serialize(e.Payload, Json.GetTypeInfo(e.Payload.GetType())));
                }
                _events.Flush();
                _wav.Flush();
                if (DateTime.UtcNow - lastPatch >= TimeSpan.FromSeconds(1))
                {
                    _wav.PatchHeader();
                    lastPatch = DateTime.UtcNow;
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            _logger.LogError(ex, "[record] writing the session recording failed; recording stopped");
            while (_queue.Reader.TryRead(out _)) { }
        }
        finally
        {
            try { _wav.Dispose(); } catch (Exception ex) { _logger.LogError(ex, "[record] could not close {Path}", WavPath); }
            try { _events.Dispose(); } catch (Exception ex) { _logger.LogError(ex, "[record] could not close {Path}", EventsPath); }
        }
    }

    /// <summary>Writes out everything queued, patches the WAV header and closes both files.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _queue.Writer.TryComplete();
        if (!_writer.Wait(TimeSpan.FromSeconds(3)))
            _logger.LogWarning("[record] the session recording did not finish writing in time");
    }
}

/// <summary>
/// A mono 32-bit float WAV written as it grows. The header starts with zero lengths and is patched on
/// <see cref="PatchHeader"/> and on dispose. Nothing follows the data chunk, so the data runs to the end of the file.
/// </summary>
public sealed class SessionWavWriter : IDisposable
{
    public const int HeaderBytes = 44;

    private readonly FileStream _file;
    private readonly int _sampleRate;
    private long _samples;

    public SessionWavWriter(string path, int sampleRate)
    {
        _sampleRate = sampleRate;
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        _file.Write(Header(0));
        _file.Flush();
    }

    public long Samples => _samples;

    public void Write(ReadOnlySpan<float> samples)
    {
        _file.Write(MemoryMarshal.AsBytes(samples)); // little-endian on every platform b-speak ships for
        _samples += samples.Length;
    }

    /// <summary>Hands buffered bytes to the operating system, so they survive the process dying.</summary>
    public void Flush() => _file.Flush();

    /// <summary>Rewrites the header with the current lengths.</summary>
    public void PatchHeader()
    {
        _file.Flush();
        var end = _file.Position;
        _file.Position = 0;
        _file.Write(Header(_samples * 4));
        _file.Position = end;
        _file.Flush();
    }

    private byte[] Header(long dataBytes)
    {
        var data = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        var h = new byte[HeaderBytes];
        "RIFF"u8.CopyTo(h);
        BitConverter.TryWriteBytes(h.AsSpan(4), 36 + data);
        "WAVE"u8.CopyTo(h.AsSpan(8));
        "fmt "u8.CopyTo(h.AsSpan(12));
        BitConverter.TryWriteBytes(h.AsSpan(16), 16);
        BitConverter.TryWriteBytes(h.AsSpan(20), (short)3); // IEEE float
        BitConverter.TryWriteBytes(h.AsSpan(22), (short)1);
        BitConverter.TryWriteBytes(h.AsSpan(24), _sampleRate);
        BitConverter.TryWriteBytes(h.AsSpan(28), _sampleRate * 4);
        BitConverter.TryWriteBytes(h.AsSpan(32), (short)4);
        BitConverter.TryWriteBytes(h.AsSpan(34), (short)32);
        "data"u8.CopyTo(h.AsSpan(36));
        BitConverter.TryWriteBytes(h.AsSpan(40), data);
        return h;
    }

    public void Dispose()
    {
        PatchHeader();
        _file.Dispose();
    }
}

/// <summary>Reads a session WAV, including one whose header was never patched because the host died.</summary>
public static class SessionWav
{
    public static (float[] Samples, int SampleRate) Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (bytes.Length < SessionWavWriter.HeaderBytes || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" || Encoding.ASCII.GetString(bytes, 36, 4) != "data")
            throw new InvalidDataException($"{path} is not a b-speak session WAV.");
        if (BitConverter.ToInt16(bytes, 20) != 3 || BitConverter.ToInt16(bytes, 22) != 1)
            throw new InvalidDataException($"{path} is not mono 32-bit float.");
        var rate = BitConverter.ToInt32(bytes, 24);
        // The data length in the header may be 0 or stale after a crash: the samples run to the end of the file.
        var samples = new float[(bytes.Length - SessionWavWriter.HeaderBytes) / 4];
        MemoryMarshal.Cast<byte, float>(bytes.AsSpan(SessionWavWriter.HeaderBytes, samples.Length * 4)).CopyTo(samples);
        return (samples, rate);
    }
}
