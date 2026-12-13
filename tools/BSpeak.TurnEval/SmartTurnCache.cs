using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.TurnEval;

/// <summary>
/// Smart Turn over one recording's audio as fed to the strategy (masked windows are silence, as the VAD sees them),
/// with every answer cached on disk. The model only hears the last 8 s, front-padded with zeros when the turn is
/// shorter, so the key is the window range clipped to 8 s: (max(start, end - 250), end). A sweep that asks the same
/// question again costs nothing. One instance per recording and crosstalk mode; not thread-safe, but the detector is.
/// </summary>
public sealed class SmartTurnCache : ITurnEndScorer
{
    private static readonly int WindowsIn8s = SmartTurnDetector.Samples / Endpointer.WindowSamples;

    private readonly SmartTurnDetector _detector;
    private readonly IReadOnlyList<float[]> _windows;
    private readonly string _path;
    private readonly Dictionary<long, float> _cache = [];
    private readonly List<(int Start, int End, float P)> _new = [];

    public int Inferences { get; private set; }

    public SmartTurnCache(SmartTurnDetector detector, IReadOnlyList<float[]> windows, string path)
    {
        _detector = detector;
        _windows = windows;
        _path = path;
        if (!File.Exists(path)) return;
        using var reader = new BinaryReader(File.OpenRead(path));
        while (reader.BaseStream.Position + 12 <= reader.BaseStream.Length)
        {
            var start = reader.ReadInt32();
            var end = reader.ReadInt32();
            _cache[Key(start, end)] = reader.ReadSingle();
        }
    }

    /// <summary>The cache file for a recording, crosstalk mode and model.</summary>
    public static string PathFor(string cacheDir, EvalRecording recording, bool masked, string modelPath) =>
        Path.Combine(cacheDir, $"{recording.Id}.{(masked ? "masked" : "raw")}.{new FileInfo(recording.AudioPath).Length}.{new FileInfo(modelPath).Length}.st");

    private static long Key(int start, int end) => ((long)start << 32) | (uint)end;

    public float Probability(int startWindow, int endWindow)
    {
        var start = Math.Max(Math.Max(0, startWindow), endWindow - WindowsIn8s);
        var key = Key(start, endWindow);
        if (_cache.TryGetValue(key, out var p)) return p;
        var audio = new float[(endWindow - start) * Endpointer.WindowSamples];
        for (var i = start; i < endWindow; i++) _windows[i].CopyTo(audio, (i - start) * Endpointer.WindowSamples);
        p = _detector.CompletionProbability(audio);
        Inferences++;
        _cache[key] = p;
        _new.Add((start, endWindow, p));
        return p;
    }

    /// <summary>Appends the answers computed since loading.</summary>
    public void Save()
    {
        if (_new.Count == 0) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var writer = new BinaryWriter(new FileStream(_path, FileMode.Append, FileAccess.Write));
        foreach (var (start, end, p) in _new) { writer.Write(start); writer.Write(end); writer.Write(p); }
        _new.Clear();
    }
}
