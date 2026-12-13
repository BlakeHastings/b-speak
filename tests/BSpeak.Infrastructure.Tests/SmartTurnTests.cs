using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Infrastructure.Tests;

/// <summary>
/// Known answers from transformers' WhisperFeatureExtractor(chunk_length=2), numpy path, on the signal
/// <see cref="Signal"/> builds: one second of silence, then a 440 Hz plus 3 kHz tone. A mismatch here means
/// the model gets features it was not trained on and returns confident nonsense.
/// </summary>
public sealed class WhisperFeaturesTests
{
    private const int Frames = 200;

    private static float[] Signal()
    {
        var a = new float[32_000];
        for (var i = 16_000; i < a.Length; i++)
        {
            var t = i / 16_000.0;
            a[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * t) + 0.25 * Math.Sin(2 * Math.PI * 3000 * t));
        }
        return a;
    }

    [Theory]
    [InlineData(true, 0, 0, -0.284994f)]       // silence: the floor, max - 8
    [InlineData(true, 0, 150, -0.284994f)]
    [InlineData(true, 11, 150, 1.715006f)]     // 440 Hz band
    [InlineData(true, 54, 150, 1.440329f)]     // 3 kHz band, above the Slaney scale's 1 kHz knee
    [InlineData(true, 0, 100, 1.122985f)]      // the onset spreads across every band
    [InlineData(true, 37, 100, -0.085224f)]
    [InlineData(true, 79, 100, 0.388106f)]
    [InlineData(true, 0, 199, 0.759861f)]      // last frame: reflect padding at the end
    [InlineData(true, 10, 199, 1.627273f)]
    [InlineData(false, 10, 150, 1.348738f)]
    [InlineData(false, 4, 199, 0.510011f)]
    public void Features_match_the_reference_extractor(bool normalize, int mel, int frame, float expected)
    {
        var features = WhisperFeatures.Compute(Signal(), normalize);
        Assert.Equal(WhisperFeatures.MelCount * Frames, features.Length);
        Assert.Equal(expected, features[mel * Frames + frame], 4);
    }

    [Fact]
    public void Feature_mean_matches_the_reference_extractor() =>
        Assert.Equal(-0.2048897, WhisperFeatures.Compute(Signal(), normalize: true).Average(), 4);
}

public sealed class SmartTurnTests
{
    private static string ModelsDir => Path.Combine(
        Environment.GetEnvironmentVariable("BSPEAK_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak"),
        "models");

    private static string ModelPath => new ModelStore(ModelsDir, new SttOptions(), new TtsOptions(), NullLogger.Instance).SmartTurnPath;

    private static string? MissingModel => File.Exists(ModelPath) ? null : $"Smart Turn model not found at {ModelPath}. Set \"turn\": {{ \"smartTurn\": true }} and run bspeak model pull.";

    /// <summary>Tests that are skipped, not failed, when the Smart Turn model has not been downloaded.</summary>
    public sealed class ModelFactAttribute : FactAttribute
    {
        public ModelFactAttribute() => Skip = MissingModel;
    }

    public sealed class ModelTheoryAttribute : TheoryAttribute
    {
        public ModelTheoryAttribute() => Skip = MissingModel;
    }

    private static float[] Fixture(string name) =>
        WavAudio.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))).Samples;

    /// <summary>The audio up to <paramref name="seconds"/>, then 200 ms of silence: a short pause, as the endpointer would hand over.</summary>
    private static float[] CutThenPause(float[] audio, double seconds)
    {
        var kept = Math.Min(audio.Length, (int)(seconds * 16_000));
        var result = new float[kept + 3_200];
        Array.Copy(audio, result, kept);
        return result;
    }

    // Kokoro saying "I was going to say that the meeting moved to Thursday." The cuts were placed by
    // transcribing candidates with Whisper: the first ends on "that the", the second inside "meeting".
    [ModelTheory]
    [InlineData("kokoro-af_heart-meeting.wav", 1.5, 1.7)]
    [InlineData("kokoro-am_michael-meeting.wav", 1.7, 1.9)]
    public void A_finished_sentence_scores_high_and_the_same_audio_cut_off_scores_low(string file, double afterThe, double midWord)
    {
        using var detector = new SmartTurnDetector(ModelPath);
        var audio = Fixture(file);

        Assert.InRange(detector.CompletionProbability(CutThenPause(audio, audio.Length / 16_000.0)), 0.7f, 1f);
        Assert.InRange(detector.CompletionProbability(CutThenPause(audio, afterThe)), 0f, 0.2f);
        Assert.InRange(detector.CompletionProbability(CutThenPause(audio, midWord)), 0f, 0.2f);
    }

    [ModelFact]
    public void Smart_turn_model_is_present_and_loads()
    {
        using var detector = new SmartTurnDetector(ModelPath);
        Assert.InRange(detector.CompletionProbability(new float[16_000]), 0f, 1f);
    }

    [Fact]
    public void Audio_longer_than_eight_seconds_keeps_the_end()
    {
        var tail = new float[16_000];
        for (var i = 0; i < tail.Length; i++) tail[i] = (float)Math.Sin(2 * Math.PI * 440 * i / 16_000.0);
        var longer = new float[10 * 16_000];
        tail.CopyTo(longer, longer.Length - tail.Length);
        Assert.Equal(SmartTurnDetector.Features(tail), SmartTurnDetector.Features(longer));
    }

    [Fact]
    public void Smart_turn_is_listed_only_when_enabled()
    {
        var off = new ModelStore(ModelsDir, new SttOptions(), new TtsOptions(), NullLogger.Instance, new TurnOptions { SmartTurn = false });
        var on = new ModelStore(ModelsDir, new SttOptions(), new TtsOptions(), NullLogger.Instance, new TurnOptions());  // on by default
        Assert.DoesNotContain(off.List(), f => f.Name.Contains("Smart Turn"));
        Assert.Contains(on.List(), f => f.Name.Contains("Smart Turn") && f.Path == ModelPath);
    }
}
