namespace BSpeak.TurnEval;

/// <summary>
/// Tightens word times to where the wearer's channel actually carries voice. AMI word times are forced alignments
/// inside transcription segments and are contiguous: 92% of consecutive words touch, and a thinking pause is
/// absorbed into the word before or after it (an "Okay" lasting 1.4 s). Without this, pauses inside a turn are
/// invisible in the ground truth and turn ends are late. Each word keeps its place and text; only its edges move
/// inward to the first and last 32 ms window, inside the word, whose voice probability reaches the threshold.
/// A word with no such window is left as it was.
/// </summary>
public static class Alignment
{
    public const float DefaultThreshold = 0.5f;

    public static IReadOnlyList<EvalWord> TrimToVoice(IReadOnlyList<EvalWord> words, IReadOnlyList<float> probabilities, float threshold = DefaultThreshold)
    {
        var w = Replay.WindowSeconds;
        var result = new List<EvalWord>(words.Count);
        foreach (var word in words)
        {
            if (word.End <= word.Start) { result.Add(word); continue; }
            var first = Math.Max(0, (int)Math.Floor(word.Start / w));
            var last = Math.Min(probabilities.Count - 1, (int)Math.Ceiling(word.End / w) - 1);
            int lo = -1, hi = -1;
            for (var i = first; i <= last; i++)
            {
                if (probabilities[i] < threshold) continue;
                if (lo < 0) lo = i;
                hi = i;
            }
            result.Add(lo < 0 ? word : word with { Start = Math.Max(word.Start, lo * w), End = Math.Min(word.End, (hi + 1) * w) });
        }
        return result;
    }
}
