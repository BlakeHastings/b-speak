using System.Text.RegularExpressions;
using Whisper.net;

namespace BSpeak.TurnEval;

/// <summary>A word with times in seconds from the start of the audio it was transcribed from.</summary>
public sealed record TimedWord(double Start, double End, string Text);

/// <summary>Speech to text that says when each word was spoken. Times are relative to the audio passed in.</summary>
public interface IWordTranscriber
{
    Task<IReadOnlyList<TimedWord>> TranscribeAsync(float[] audio16k, CancellationToken ct = default);
}

/// <summary>A word as whisper.cpp gives it: its segment times, its DTW anchor (null without DTW), and its text.</summary>
public sealed record WhisperSegment(double Start, double End, double? Anchor, string Text);

/// <summary>
/// Local Whisper (whisper.cpp through Whisper.net) with word times. One word per segment (split on word, maximum
/// segment length 1, token timestamps on), which is whisper.cpp's own word-level mode; punctuation stays on the word
/// it follows, so sentence ends can be read from the text.
/// <para>
/// whisper.cpp's segment times are poor at word level: on the stand-in session they put words up to a second early and
/// smeared them over a 1.5 s pause, so words landed inside the pause. With DTW timestamps (cross-attention alignment
/// heads, available for the standard models) each word gets an anchor near its onset, typically 50 to 150 ms late. So
/// with DTW each word spans from its anchor less <see cref="AnchorLeadSeconds"/> to the next word's start (the last word
/// to the end of the audio): contiguous spans whose boundaries fall in the silence before each word. Trimming each span
/// to the windows the VAD calls voiced (the harness's own word-edge correction) then gives the edges.
/// </para>
/// </summary>
public sealed partial class WhisperWordTranscriber : IWordTranscriber, IAsyncDisposable
{
    /// <summary>How far before its DTW anchor a word is taken to start.</summary>
    public const double AnchorLeadSeconds = 0.2;

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;

    /// <param name="dropFillers">For testing only: leave out the words <see cref="Score.IsFiller"/> recognises before they are placed,
    /// as if Whisper had not written them (it often does not). The word before a dropped filler then spans over it, as it does
    /// when Whisper drops one on its own.</param>
    public WhisperWordTranscriber(string modelPath, bool dtw = true, string language = "en", bool dropFillers = false)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("Whisper model is missing. Run: bspeak model pull", modelPath);
        var preset = dtw ? PresetFor(modelPath) : WhisperAlignmentHeadsPreset.None;
        UsesDtw = preset != WhisperAlignmentHeadsPreset.None;
        DropsFillers = dropFillers;
        _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseDtwTimeStamps = UsesDtw, HeadsPreset = preset });
        _processor = _factory.CreateBuilder()
            .WithLanguage(language)
            .WithNoContext()
            .WithTokenTimestamps()
            .SplitOnWord()
            .WithMaxSegmentLength(1)
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 4, 16))
            .Build();
    }

    /// <summary>True when words are placed by DTW anchors; false when by whisper.cpp's segment times.</summary>
    public bool UsesDtw { get; }

    /// <summary>True when filler words are left out on purpose (testing); see the constructor.</summary>
    public bool DropsFillers { get; }

    /// <summary>The model to use when none is given: large-v3-turbo if it is installed, else small.en.</summary>
    public static string DefaultModelPath
    {
        get
        {
            var dir = Path.GetDirectoryName(VadCache.DefaultModelPath)!;
            foreach (var name in new[] { "ggml-large-v3-turbo.bin", "ggml-large-v3-turbo-q8_0.bin", "ggml-large-v3-turbo-q5_0.bin", "ggml-small.en.bin" })
                if (File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
            return Path.Combine(dir, "ggml-small.en.bin");
        }
    }

    /// <summary>DTW alignment heads for a model, by its ggml file name; None when it is not a standard model.</summary>
    public static WhisperAlignmentHeadsPreset PresetFor(string modelPath)
    {
        var name = Path.GetFileNameWithoutExtension(modelPath).ToLowerInvariant();
        if (name.StartsWith("ggml-")) name = name[5..];
        name = QuantSuffix().Replace(name, "");
        return name switch
        {
            "tiny.en" => WhisperAlignmentHeadsPreset.TinyEn,
            "tiny" => WhisperAlignmentHeadsPreset.Tiny,
            "base.en" => WhisperAlignmentHeadsPreset.BaseEn,
            "base" => WhisperAlignmentHeadsPreset.Base,
            "small.en" => WhisperAlignmentHeadsPreset.SmallEn,
            "small" => WhisperAlignmentHeadsPreset.Small,
            "medium.en" => WhisperAlignmentHeadsPreset.MediumEn,
            "medium" => WhisperAlignmentHeadsPreset.Medium,
            "large-v1" => WhisperAlignmentHeadsPreset.LargeV1,
            "large-v2" => WhisperAlignmentHeadsPreset.LargeV2,
            "large-v3" => WhisperAlignmentHeadsPreset.LargeV3,
            "large-v3-turbo" => WhisperAlignmentHeadsPreset.LargeV3Turbo,
            _ => WhisperAlignmentHeadsPreset.None,
        };
    }

    [GeneratedRegex(@"-q\d.*$")]
    private static partial Regex QuantSuffix();

    public async Task<IReadOnlyList<TimedWord>> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
    {
        var segments = new List<WhisperSegment>();
        await foreach (var segment in _processor.ProcessAsync(audio16k, ct))
        {
            double? anchor = null;
            if (UsesDtw)
            {
                var token = segment.Tokens.FirstOrDefault(t => t.Text is { } x && x.Any(char.IsLetterOrDigit) && !x.TrimStart().StartsWith('['));
                if (token is not null) anchor = token.DtwTimestamp / 100.0;
            }
            segments.Add(new WhisperSegment(segment.Start.TotalSeconds, segment.End.TotalSeconds, anchor, segment.Text));
        }
        return Words(DropsFillers ? WithoutFillers(segments) : segments, audio16k.Length / (double)Replay.SampleRate);
    }

    /// <summary>
    /// The segments without filler words (<see cref="Score.IsFiller"/>) and the punctuation that follows one, so that
    /// "Thursday." "Um" "." keeps "Thursday." as it was.
    /// </summary>
    public static IReadOnlyList<WhisperSegment> WithoutFillers(IEnumerable<WhisperSegment> segments)
    {
        var kept = new List<WhisperSegment>();
        var dropping = false;
        foreach (var s in segments)
        {
            if (Score.IsFiller(s.Text)) { dropping = true; continue; }
            if (dropping && !s.Text.Any(char.IsLetterOrDigit)) continue;
            dropping = false;
            kept.Add(s);
        }
        return kept;
    }

    [GeneratedRegex(@"^\s*(\[[^\]]*\]|\([^)]*\)|\*[^*]*\*)\s*$")]
    private static partial Regex Annotation();

    /// <summary>
    /// Cleans whisper.cpp's per-word segments and places them. Spaces are trimmed, annotations such as
    /// <c>[BLANK_AUDIO]</c> and <c>(laughs)</c> dropped, and a segment that is only punctuation joins the word before it,
    /// so "Thursday" "." reads as one word that ends a sentence. When every word has a DTW anchor, words span from
    /// anchor less <see cref="AnchorLeadSeconds"/> to the next word's start (kept in order), the last one to
    /// <paramref name="audioSeconds"/>; otherwise the segment times are used as given.
    /// </summary>
    public static IReadOnlyList<TimedWord> Words(IEnumerable<WhisperSegment> segments, double audioSeconds)
    {
        var words = new List<WhisperSegment>();
        foreach (var s in segments)
        {
            var text = s.Text.Trim();
            if (text.Length == 0 || Annotation().IsMatch(text)) continue;
            if (!text.Any(char.IsLetterOrDigit))
            {
                if (words.Count > 0) words[^1] = words[^1] with { Text = words[^1].Text + text, End = Math.Max(words[^1].End, s.End) };
                continue;
            }
            words.Add(s with { Text = text });
        }

        if (words.Count == 0 || words.Any(w => w.Anchor is null))
            return [.. words.Select(w => new TimedWord(w.Start, Math.Max(w.Start, w.End), w.Text))];

        var starts = new double[words.Count];
        for (var i = 0; i < words.Count; i++)
            starts[i] = Math.Clamp(Math.Max(words[i].Anchor!.Value - AnchorLeadSeconds, i > 0 ? starts[i - 1] : 0), 0, audioSeconds);
        return [.. words.Select((w, i) => new TimedWord(starts[i], i + 1 < words.Count ? starts[i + 1] : audioSeconds, w.Text))];
    }

    public async ValueTask DisposeAsync()
    {
        await _processor.DisposeAsync();
        _factory.Dispose();
    }
}
