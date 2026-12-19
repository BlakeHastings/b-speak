using System.Diagnostics;
using System.Text.Json;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.TurnEval;

/// <param name="Text">What Whisper wrote for the audio, cleaned as in production.</param>
/// <param name="Ms">How long that run took on this machine.</param>
public sealed record EagerText(string Text, double Ms);

/// <summary>The text of a transcription started during a pause, for strategies that read it before shipping.</summary>
public interface IEagerTranscripts
{
    /// <summary>Whisper on windows <paramref name="start"/> (inclusive) to <paramref name="end"/> (exclusive), padded with silence to <paramref name="frames"/> windows.</summary>
    EagerText Get(int start, int end, int frames);
}

/// <summary>
/// The real Whisper over one recording's audio as fed to the strategy, with every answer and its duration cached on
/// disk (transcripts of the recording: the cache belongs with the recordings, never in the repository). Calls run one
/// at a time across recordings, so the durations are those of Whisper alone.
/// </summary>
public sealed class EagerTranscriptCache : IEagerTranscripts
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private readonly WhisperSpeechToText _whisper;
    private readonly IReadOnlyList<float[]> _windows;
    private readonly string _path;
    private readonly Dictionary<string, EagerText> _cache = [];

    public EagerTranscriptCache(WhisperSpeechToText whisper, IReadOnlyList<float[]> windows, string path)
    {
        _whisper = whisper;
        _windows = windows;
        _path = path;
        if (File.Exists(path)) _cache = JsonSerializer.Deserialize<Dictionary<string, EagerText>>(File.ReadAllText(path), Corpus.Json)!;
    }

    public int Runs { get; private set; }

    public EagerText Get(int start, int end, int frames)
    {
        var key = $"{start}-{end}-{frames}";
        if (_cache.TryGetValue(key, out var known)) return known;
        var audio = new float[frames * Endpointer.WindowSamples];
        for (var i = start; i < end; i++) _windows[i].CopyTo(audio, (i - start) * Endpointer.WindowSamples);
        OneAtATime.Wait();
        try
        {
            var clock = Stopwatch.StartNew();
            var text = _whisper.TranscribeAsync(audio).GetAwaiter().GetResult();
            known = new EagerText(text, clock.Elapsed.TotalMilliseconds);
        }
        finally { OneAtATime.Release(); }
        Runs++;
        return _cache[key] = known;
    }

    public void Save()
    {
        if (Runs == 0) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(_cache, Corpus.Json));
    }
}
