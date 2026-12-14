using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.TurnEval;

/// <summary>
/// Builds a stand-in session recording when no real one exists: a synthetic voice (a committed Kokoro fixture) as the
/// wearer, stitched with silence, a 1.5 s pause in the middle of the first sentence, and agent playback (silent in the
/// headset, as with a real headset) including one barge-in. The audio is run through the production
/// <see cref="Endpointer"/> with Silero and recorded by the production <see cref="TurnObserver"/> and
/// <see cref="SessionRecorder"/>, so the WAV and JSONL are exactly what a host would have written, live counts included.
/// </summary>
public static class StandInSession
{
    private const int Rate = Replay.SampleRate;

    /// <param name="fillerWav">Optional: a filler ("um") the wearer says alone after a fourth sentence, once the endpointer has
    /// committed it, before an agent answers. Whisper tends to write no word for it, which is what the candidate filler cut-off
    /// count (docs/turn-taking-eval.md) is for.</param>
    public static (string Wav, string Events) Build(string speechWav, string vadModel, string directory, double pauseSeconds = 1.5, string? fillerWav = null)
    {
        var (speech, rate) = WavAudio.Decode(File.ReadAllBytes(speechWav));
        if (rate != Rate) speech = Resampling.Resample(speech, rate, Rate);
        var pauseAt = QuietestPoint(speech, 0.35, 0.65);
        float[] Silence(double s) => new float[(int)(s * Rate)];

        // The script: what the wearer says, and where agents speak (in samples of the stitched audio).
        var audio = new List<float>();
        var playback = new List<(long Sample, DomainEvent Event)>();
        void Add(float[] a) => audio.AddRange(a);
        void Agent(string id, string who, double startAfter, double seconds, bool interruptedByNext = false)
        {
            Add(Silence(startAfter));
            playback.Add((audio.Count, new PlaybackStarted(id, who, "af_heart")));
            if (interruptedByNext) return;
            Add(Silence(seconds));
            playback.Add((audio.Count, new PlaybackFinished(id, who)));
        }

        Add(Silence(1.0));
        Add(speech[..pauseAt]); Add(Silence(pauseSeconds)); Add(speech[pauseAt..]);   // turn 1, a mid-sentence pause
        Agent("s1", "Atlas", 1.6, 3.0);                                                  // the agent answers
        Add(Silence(1.2));
        Add(speech);                                                                     // turn 2
        Agent("s2", "Atlas", 1.6, 0, interruptedByNext: true);                           // the agent answers ...
        Add(Silence(1.2));
        var bargeIn = audio.Count;
        Add(speech);                                                                     // ... and the wearer talks over it
        Agent("s3", "Atlas", 1.6, 2.5);
        if (fillerWav is not null)
        {
            var (filler, fillerRate) = WavAudio.Decode(File.ReadAllBytes(fillerWav));
            if (fillerRate != Rate) filler = Resampling.Resample(filler, fillerRate, Rate);
            Add(Silence(1.2));
            Add(speech);                                                                 // turn 4, a whole sentence
            Add(Silence(1.0));                                                           // committed after 0.75 s of it
            Add(filler);                                                                 // then only "um", and quiet
            Agent("s4", "Atlas", 1.6, 2.5);                                              // until the agent answers
        }
        Add(Silence(1.0));

        // A faint noise floor, as a real microphone has, so silence is not digital zeros.
        var rng = new Random(7);
        var samples = audio.Select(s => s + (float)(rng.NextDouble() - 0.5) * 2e-4f).ToArray();

        var options = new AudioOptions { DeviceSampleRate = Rate };
        var recorder = SessionRecorder.Start(directory, DateTimeOffset.Now, NullLogger.Instance);
        var observer = new TurnObserver(new TurnMetrics(), NullLogger.Instance, recorder, options);
        var endpointer = new Endpointer(options);
        using var vad = new SileroVad(vadModel);
        vad.Reset();
        var windows = Replay.Windows(samples);
        var nextEvent = 0;
        var interrupted = false;
        for (var i = 0; i < windows.Length; i++)
        {
            var at = (long)i * Endpointer.WindowSamples;
            while (nextEvent < playback.Count && playback[nextEvent].Sample <= at) observer.Room(playback[nextEvent++].Event);
            var result = endpointer.Process(windows[i], vad.Probability(windows[i]));
            observer.Window(windows[i], result);
            if (result.Kind == EndpointKind.Committed) observer.Transcribed("(stand-in: not transcribed live)");
            // The room stops an agent when the wearer is heard over it.
            if (!interrupted && result.Kind == EndpointKind.Onset && at >= bargeIn)
            {
                observer.Room(new SpeechInterrupted("s2", "Atlas", 0, ""));
                interrupted = true;
            }
        }
        observer.Dispose();
        return (recorder.WavPath, recorder.EventsPath);
    }

    /// <summary>The middle of the quietest 20 ms between the two fractions of the clip.</summary>
    private static int QuietestPoint(float[] speech, double from, double to)
    {
        var hop = Rate / 50;
        var best = (int)(speech.Length * from);
        var bestEnergy = double.MaxValue;
        for (var start = (int)(speech.Length * from); start + hop < speech.Length * to; start += hop / 2)
        {
            var e = 0.0;
            for (var i = start; i < start + hop; i++) e += speech[i] * speech[i];
            if (e < bestEnergy) { bestEnergy = e; best = start + hop / 2; }
        }
        return best;
    }
}
