using System.Runtime.CompilerServices;

namespace BSpeak.Infrastructure.Speech;

/// <summary>
/// Whisper log-mel features, matching transformers' <c>WhisperFeatureExtractor</c> (numpy path) for 16 kHz
/// audio: optional zero-mean unit-variance normalization of the waveform, a centered STFT with reflect
/// padding, a periodic Hann window of 400 samples, hop 160, power spectrum, 80 Slaney mel filters from
/// 0 to 8 kHz, the last frame dropped, log10 clamped at 1e-10, floored at (max - 8), then (x + 4) / 4.
/// The output is mel-major: <c>features[mel * frames + frame]</c>, ready for a [1, 80, frames] tensor.
/// </summary>
public static class WhisperFeatures
{
    public const int SampleRate = 16_000;
    public const int FftSize = 400;
    public const int HopLength = 160;
    public const int MelCount = 80;
    private const int Bins = FftSize / 2 + 1;

    // Slaney mel scale constants. Declared before the filters: static initializers run in textual order.
    private const double MinLogHertz = 1000.0, MinLogMel = 15.0;
    private static readonly double LogStep = 27.0 / Math.Log(6.4);

    private static readonly double[] Window = HannPeriodic(FftSize);
    private static readonly MelFilter[] Filters = SlaneyMelFilters();

    /// <summary>The number of frames <see cref="Compute"/> produces for this many samples.</summary>
    public static int FrameCount(int samples) => samples / HopLength;

    /// <summary>Log-mel features for <paramref name="audio"/>, mel-major, <see cref="MelCount"/> x <see cref="FrameCount"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot loops: skip the slow first JIT tier, which a cold call would otherwise pay
    public static float[] Compute(ReadOnlySpan<float> audio, bool normalize)
    {
        if (audio.Length <= FftSize / 2) throw new ArgumentException($"Need more than {FftSize / 2} samples.", nameof(audio));
        var x = new double[audio.Length];
        for (var i = 0; i < x.Length; i++) x[i] = audio[i];
        if (normalize)
        {
            double mean = 0;
            for (var i = 0; i < x.Length; i++) mean += x[i];
            mean /= x.Length;
            double variance = 0;
            for (var i = 0; i < x.Length; i++) variance += (x[i] - mean) * (x[i] - mean);
            variance /= x.Length;
            var scale = 1 / Math.Sqrt(variance + 1e-7);
            // The reference normalizes in float32, so round to float here to land on the same values.
            for (var i = 0; i < x.Length; i++) x[i] = (float)((x[i] - mean) * scale);
        }

        // Centered frames over a reflect-padded signal; the extractor drops the last of the 1 + n / hop frames.
        var frames = FrameCount(x.Length);
        var pad = FftSize / 2;
        var features = new float[MelCount * frames];
        var frame = new double[FftSize];
        var power = new double[Bins];
        double[] re = new double[FftSize], im = new double[FftSize], re2 = new double[FftSize], im2 = new double[FftSize];
        var max = double.NegativeInfinity;
        for (var t = 0; t < frames; t++)
        {
            var start = t * HopLength - pad;
            for (var j = 0; j < FftSize; j++) frame[j] = x[Reflect(start + j, x.Length)] * Window[j];
            PowerSpectrum(frame, re, im, re2, im2, power);
            for (var m = 0; m < MelCount; m++)
            {
                var f = Filters[m];
                double sum = 0;
                for (var k = 0; k < f.Weights.Length; k++) sum += f.Weights[k] * power[f.First + k];
                var log = Math.Log10(Math.Max(sum, 1e-10));
                features[m * frames + t] = (float)log;
                if (log > max) max = log;
            }
        }

        var floor = max - 8.0;
        for (var i = 0; i < features.Length; i++) features[i] = (float)((Math.Max(features[i], floor) + 4.0) / 4.0);
        return features;
    }

    private static int Reflect(int i, int n)
    {
        if (i < 0) return -i;
        if (i >= n) return 2 * (n - 1) - i;
        return i;
    }

    /// <summary>
    /// One step of a mixed-radix decimation in time FFT: blocks of <see cref="N"/> built from <see cref="P"/>
    /// interleaved sub-transforms of <see cref="M"/>, with the twiddles <c>exp(-2 pi i r k / N)</c> at [r * N + k].
    /// </summary>
    private sealed record Stage(int P, int M, int N, double[] TwRe, double[] TwIm);

    // 400 = 2^4 * 5^2. Split by these factors in this order; the stages run from the last split back up.
    private static readonly int[] Factors = [2, 2, 2, 2, 5, 5];
    private static readonly int[] InputOrder = BuildInputOrder();
    private static readonly Stage[] Stages = BuildStages();

    /// <summary>Which input sample lands in each slot once every split has been applied (mixed-radix digit reversal).</summary>
    private static int[] BuildInputOrder()
    {
        var order = new List<int>(FftSize);
        void Walk(int offset, int stride, int level)
        {
            if (level == Factors.Length) { order.Add(offset); return; }
            for (var r = 0; r < Factors[level]; r++) Walk(offset + r * stride, stride * Factors[level], level + 1);
        }
        Walk(0, 1, 0);
        return [.. order];
    }

    private static Stage[] BuildStages()
    {
        var stages = new List<Stage>();
        var n = 1;
        for (var level = Factors.Length - 1; level >= 0; level--)
        {
            var p = Factors[level];
            var m = n;
            n *= p;
            var twRe = new double[p * n];
            var twIm = new double[p * n];
            for (var r = 0; r < p; r++)
            for (var k = 0; k < n; k++)
            {
                var angle = 2 * Math.PI * (r * k % n) / n;
                twRe[r * n + k] = Math.Cos(angle);
                twIm[r * n + k] = -Math.Sin(angle);
            }
            stages.Add(new Stage(p, m, n, twRe, twIm));
        }
        return [.. stages];
    }

    /// <summary>The power spectrum of one real 400-sample frame: |X[k]|^2 for k in 0..200.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PowerSpectrum(double[] frame, double[] re, double[] im, double[] re2, double[] im2, double[] power)
    {
        for (var i = 0; i < FftSize; i++)
        {
            re[i] = frame[InputOrder[i]];
            im[i] = 0;
        }
        foreach (var s in Stages)
        {
            for (var b = 0; b < FftSize; b += s.N)
            for (var q = 0; q < s.P; q++)
            for (var k0 = 0; k0 < s.M; k0++)
            {
                var k = q * s.M + k0;
                double sumRe = 0, sumIm = 0;
                for (var r = 0; r < s.P; r++)
                {
                    double a = re[b + r * s.M + k0], c = im[b + r * s.M + k0], wr = s.TwRe[r * s.N + k], wi = s.TwIm[r * s.N + k];
                    sumRe += a * wr - c * wi;
                    sumIm += a * wi + c * wr;
                }
                re2[b + k] = sumRe;
                im2[b + k] = sumIm;
            }
            (re, re2) = (re2, re);
            (im, im2) = (im2, im);
        }
        for (var k = 0; k < Bins; k++) power[k] = re[k] * re[k] + im[k] * im[k];
    }

    private static double[] HannPeriodic(int n)
    {
        var w = new double[n];
        for (var i = 0; i < n; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
        return w;
    }

    private sealed record MelFilter(int First, double[] Weights);

    /// <summary>transformers' <c>mel_filter_bank(201, 80, 0, 8000, 16000, norm="slaney", mel_scale="slaney")</c>, stored sparsely.</summary>
    private static MelFilter[] SlaneyMelFilters()
    {
        var melMin = HertzToMel(0);
        var melMax = HertzToMel(SampleRate / 2.0);
        var edges = new double[MelCount + 2];
        for (var i = 0; i < edges.Length; i++) edges[i] = MelToHertz(melMin + (melMax - melMin) * i / (MelCount + 1));

        var filters = new MelFilter[MelCount];
        for (var m = 0; m < MelCount; m++)
        {
            var weights = new double[Bins];
            var enorm = 2.0 / (edges[m + 2] - edges[m]);
            for (var k = 0; k < Bins; k++)
            {
                var hz = (SampleRate / 2.0) * k / (Bins - 1);
                var down = (hz - edges[m]) / (edges[m + 1] - edges[m]);
                var up = (edges[m + 2] - hz) / (edges[m + 2] - edges[m + 1]);
                weights[k] = Math.Max(0, Math.Min(down, up)) * enorm;
            }
            var first = Array.FindIndex(weights, w => w > 0);
            var last = Array.FindLastIndex(weights, w => w > 0);
            filters[m] = first < 0 ? new MelFilter(0, []) : new MelFilter(first, weights[first..(last + 1)]);
        }
        return filters;
    }

    private static double HertzToMel(double hz) => hz >= MinLogHertz ? MinLogMel + Math.Log(hz / MinLogHertz) * LogStep : 3.0 * hz / 200.0;

    private static double MelToHertz(double mel) => mel >= MinLogMel ? MinLogHertz * Math.Exp((mel - MinLogMel) / LogStep) : 200.0 * mel / 3.0;
}
