using System.Globalization;
using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval.Tests;

/// <summary>
/// The session importer on a synthetic session built here: tone bursts stand in for the wearer's words, a fake
/// transcriber "hears" each burst as the next word of a script, and the JSONL is written by hand in the format the
/// host writes. No owner audio, no Whisper, no Silero: the voice probability is plain energy.
/// </summary>
public sealed class SessionImportTests
{
    private const int Rate = 16_000;

    /// <summary>The wearer's words: (start, end, text). Turn 1 has a 1.5 s pause after "going".</summary>
    private static (double Start, double End, string Text)[] Script(double pause) =>
    [
        (1.0, 1.3, "I"), (1.4, 1.7, "was"), (1.8, 2.1, "going"),
        (2.1 + pause, 2.4 + pause, "to"), (2.5 + pause, 2.8 + pause, "say"), (2.9 + pause, 3.2 + pause, "that."),
        (9.0, 9.3, "Okay"), (9.4, 9.7, "thanks."),
        (12.0, 12.3, "wait"), (12.4, 12.7, "stop."),
    ];

    private const double SessionSeconds = 14.0;

    private static float[] Audio(IEnumerable<(double Start, double End, string Text)> words)
    {
        var samples = new float[(int)(SessionSeconds * Rate)];
        foreach (var (start, end, _) in words)
            for (var i = (int)(start * Rate); i < (int)(end * Rate); i++)
                samples[i] = 0.3f * MathF.Sin(2 * MathF.PI * 220 * i / Rate);
        return samples;
    }

    private static long S(double seconds) => (long)Math.Round(seconds * Rate);

    /// <summary>The JSONL a host would write: agent A answers turn 1, agent B is interrupted by turn 3.</summary>
    private static string Jsonl(bool withEnd = true)
    {
        var lines = new List<string>
        {
            """{"type":"session","sample":0,"at":"2026-12-13T22:03:06+00:00","version":1,"sampleRate":16000,"windowSamples":512,"wav":"session-x.wav","audio":"endpointer input: 16 kHz mono float32","endpointer":{"onsetThreshold":0.5,"offsetThreshold":0.3,"onsetMs":160,"minSpeechMs":300,"endOfTurnSilenceMs":750,"preRollMs":250,"maxUtteranceSeconds":45,"muteMicWhilePlaying":false,"deviceSampleRate":48000},"heuristics":{"cutOffWindowSeconds":2,"talkedOverWindowSeconds":1.5}}""",
            $$"""{"type":"onset","sample":{{S(1.16)}},"at":"x"}""",
            $$"""{"type":"playback-started","sample":{{S(6.0)}},"at":"x","speechId":"s1","participant":"Atlas"}""",
            $$"""{"type":"playback-finished","sample":{{S(8.0)}},"at":"x","speechId":"s1","participant":"Atlas"}""",
            $$"""{"type":"playback-started","sample":{{S(11.0)}},"at":"x","speechId":"s2","participant":"Nova"}""",
            $$"""{"type":"playback-interrupted","sample":{{S(12.2)}},"at":"x","speechId":"s2","participant":"Nova","heardThrough":0}""",
        };
        // Written out of order, as the format allows across threads: the importer sorts by sample.
        lines.Insert(2, $$"""{"type":"committed","sample":{{S(2.85)}},"at":"x","utterance":1,"startSample":{{S(0.75)}}}""");
        if (withEnd) lines.Add($$"""{"type":"end","sample":{{S(SessionSeconds)}},"at":"x","commits":4,"bargeIns":1,"probableCutOffs":1,"probableTalkedOver":0}""");
        else lines.Add("""{"type":"onset","sam""");  // the host died mid-line
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>Speech when a window is loud enough: deterministic, no model.</summary>
    private static float[] EnergyProbabilities(float[] samples) =>
        [.. Replay.Windows(samples).Select(w => Math.Sqrt(w.Sum(s => (double)s * s) / w.Length) > 0.01 ? 0.95f : 0.02f)];

    /// <summary>
    /// Hears every tone burst in the audio it is given as the next word of the script, with sample-accurate times
    /// relative to that audio, and also "hears" a hallucinated "Thank you." in the silence after the last burst, as
    /// Whisper does at the end of a chunk.
    /// </summary>
    private sealed class FakeTranscriber(IEnumerable<string?> script, bool stretchOverDropped = false) : IWordTranscriber
    {
        // A null entry is a burst Whisper hears and writes nothing for, as it does with "um".
        private readonly Queue<string?> _script = new(script);
        public List<double> ChunkSeconds { get; } = [];

        public Task<IReadOnlyList<TimedWord>> TranscribeAsync(float[] audio16k, CancellationToken ct = default)
        {
            ChunkSeconds.Add(audio16k.Length / (double)Rate);
            var words = new List<TimedWord>();
            int? start = null;
            var last = -1;
            for (var i = 0; i <= audio16k.Length; i++)
            {
                var loud = i < audio16k.Length && Math.Abs(audio16k[i]) > 0.01f;
                if (loud) { start ??= i; last = i; continue; }
                if (start is not null && (i == audio16k.Length || i - last > 400))
                {
                    var text = _script.Dequeue();
                    if (text is not null) words.Add(new TimedWord(start.Value / (double)Rate, (last + 1) / (double)Rate, text));
                    // As real placement does: the word before a dropped one spans up to the next word, over the dropped voice.
                    else if (stretchOverDropped && words.Count > 0) words[^1] = words[^1] with { End = (last + 1) / (double)Rate };
                    start = null;
                }
            }
            var tail = audio16k.Length / (double)Rate;
            if (words.Count > 0 && tail - words[^1].End >= 0.2)
                words.Add(new TimedWord(tail - 0.15, tail - 0.05, "Thank you."));
            return Task.FromResult<IReadOnlyList<TimedWord>>(words);
        }
    }

    private static async Task<(SessionImport Import, float[] Samples, float[] Probabilities)> Import(double pause = 1.5)
    {
        var script = Script(pause);
        var samples = Audio(script);
        var probabilities = EnergyProbabilities(samples);
        var import = await SessionImporter.ImportAsync("session-x", "session-x.wav", samples, SessionEvent.Parse(Jsonl()),
            probabilities, new FakeTranscriber(script.Select(w => w.Text)));
        return (import, samples, probabilities);
    }

    [Fact]
    public async Task The_importer_produces_the_wearers_words_in_the_session_clock_and_drops_the_hallucination()
    {
        var (import, _, _) = await Import();
        var r = import.Recording;

        Assert.Equal(["I", "was", "going", "to", "say", "that.", "Okay", "thanks.", "wait", "stop."], r.Words.Select(w => w.Text));
        foreach (var (word, expected) in r.Words.Zip(Script(1.5)))
        {
            Assert.Equal(expected.Start, word.Start, 0.04);
            Assert.Equal(expected.End, word.End, 0.04);
        }
        Assert.Equal(3, import.Chunks.Count);                  // speech 1.0-3.6+, 9.0-9.7, 12.0-12.7: gaps of 2 s or more split
        Assert.Equal(3, import.WordsDroppedOverSilence);       // one "Thank you." per chunk
        Assert.True(r.Words.Single(w => w.Text == "that.").EndsSentence);
        Assert.False(r.Words.Single(w => w.Text == "going").EndsSentence);
    }

    [Fact]
    public async Task The_importer_takes_agent_spans_from_playback_events_and_the_live_counts_from_the_end_event()
    {
        var (import, _, _) = await Import();
        var r = import.Recording;

        Assert.Equal([new EvalSpurt(6.0, 8.0, "Atlas"), new EvalSpurt(11.0, 12.2, "Nova")], r.Others);
        Assert.Equal(TurnRules.OneHuman(), r.Turns);
        Assert.Equal((4, 1, 1, 0), (r.Live!.Commits, r.Live.BargeIns, r.Live.ProbableCutOffs, r.Live.ProbableTalkedOver));
        Assert.Equal(750, r.Live.Endpointer["endOfTurnSilenceMs"]);
        Assert.False(r.Live.MuteMicWhilePlaying);
    }

    [Fact]
    public async Task An_early_commit_is_told_from_a_timed_one_and_a_recording_from_before_them_still_imports()
    {
        var old = await Import();
        Assert.Null(old.Import.Recording.Live!.EarlyEnds);

        var jsonl = Jsonl()
            .Replace("\"heuristics\":", "\"earlyEnd\":{\"minSilenceMs\":600,\"threshold\":0.7,\"recheckMs\":100},\"heuristics\":")
            .Replace("\"utterance\":1,", "\"utterance\":1,\"earlyAfterMs\":608,");
        var script = Script(1.5);
        var samples = Audio(script);
        var import = await SessionImporter.ImportAsync("session-x", "session-x.wav", samples, SessionEvent.Parse(jsonl),
            EnergyProbabilities(samples), new FakeTranscriber(script.Select(w => w.Text)));
        Assert.Equal(1, import.Recording.Live!.EarlyEnds);
        // The speech end estimated from that commit counts its own silence back, not the setting's 750 ms.
        var timed = old.Import.Timing.Single(t => t.Edge == "word end vs commit");
        var early = import.Timing.Single(t => t.Edge == "word end vs commit");
        Assert.Equal(timed.TrimmedMedian - (0.750 - 0.608), early.TrimmedMedian, 3);
    }

    [Fact]
    public async Task A_session_round_trips_through_the_corpus_format()
    {
        var (import, samples, _) = await Import();
        var dir = Directory.CreateTempSubdirectory("bspeak-sessions-").FullName;
        try
        {
            SessionImporter.Save(import, samples, dir);
            var loaded = Assert.Single(Corpus.LoadAll(dir));
            Assert.Equal(import.Recording.Words, loaded.Words);
            Assert.Equal(import.Recording.Others, loaded.Others);
            Assert.Equal(import.Recording.Turns, loaded.Turns);
            Assert.Equal(import.Recording.Live!.ProbableCutOffs, loaded.Live!.ProbableCutOffs);
            var (decoded, rate) = BSpeak.Infrastructure.Speech.WavAudio.Decode(File.ReadAllBytes(loaded.AudioPath));
            Assert.Equal(16_000, rate);
            Assert.Equal(samples, decoded);                     // the harness reads the float WAV sample for sample
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Scores a recording the way <c>run</c> does, at today's defaults.</summary>
    private static (Score Score, ReplayResult Replay, IReadOnlyList<TrueTurn> Turns) ScoreToday(EvalRecording r, float[] samples, float[] probabilities)
    {
        var windows = Replay.Windows(samples);
        var mask = Replay.OthersOnlyMask(windows.Length, r.Words, r.Others);
        var masked = probabilities.Select((p, i) => mask[i] ? 0f : p).ToArray();
        var words = Alignment.TrimToVoice(r.Words, masked);
        var turns = Turns.Build(words, r.Others, r.Turns);
        var options = new AudioOptions();
        var result = Replay.Run(new SilenceStrategy(options), windows, probabilities, mask);
        return (Score.Compute(r.Id, words, r.Others, turns, result.Commits, result.Abandoned, options.MaxUtteranceSeconds, result.Floors), result, turns);
    }

    [Fact]
    public async Task A_mid_thought_pause_is_exactly_one_cut_off_in_the_scored_output()
    {
        var (import, samples, probabilities) = await Import(pause: 1.5);
        var (score, replay, turns) = ScoreToday(import.Recording, samples, probabilities);

        Assert.Equal(3, turns.Count);                           // each agent start ends a turn; the barge-in is one turn
        Assert.Equal(1, score.CutOffs);
        var cut = Assert.Single(score.CutOffEvents);
        Assert.InRange(cut.Time, 2.1 + 0.7, 2.1 + 1.5);         // in the pause, after 750 ms of silence (to the window)
        Assert.Equal(0, cut.Turn.First);
        Assert.Equal(4, score.Commits);
        Assert.Equal(1, SessionImporter.LiveRuleCutOffs(replay.Commits, import.Recording.Words, import.Recording.Others));
    }

    [Fact]
    public async Task Without_the_long_pause_nothing_is_cut_off()
    {
        var (import, samples, probabilities) = await Import(pause: 0.1);
        var (score, _, _) = ScoreToday(import.Recording, samples, probabilities);
        Assert.Equal(0, score.CutOffs);
        Assert.Equal(3, score.Commits);
    }

    /// <summary>
    /// "I was going", a pause the endpointer commits in, then only a filler (0.7 s after the commit), then quiet until
    /// an agent answers at 6.0. During the answer the wearer coughs, and later a 0.2 s noise is abandoned.
    /// </summary>
    private static async Task<(SessionImport Import, float[] Samples, float[] Probabilities)> ImportFillerResumption(string? filler, bool stretch = false)
    {
        (double Start, double End, string? Text)[] script =
        [
            (1.0, 1.3, "I"), (1.4, 1.7, "was"), (1.8, 2.1, "going"),
            (3.6, 4.0, filler),        // the resumption: only a filler
            (7.0, 7.4, null),          // a cough over the agent
            (10.0, 10.2, null),        // too short to be speech
            (12.0, 12.3, "Okay."),
        ];
        var samples = Audio(script.Select(w => (w.Start, w.End, w.Text ?? "")));
        var probabilities = EnergyProbabilities(samples);
        var jsonl = string.Join("\n",
            """{"type":"session","sample":0,"at":"x","version":1,"sampleRate":16000,"windowSamples":512,"endpointer":{"onsetMs":160,"endOfTurnSilenceMs":750}}""",
            $$"""{"type":"onset","sample":{{S(1.16)}},"at":"x"}""",
            $$"""{"type":"committed","sample":{{S(2.85)}},"at":"x","utterance":1,"startSample":{{S(0.75)}}}""",
            $$"""{"type":"onset","sample":{{S(3.76)}},"at":"x"}""",
            $$"""{"type":"committed","sample":{{S(4.75)}},"at":"x","utterance":2,"startSample":{{S(3.35)}}}""",
            $$"""{"type":"playback-started","sample":{{S(6.0)}},"at":"x","speechId":"s1","participant":"Atlas"}""",
            $$"""{"type":"onset","sample":{{S(7.16)}},"at":"x"}""",
            $$"""{"type":"committed","sample":{{S(8.15)}},"at":"x","utterance":3,"startSample":{{S(6.75)}}}""",
            $$"""{"type":"playback-finished","sample":{{S(9.0)}},"at":"x","speechId":"s1","participant":"Atlas"}""",
            $$"""{"type":"onset","sample":{{S(10.16)}},"at":"x"}""",
            $$"""{"type":"abandoned","sample":{{S(10.3)}},"at":"x"}""",
            $$"""{"type":"onset","sample":{{S(12.16)}},"at":"x"}""",
            $$"""{"type":"committed","sample":{{S(13.05)}},"at":"x","utterance":4,"startSample":{{S(11.75)}}}""",
            $$"""{"type":"end","sample":{{S(SessionSeconds)}},"at":"x","commits":4,"bargeIns":1,"probableCutOffs":0,"probableTalkedOver":0}""");
        var import = await SessionImporter.ImportAsync("session-f", "session-f.wav", samples, SessionEvent.Parse(jsonl),
            probabilities, new FakeTranscriber(script.Select(w => w.Text), stretch));
        return (import, samples, probabilities);
    }

    private static IReadOnlyList<CutOffEvent> FillerCutOffs(EvalRecording r, float[] samples, float[] probabilities, ReplayResult replay)
    {
        var mask = Replay.OthersOnlyMask(Replay.Windows(samples).Length, r.Words, r.Others);
        var masked = probabilities.Select((p, i) => mask[i] ? 0f : p).ToArray();
        return SessionImporter.FillerCutOffs(r.Id, Alignment.TrimToVoice(r.Words, masked), r.Others, r.Turns!, r.Live!.Unworded, masked, replay.Commits);
    }

    [Fact]
    public async Task A_resumption_made_only_of_a_filler_Whisper_dropped_is_a_candidate_filler_cut_off_kept_apart_from_the_harness_count()
    {
        var (import, samples, probabilities) = await ImportFillerResumption(filler: null);
        var r = import.Recording;

        Assert.Equal(["I", "was", "going", "Okay."], r.Words.Select(w => w.Text));
        Assert.Equal(
            [new UnwordedSpan(3.6, 4.0, true), new UnwordedSpan(7.0, 7.4, true), new UnwordedSpan(10.0, 10.3, false)],
            r.Live!.Unworded);

        var (score, replay, _) = ScoreToday(r, samples, probabilities);
        Assert.Equal(0, score.CutOffs);                         // Whisper's words end the turn at "going": the commit closes it

        var candidate = Assert.Single(FillerCutOffs(r, samples, probabilities, replay));
        Assert.InRange(candidate.Time, 2.1 + 0.7, 2.1 + 1.0);  // the commit in the pause before the filler
        // The cough is not one: the agent started first. The abandoned noise is not scored.
        Assert.Contains("candidate fillers): 2 committed (3.60-4.00 s, 7.00-7.40 s), 1 abandoned", SessionImporter.Describe(import));
    }

    [Fact]
    public async Task The_filler_is_found_when_the_word_before_it_was_stretched_over_it()
    {
        // What real placement does when Whisper drops a filler in the same chunk: "going" runs on over the "um".
        var (import, samples, probabilities) = await ImportFillerResumption(filler: null, stretch: true);
        var r = import.Recording;

        Assert.Equal(4.0, r.Words.Single(w => w.Text == "going").End, 0.04);
        Assert.Contains(new UnwordedSpan(3.6, 4.0, true), r.Live!.Unworded);
        var (score, replay, _) = ScoreToday(r, samples, probabilities);
        Assert.Equal(0, score.CutOffs);
        Assert.Single(FillerCutOffs(r, samples, probabilities, replay));
    }

    [Fact]
    public async Task Had_Whisper_written_the_filler_the_harness_would_count_the_same_commit_as_a_filler_only_cut_off()
    {
        var (dropped, samples, probabilities) = await ImportFillerResumption(filler: null);
        var (kept, _, _) = await ImportFillerResumption(filler: "um");

        var (score, replay, _) = ScoreToday(kept.Recording, samples, probabilities);
        var cut = Assert.Single(score.CutOffEvents);
        Assert.Equal(1, score.CutOffsBeforeFillerOnly);
        Assert.Equal(cut.Time, Assert.Single(FillerCutOffs(dropped.Recording, samples, probabilities, ScoreToday(dropped.Recording, samples, probabilities).Replay)).Time);
        Assert.Empty(FillerCutOffs(kept.Recording, samples, probabilities, replay));  // a written "um" is a word, not a candidate
        Assert.DoesNotContain(kept.Recording.Live!.Unworded, u => u.Start == 3.6);
    }

    [Fact]
    public async Task Unworded_spans_round_trip_and_an_old_import_loads_with_none()
    {
        var (import, samples, _) = await ImportFillerResumption(filler: null);
        var dir = Directory.CreateTempSubdirectory("bspeak-sessions-").FullName;
        try
        {
            SessionImporter.Save(import, samples, dir);
            var loaded = Assert.Single(Corpus.LoadAll(dir));
            Assert.Equal(import.Recording.Live!.Unworded, loaded.Live!.Unworded);

            var json = Path.Combine(dir, "session-f.json");
            File.WriteAllText(json, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(json), @",""unworded"":\[[^\]]*\]", ""));
            Assert.DoesNotContain("unworded", File.ReadAllText(json));
            Assert.Empty(Corpus.Load(json).Live!.Unworded);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_torn_jsonl_with_no_end_event_still_imports_and_open_playback_runs_to_the_end()
    {
        var events = SessionEvent.Parse(Jsonl(withEnd: false).Replace(
            $$"""{"type":"playback-interrupted","sample":{{S(12.2)}},"at":"x","speechId":"s2","participant":"Nova","heardThrough":0}""", ""));
        Assert.Equal("session", events[0].Type);
        Assert.Equal(S(2.85), events.Single(e => e.Type == "committed").Sample);
        Assert.True(events.Zip(events.Skip(1)).All(p => p.First.Sample <= p.Second.Sample));

        var spans = SessionImporter.AgentSpans(events, SessionSeconds);
        Assert.Equal([new EvalSpurt(6.0, 8.0, "Atlas"), new EvalSpurt(11.0, SessionSeconds, "Nova")], spans);
        Assert.DoesNotContain(events, e => e.Type == "end");
    }

    [Fact]
    public void With_no_end_event_the_live_counts_come_from_the_events()
    {
        var jsonl = Jsonl(withEnd: false)
            + $$"""{"type":"onset","sample":{{S(12.1)}},"at":"x"}""" + "\n"
            + $$"""{"type":"committed","sample":{{S(13.0)}},"at":"x","utterance":2,"startSample":{{S(11.8)}}}""" + "\n"
            + $$"""{"type":"probable-cut-off","sample":{{S(13.0)}},"at":"x","utterance":2,"resumedAfterSeconds":0.5}""" + "\n";
        var live = SessionImporter.CountsFromEvents(SessionEvent.Parse(jsonl), new Dictionary<string, double>(), mute: false);

        // Two commits; the onset at 12.1 s came while Nova was playing (11.0 to 12.2 s), the one at 1.16 s while nobody was.
        Assert.Equal((2, 1, 1, 0), (live.Commits, live.BargeIns, live.ProbableCutOffs, live.ProbableTalkedOver));
        Assert.True(live.CountedFromEvents);
    }

    [Fact]
    public void A_word_stretched_over_a_silence_is_clipped_where_the_silence_begins_and_a_whole_word_is_left_alone()
    {
        var w = Replay.WindowSeconds;
        var p = new float[100];
        for (var i = 10; i < 20; i++) p[i] = 0.9f;  // the word
        for (var i = 40; i < 45; i++) p[i] = 0.9f;  // a filler Whisper dropped, after 0.64 s of silence
        var stretched = new EvalWord(10 * w, 45 * w, "Thursday.");

        Assert.Equal(20 * w, SessionChecks.ClipAtFirstGap(stretched, p).End, 6);
        Assert.Equal(20 * w, SessionChecks.LongestInnerSilence(stretched, p), 6);
        var whole = new EvalWord(10 * w, 20 * w, "Thursday.");
        Assert.Equal(whole, SessionChecks.ClipAtFirstGap(whole, p));
        Assert.Equal(0, SessionChecks.LongestInnerSilence(whole, p));
    }

    [Fact]
    public void Session_checks_find_agent_speech_in_the_mic_and_how_soon_the_wearer_resumed()
    {
        var w = Replay.WindowSeconds;
        var p = new float[(int)(20 / w)];
        void Voice(double from, double to) { for (var i = (int)(from / w); i < (int)(to / w); i++) p[i] = 0.9f; }
        Voice(1.0, 2.0);   // "one two."
        Voice(3.5, 4.0);   // "three." resumed 0.7 s after the first commit
        Voice(10.0, 10.5); // the agent's voice reaching the mic, with no wearer word near it
        EvalWord[] words = [new(1.0, 1.5, "one"), new(1.5, 2.0, "two."), new(3.5, 4.0, "three.")];
        EvalSpurt[] agents = [new(8.0, 12.0, "Atlas")];
        Commit[] commits = [new(2.8, 0.75), new(4.8, 3.25)];

        var c = SessionChecks.Compute(words, agents, p, commits, onsetThreshold: 0.5f, shipSilenceSeconds: 0.75);

        Assert.Equal(125, c.AgentWindows);  // 8.0 to 12.0 s
        Assert.Equal(16, c.LeakWindows);    // windows 312 to 327
        Assert.Equal([0.7], c.ResumedAfter.Select(x => Math.Round(x, 3)));
        Assert.Equal(1, c.AgentFirst);
        Assert.Equal(0, c.WordsOverCommit);
    }

    [Fact]
    public void Session_checks_tell_a_noise_barge_in_from_speech_and_time_the_duck_and_the_stop()
    {
        var w = Replay.WindowSeconds;
        var p = new float[(int)(20 / w)];
        void Voice(int from, int count) { for (var i = from; i < from + count; i++) p[i] = 0.9f; }
        Voice(100, 6);     // a cough while the agent plays: onset at 5 windows, dropped (under 9)
        Voice(200, 30);    // the wearer interrupting: onset at 5 windows, confirmed at 9
        Voice(450, 30);    // speech with no agent playing: not a barge-in
        EvalSpurt[] agents = [new(80 * w, 205 * w, "Atlas")];
        var windows = Enumerable.Range(0, p.Length).Select(_ => new float[Endpointer.WindowSamples]).ToList();

        var c = new SessionChecks();
        c.AddBargeIns(windows, p, new AudioOptions(), agents);

        Assert.Equal(2, c.BargeIns.Count);
        var noise = c.BargeIns[0];
        Assert.False(noise.Speech);
        Assert.Equal(5 * w, noise.ToOnset, 6);
        Assert.Null(noise.ToConfirmed);
        var speech = c.BargeIns[1];
        Assert.True(speech.Speech);
        Assert.Equal(5 * w, speech.ToOnset, 6);       // 160 ms: where playback stopped before, and ducks now
        Assert.Equal(9 * w, speech.ToConfirmed!.Value, 6); // 288 ms: where it stops now
        Assert.Contains("2 dropped", new SessionChecks { BargeIns = { noise, noise } }.Describe("x"));
    }

    [Fact]
    public void Chunks_split_at_long_silences_pad_their_edges_and_cut_long_speech_without_gaps()
    {
        var w = Replay.WindowSeconds;
        var p = new float[(int)(70 / w)];
        void Speech(double from, double to) { for (var i = (int)(from / w); i < (int)(to / w); i++) p[i] = 0.9f; }
        Speech(1, 3);
        Speech(4, 5);        // 1 s after: same chunk
        Speech(8, 9);        // 3 s after: a new chunk
        Speech(10, 70);      // 60 s of unbroken speech: cut, at most 28 s a chunk
        var total = p.Length * 512;
        var chunks = SessionImporter.Chunks(p, total);

        Assert.True(chunks.Count >= 5);
        Assert.Equal(1 - SessionImporter.ChunkPadSeconds, chunks[0].StartSeconds, 0.04);
        Assert.Equal(5 + SessionImporter.ChunkPadSeconds, (chunks[0].End) / 16_000.0, 0.04);
        Assert.Equal(8 - SessionImporter.ChunkPadSeconds, chunks[1].StartSeconds, 0.04);
        Assert.All(chunks, c => Assert.InRange(c.Seconds, 0.1, SessionImporter.ChunkMaxSeconds + 2 * SessionImporter.ChunkPadSeconds));
        var longSpeech = chunks.Skip(2).ToList();
        Assert.Equal(10 - SessionImporter.ChunkPadSeconds, longSpeech[0].StartSeconds, 0.04);
        for (var i = 1; i < longSpeech.Count; i++) Assert.Equal(longSpeech[i - 1].End, longSpeech[i].Start); // cut, not padded
        Assert.Equal(total, longSpeech[^1].End);
    }

    [Fact]
    public void Live_rule_counts_a_quick_resume_but_not_one_after_an_agent_started_or_after_two_seconds()
    {
        EvalWord W(double s) => new(s, s + 0.3, "w");
        var words = new[] { W(1.0), W(3.0), W(10.0), W(20.0) };
        var others = new[] { new EvalSpurt(9.0, 9.5, "Atlas") };
        var commits = new[] { new Commit(2.0, 0.5), new Commit(8.5, 3.0), new Commit(17.0, 10.0) };
        // 2.0 -> 3.0: resumed in 1 s, a probable cut-off. 8.5 -> 10.0: an agent started first. 17.0 -> 20.0: 3 s later.
        Assert.Equal(1, SessionImporter.LiveRuleCutOffs(commits, words, others));
    }
}

/// <summary>The one-human turn rule: agents ending the wearer's turn by starting to speak, and the silence limit.</summary>
public sealed class OneHumanTurnTests
{
    private static EvalWord W(double start, double end, string text = "w") => new(start, end, text);

    [Fact]
    public void An_agent_starting_in_a_gap_ends_the_turn_however_short_it_is()
    {
        var words = new[] { W(0, 0.5), W(0.6, 1.0), W(3.0, 3.5) };
        var agent = new[] { new EvalSpurt(1.5, 1.9, "Atlas") };     // 0.4 s: a backchannel by the meeting rule
        Assert.Single(Turns.Build(words, agent));                    // AMI default: the turn goes on
        var turns = Turns.Build(words, agent, TurnRules.OneHuman());
        Assert.Equal([(0, 1), (2, 2)], turns.Select(t => (t.First, t.Last)));
    }

    [Fact]
    public void Talking_on_over_an_agent_is_one_turn_and_an_agent_starting_over_a_word_ends_it_after_that_word()
    {
        // The agent starts at 2.0 and the wearer barges in at 2.5, saying three words over it.
        var words = new[] { W(0, 0.5), W(2.5, 2.8), W(2.9, 3.2), W(3.3, 3.6) };
        var agent = new[] { new EvalSpurt(2.0, 3.0, "Atlas") };
        Assert.Equal([(0, 0), (1, 3)], Turns.Build(words, agent, TurnRules.OneHuman()).Select(t => (t.First, t.Last)));

        // An agent that starts while a word is being said ends the turn after that word.
        var over = new[] { new EvalSpurt(0.3, 2.0, "Atlas") };
        Assert.Equal([(0, 0), (1, 3)], Turns.Build(words, over, TurnRules.OneHuman()).Select(t => (t.First, t.Last)));
    }

    [Fact]
    public void A_long_enough_silence_ends_the_turn_and_a_shorter_one_does_not()
    {
        var words = new[] { W(0, 0.5), W(4.4, 4.8), W(10.0, 10.2) };   // gaps of 3.9 s and 5.2 s, nobody else speaks
        Assert.Equal([(0, 1), (2, 2)], Turns.Build(words, [], TurnRules.OneHuman()).Select(t => (t.First, t.Last)));
        Assert.Single(Turns.Build(words, []));                           // AMI default: no silence limit
    }
}

/// <summary>Placing whisper.cpp's per-word segments.</summary>
public sealed class WhisperWordTests
{
    [Fact]
    public void With_dtw_anchors_words_are_contiguous_spans_starting_before_their_anchor()
    {
        var segments = new[]
        {
            new WhisperSegment(0.0, 0.5, 1.43, " I"),
            new WhisperSegment(0.5, 0.6, 1.55, " was"),
            new WhisperSegment(0.6, 1.0, 1.73, " going"),
            new WhisperSegment(1.0, 1.0, 1.73, "."),
            new WhisperSegment(1.0, 1.1, null, "[BLANK_AUDIO]"),
            new WhisperSegment(1.1, 1.2, 3.91, " Then"),
        };
        var words = WhisperWordTranscriber.Words(segments, audioSeconds: 5.0);
        Assert.Equal(["I", "was", "going.", "Then"], words.Select(w => w.Text));
        var lead = WhisperWordTranscriber.AnchorLeadSeconds;
        double[] R(params double[] v) => [.. v.Select(x => Math.Round(x, 6))];
        Assert.Equal(R(1.43 - lead, 1.55 - lead, 1.73 - lead, 3.91 - lead), R([.. words.Select(w => w.Start)]));
        Assert.Equal(R(1.55 - lead, 1.73 - lead, 3.91 - lead, 5.0), R([.. words.Select(w => w.End)]));
    }

    [Fact]
    public void Dropping_fillers_for_testing_removes_them_and_their_punctuation_before_placement()
    {
        var segments = new[]
        {
            new WhisperSegment(0.0, 0.5, 1.0, " Thursday"),
            new WhisperSegment(0.5, 0.5, 1.0, "."),
            new WhisperSegment(0.5, 0.9, 2.0, " Um"),
            new WhisperSegment(0.9, 0.9, 2.0, "."),
            new WhisperSegment(0.9, 1.2, 3.0, " Right"),
        };
        var words = WhisperWordTranscriber.Words(WhisperWordTranscriber.WithoutFillers(segments), audioSeconds: 4.0);
        Assert.Equal(["Thursday.", "Right"], words.Select(w => w.Text));
        Assert.Equal(3.0 - WhisperWordTranscriber.AnchorLeadSeconds, words[0].End, 6);   // spans over where "Um" was
    }

    [Fact]
    public void Without_anchors_the_segment_times_are_used()
    {
        var words = WhisperWordTranscriber.Words([new WhisperSegment(0.2, 0.5, null, " Hi"), new WhisperSegment(0.5, 0.5, null, "!")], 1.0);
        Assert.Equal([new TimedWord(0.2, 0.5, "Hi!")], words);
    }

    [Theory]
    [InlineData("ggml-small.en.bin", Whisper.net.WhisperAlignmentHeadsPreset.SmallEn)]
    [InlineData("ggml-large-v3-turbo.bin", Whisper.net.WhisperAlignmentHeadsPreset.LargeV3Turbo)]
    [InlineData("ggml-large-v3-turbo-q5_0.bin", Whisper.net.WhisperAlignmentHeadsPreset.LargeV3Turbo)]
    [InlineData("my-finetune.bin", Whisper.net.WhisperAlignmentHeadsPreset.None)]
    public void Dtw_heads_are_chosen_by_model_file_name(string file, Whisper.net.WhisperAlignmentHeadsPreset expected) =>
        Assert.Equal(expected, WhisperWordTranscriber.PresetFor(Path.Combine("models", file)));
}
