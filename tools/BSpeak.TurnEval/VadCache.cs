using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.TurnEval;

/// <summary>
/// Silero probabilities per window, computed once per recording and model and cached as raw float32, so a parameter
/// sweep only replays the cheap endpointer. One fresh <see cref="SileroVad"/> per recording: it is stateful (LSTM
/// state and 64 samples of context) and must not be shared across files or threads.
/// </summary>
public static class VadCache
{
    public static string DefaultModelPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak", "models", "silero_vad.onnx");

    /// <summary>Returns the model path, downloading Silero through <see cref="ModelStore"/> if it is missing.</summary>
    public static async Task<string> EnsureModelAsync(string modelPath)
    {
        if (File.Exists(modelPath)) return modelPath;
        // Speech to text set to a remote provider so the store fetches Silero only, not Whisper.
        var store = new ModelStore(Path.GetDirectoryName(modelPath)!, new SttOptions { Provider = "openai" }, new TtsOptions { Providers = [] }, NullLogger.Instance);
        await store.EnsureCoreAsync();
        return store.SileroPath;
    }

    public static float[] Probabilities(EvalRecording recording, IReadOnlyList<float[]> windows, string modelPath, string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        var key = $"{recording.Id}.{new FileInfo(recording.AudioPath).Length}.{new FileInfo(modelPath).Length}.f32";
        var path = Path.Combine(cacheDir, key);
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == windows.Count * sizeof(float))
            {
                var cached = new float[windows.Count];
                Buffer.BlockCopy(bytes, 0, cached, 0, bytes.Length);
                return cached;
            }
        }

        using var vad = new SileroVad(modelPath);
        vad.Reset();
        var probabilities = new float[windows.Count];
        for (var i = 0; i < windows.Count; i++) probabilities[i] = vad.Probability(windows[i]);
        var output = new byte[probabilities.Length * sizeof(float)];
        Buffer.BlockCopy(probabilities, 0, output, 0, output.Length);
        File.WriteAllBytes(path + ".part", output);
        File.Move(path + ".part", path, overwrite: true);
        return probabilities;
    }
}
