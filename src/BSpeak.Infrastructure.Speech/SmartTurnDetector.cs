using BSpeak.Application;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BSpeak.Infrastructure.Speech;

/// <summary>
/// Pipecat's Smart Turn v3 (BSD 2-Clause) over ONNX: a Whisper Tiny encoder with a classifier that hears
/// whether a speaker has finished their turn. It takes the last 8 seconds of the turn; shorter audio is
/// padded with zeros at the start so the speech sits at the end, as the model was trained. Features are
/// Whisper log-mel (see <see cref="WhisperFeatures"/>) with the waveform normalized over the padded 8 s,
/// matching the reference <c>inference.py</c>. Stateless: each call stands alone, and calls may overlap.
/// </summary>
public sealed class SmartTurnDetector : IEndOfTurnDetector, IDisposable
{
    public const int Seconds = 8;
    public const int Samples = Seconds * WhisperFeatures.SampleRate;
    private static readonly int Frames = WhisperFeatures.FrameCount(Samples);
    private static readonly int[] InputShape = [1, WhisperFeatures.MelCount, Frames];

    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly string _output;

    public SmartTurnDetector(string modelPath, int threads = 0)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("Smart Turn model is missing. Run: bspeak model pull", modelPath);
        // The reference runs sequentially with one inter-op thread and full graph optimization.
        var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = threads,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _session = new InferenceSession(modelPath, options);
        _input = _session.InputMetadata.Keys.First();
        _output = _session.OutputMetadata.Keys.First();
    }

    public float CompletionProbability(ReadOnlySpan<float> audio16k) => Infer(Features(audio16k));

    /// <summary>The model input for this audio: the last 8 s, front-padded with zeros, as log-mel features.</summary>
    public static float[] Features(ReadOnlySpan<float> audio16k)
    {
        var window = new float[Samples];
        var kept = audio16k.Length > Samples ? audio16k[^Samples..] : audio16k;
        kept.CopyTo(window.AsSpan(Samples - kept.Length));
        return WhisperFeatures.Compute(window, normalize: true);
    }

    /// <summary>Runs the model on features from <see cref="Features"/>.</summary>
    public float Infer(float[] features)
    {
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_input, new DenseTensor<float>(features, InputShape)) };
        using var results = _session.Run(inputs, [_output]);
        return results[0].AsTensor<float>().First();
    }

    public void Dispose() => _session.Dispose();
}
