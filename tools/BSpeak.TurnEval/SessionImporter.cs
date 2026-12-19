using System.Globalization;
using System.Text.Json;
using BSpeak.Infrastructure.Audio;

namespace BSpeak.TurnEval;

/// <summary>One line of a session JSONL (docs/session-recording.md).</summary>
public sealed record SessionEvent(string Type, long Sample, JsonElement Json)
{
    public double Seconds => Sample / (double)SessionRecorder.SampleRate;

    public string? String(string name) => Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public int? Int(string name) => Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    /// <summary>Reads a JSONL file (or its text), sorted by sample as the format asks; a torn last line is skipped.</summary>
    public static IReadOnlyList<SessionEvent> Parse(string jsonl)
    {
        var events = new List<SessionEvent>();
        foreach (var line in jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonElement e;
            try { e = JsonDocument.Parse(line).RootElement.Clone(); }
            catch (JsonException) { continue; } // the host died mid-line
            if (!e.TryGetProperty("type", out var type) || !e.TryGetProperty("sample", out var sample)) continue;
            events.Add(new SessionEvent(type.GetString() ?? "", sample.GetInt64(), e));
        }
        return [.. events.Select((e, i) => (e, i)).OrderBy(x => x.e.Sample).ThenBy(x => x.i).Select(x => x.e)];
    }
}

/// <summary>A stretch of the session audio sent to Whisper on its own, in samples.</summary>
public readonly record struct Chunk(int Start, int End)
{
    public double StartSeconds => Start / (double)Replay.SampleRate;
    public double Seconds => (End - Start) / (double)Replay.SampleRate;
}

/// <summary>How well Whisper's word edges agree with the live endpointer's own onsets and commits.</summary>
public sealed record TimingCheck(string Edge, int Events, int Matched, double RawMedian, double RawAbsP90, double TrimmedMedian, double TrimmedAbsP90);

/// <summary>What an import produced, and what it learned along the way.</summary>
public sealed record SessionImport(
    EvalRecording Recording,
    IReadOnlyList<Chunk> Chunks,
    int WordsDroppedOverSilence,
    int WordsMovedToVoice,
    int ZeroedWindows,
    IReadOnlyList<TimingCheck> Timing);

/// <summary>
/// Turns a b-speak session recording (session-*.wav plus session-*.jsonl, docs/session-recording.md) into the neutral
/// format. Nothing is labelled by hand in a session, so:
/// <list type="bullet">
/// <item>The wearer's words come from Whisper with word times (DTW anchors, see <see cref="WhisperWordTranscriber"/>). Only stretches the VAD calls speech are
/// transcribed, in chunks of at most <see cref="ChunkMaxSeconds"/> cut at silences, with times shifted back into the
/// session's clock. A word over audio the VAD calls silent everywhere (including windows the host zeroed while an agent
/// played) is dropped: that is where Whisper hallucinates ("Thank you."). Sentence ends come from Whisper's
/// punctuation. The stored word times are trimmed to voice (<see cref="Alignment.TrimToVoice"/>).</item>
/// <item>The others are the agents: each playback, from <c>playback-started</c> to its <c>playback-finished</c> or
/// <c>playback-interrupted</c> (or the end of the audio, if neither was written).</item>
/// <item>Turns follow <see cref="TurnRules.OneHuman"/>: an agent starting to speak ends the wearer's turn, and so
/// does a silence of <see cref="TurnRules.MaxPauseSeconds"/>.</item>
/// </list>
/// </summary>
public static class SessionImporter
{
    /// <summary>Voice probability that counts as speech for chunking and for the hallucination filter (Silero's standard).</summary>
    public const float SpeechThreshold = Alignment.DefaultThreshold;

    /// <summary>Whisper's window is 30 s; chunks stay under it so whisper.cpp never seeks inside one.</summary>
    public const double ChunkMaxSeconds = 28;

    /// <summary>Speech closer than this to the chunk so far joins it; a longer silence starts a new chunk.</summary>
    public const double ChunkJoinGapSeconds = 2.0;

    /// <summary>Audio kept on each side of a chunk's speech, so Whisper hears word onsets and endings whole.</summary>
    public const double ChunkPadSeconds = 0.25;

    /// <summary>The id of a session: the WAV's file name without its extension.</summary>
    public static string IdFor(string wavPath) => Path.GetFileNameWithoutExtension(wavPath);

    /// <summary>The JSONL next to a session WAV.</summary>
    public static string EventsPathFor(string wavPath) => Path.ChangeExtension(wavPath, ".jsonl");

    /// <summary>
    /// Speech regions (runs of windows at or above <see cref="SpeechThreshold"/>) grouped into chunks: a region joins
    /// the current chunk when it starts less than <see cref="ChunkJoinGapSeconds"/> after it ends and the chunk stays
    /// within <see cref="ChunkMaxSeconds"/>. A region too long on its own is cut at its least voiced window in the last
    /// third of the allowed length. Each chunk is padded by <see cref="ChunkPadSeconds"/>, except at a forced cut,
    /// where the two chunks meet exactly so no word is transcribed twice.
    /// </summary>
    public static IReadOnlyList<Chunk> Chunks(IReadOnlyList<float> probabilities, int totalSamples)
    {
        var w = Endpointer.WindowSamples;
        var maxWindows = (int)(ChunkMaxSeconds / Replay.WindowSeconds);
        var joinWindows = (int)Math.Ceiling(ChunkJoinGapSeconds / Replay.WindowSeconds);
        var pad = (int)(ChunkPadSeconds * Replay.SampleRate);

        // Regions of speech windows, [first, last] inclusive.
        var regions = new List<(int First, int Last)>();
        for (var i = 0; i < probabilities.Count; i++)
        {
            if (probabilities[i] < SpeechThreshold) continue;
            var j = i;
            while (j + 1 < probabilities.Count && probabilities[j + 1] >= SpeechThreshold) j++;
            regions.Add((i, j));
            i = j;
        }

        // Group into window ranges; each range knows whether its edges are forced cuts.
        var ranges = new List<(int First, int Last, bool CutBefore, bool CutAfter)>();
        (int First, int Last, bool CutBefore)? current = null;
        foreach (var region in regions)
        {
            var (first, last) = region;
            if (current is { } c && first - c.Last - 1 < joinWindows && last - c.First + 1 <= maxWindows)
            {
                current = (c.First, last, c.CutBefore);
                continue;
            }
            if (current is { } done) ranges.Add((done.First, done.Last, done.CutBefore, false));
            var cutBefore = false;
            while (last - first + 1 > maxWindows)
            {
                var from = first + maxWindows * 2 / 3;
                var to = first + maxWindows - 1;
                var cut = from;
                for (var k = from; k <= to; k++)
                    if (probabilities[k] < probabilities[cut]) cut = k;
                ranges.Add((first, cut, cutBefore, true));
                first = cut + 1;
                cutBefore = true;
            }
            current = (first, last, cutBefore);
        }
        if (current is { } tail) ranges.Add((tail.First, tail.Last, tail.CutBefore, false));

        return [.. ranges.Select(r => new Chunk(
            r.CutBefore ? r.First * w : Math.Max(0, r.First * w - pad),
            r.CutAfter ? (r.Last + 1) * w : Math.Min(totalSamples, (r.Last + 1) * w + pad)))];
    }

    /// <summary>
    /// Builds the neutral recording for one session. <paramref name="probabilities"/> are the VAD's per window
    /// (zeroed windows are treated as silent whatever it said). <paramref name="audioFile"/> is the WAV name the JSON
    /// points at.
    /// </summary>
    public static async Task<SessionImport> ImportAsync(
        string id,
        string audioFile,
        float[] samples,
        IReadOnlyList<SessionEvent> events,
        IReadOnlyList<float> probabilities,
        IWordTranscriber transcriber,
        TurnRules? rules = null,
        CancellationToken ct = default)
    {
        var windows = Replay.Windows(samples);
        var zeroed = 0;
        var p = new float[Math.Min(windows.Length, probabilities.Count)];
        for (var i = 0; i < p.Length; i++)
        {
            var silent = Array.TrueForAll(windows[i], s => s == 0f);
            if (silent) zeroed++;
            p[i] = silent ? 0f : probabilities[i];
        }

        var chunks = Chunks(p, samples.Length);
        var words = new List<EvalWord>();
        int dropped = 0, moved = 0;
        foreach (var chunk in chunks)
        {
            var heard = await transcriber.TranscribeAsync(samples[chunk.Start..chunk.End], ct);
            foreach (var t in heard)
            {
                var start = Math.Round(chunk.StartSeconds + Math.Clamp(t.Start, 0, chunk.Seconds), 3);
                var end = Math.Max(start, Math.Round(chunk.StartSeconds + Math.Clamp(t.End, 0, chunk.Seconds), 3));
                if (!Voiced(p, start, end))
                {
                    // A real word squeezed in just before the voice (a short word placed a little early, as DTW does with
                    // a quick "I") is put at the voice onset with no length. Anything else over silence is dropped: that
                    // includes words just after speech, which is where Whisper's "Thank you." appears.
                    if (FirstVoiced(p, end, end + NearVoiceSeconds) is { } after) start = end = after;
                    else { dropped++; continue; }
                    moved++;
                }
                words.Add(new EvalWord(start, end, t.Text));
            }
        }
        words = [.. words.OrderBy(w => w.Start)]; // stable: words that start together keep Whisper's order
        // The stored words are trimmed to voice here, with zeroed windows silent, so the JSON's times mean something on
        // their own; the harness trims again when it scores, which leaves them where they are.
        var trimmed = Alignment.TrimToVoice(words, p).Select(w => w with { Start = Math.Round(w.Start, 3), End = Math.Round(w.End, 3) }).ToList();

        var header = events.FirstOrDefault(e => e.Type == "session");
        var endpointer = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var mute = false;
        if (header is not null && header.Json.TryGetProperty("endpointer", out var ep) && ep.ValueKind == JsonValueKind.Object)
            foreach (var prop in ep.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number) endpointer[prop.Name] = prop.Value.GetDouble();
                else if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False && prop.Name.Equals("muteMicWhilePlaying", StringComparison.OrdinalIgnoreCase))
                    mute = prop.Value.GetBoolean();
            }
        var closing = events.LastOrDefault(e => e.Type == "end");
        var live = (closing is null
            ? CountsFromEvents(events, endpointer, mute)
            : new LiveSession(closing.Int("commits"), closing.Int("bargeIns"), closing.Int("probableCutOffs"), closing.Int("probableTalkedOver"), endpointer, mute))
            with { Unworded = UnwordedSpans(events, trimmed, endpointer), EarlyEnds = EarlyEnds(events) };

        var others = AgentSpans(events, samples.Length / (double)Replay.SampleRate);
        var recording = new EvalRecording(id, $"b-speak session recording {id}", "the owner's own recording: private, never commit or share", audioFile, trimmed, others)
        {
            Turns = rules ?? TurnRules.OneHuman(),
            Live = live,
        };

        var timing = TimingChecks(words, trimmed, events, endpointer);
        return new SessionImport(recording, chunks, dropped, moved, zeroed, timing);
    }

    /// <summary>How many commits ended early, or null when the header has no <c>earlyEnd</c> rule (an older host, or the rule was off).</summary>
    private static int? EarlyEnds(IReadOnlyList<SessionEvent> events) =>
        events.Any(e => e.Type == "session" && e.Json.TryGetProperty("earlyEnd", out _)) ? events.Count(e => e.Int("earlyAfterMs") is not null) : null;

    /// <summary>The silence a commit came after: its own when it ended early, otherwise the setting.</summary>
    private static double SilenceBefore(SessionEvent committed, double settingSeconds) =>
        committed.Int("earlyAfterMs") is { } ms ? ms / 1000.0 : settingSeconds;

    /// <summary>
    /// The live counts when the recording has no <c>end</c> event (the host died, or the session was still being
    /// recorded when it was copied): commits, <c>probable-cut-off</c> and <c>probable-talked-over</c> events as
    /// written, and barge-ins as onsets while an agent's playback was open. Flagged as counted from the events.
    /// </summary>
    public static LiveSession CountsFromEvents(IReadOnlyList<SessionEvent> events, IReadOnlyDictionary<string, double> endpointer, bool mute)
    {
        var playing = new HashSet<string>();
        int commits = 0, bargeIns = 0, cutOffs = 0, talkedOver = 0;
        foreach (var e in events)
            switch (e.Type)
            {
                case "playback-started": playing.Add(e.String("speechId") ?? ""); break;
                case "playback-finished" or "playback-interrupted": playing.Remove(e.String("speechId") ?? ""); break;
                case "onset" when playing.Count > 0: bargeIns++; break;
                case "committed": commits++; break;
                case "probable-cut-off": cutOffs++; break;
                case "probable-talked-over": talkedOver++; break;
            }
        return new LiveSession(commits, bargeIns, cutOffs, talkedOver, endpointer, mute) { CountedFromEvents = true };
    }

    /// <summary>A word over silence that ends this close before voice is moved onto the voice onset rather than dropped.</summary>
    public const double NearVoiceSeconds = 0.25;

    /// <summary>The start of the first voiced window that begins in [from, to), or null.</summary>
    private static double? FirstVoiced(IReadOnlyList<float> p, double from, double to)
    {
        for (var i = Math.Max(0, (int)Math.Ceiling(from / Replay.WindowSeconds - 1e-9)); i < p.Count && i * Replay.WindowSeconds < to; i++)
            if (p[i] >= SpeechThreshold) return Math.Round(i * Replay.WindowSeconds, 3);
        return null;
    }

    /// <summary>True when some window touching [start, end] is at or above <see cref="SpeechThreshold"/>.</summary>
    private static bool Voiced(IReadOnlyList<float> p, double start, double end)
    {
        var first = Math.Max(0, (int)Math.Floor(start / Replay.WindowSeconds));
        var last = Math.Min(p.Count - 1, Math.Max(first, (int)Math.Ceiling(end / Replay.WindowSeconds) - 1));
        for (var i = first; i <= last; i++)
            if (p[i] >= SpeechThreshold) return true;
        return false;
    }

    /// <summary>
    /// Agent speech as talk spurts: each <c>playback-started</c> to the <c>playback-finished</c> or
    /// <c>playback-interrupted</c> with the same speech id, or to <paramref name="endSeconds"/> if neither came.
    /// </summary>
    public static IReadOnlyList<EvalSpurt> AgentSpans(IReadOnlyList<SessionEvent> events, double endSeconds)
    {
        var open = new Dictionary<string, (double Start, string Speaker)>();
        var spans = new List<EvalSpurt>();
        var n = 0;
        foreach (var e in events)
        {
            var key = e.String("speechId") ?? $"#{n}";
            switch (e.Type)
            {
                case "playback-started":
                    n++;
                    if (open.Remove(key, out var stale)) spans.Add(new EvalSpurt(stale.Start, e.Seconds, stale.Speaker));
                    open[key] = (e.Seconds, e.String("participant") ?? "agent");
                    break;
                case "playback-finished" or "playback-interrupted":
                    if (open.Remove(key, out var s)) spans.Add(new EvalSpurt(s.Start, Math.Max(s.Start, e.Seconds), s.Speaker));
                    break;
            }
        }
        spans.AddRange(open.Values.Select(s => new EvalSpurt(s.Start, Math.Max(s.Start, endSeconds), s.Speaker)));
        return [.. spans.OrderBy(s => s.Start)];
    }

    /// <summary>
    /// Compares Whisper's word edges with the live endpointer's. An <c>onset</c> is announced once <c>onsetMs</c> of
    /// speech has been heard, so speech began about that long before it: matched with the nearest word start within
    /// 1 s. A <c>committed</c> comes <c>endOfTurnSilenceMs</c> after the last voiced window: matched with the end of the
    /// last word starting before the commit, within 1 s. Each delta is the word edge minus the endpointer's estimate
    /// (negative: Whisper's edge is earlier), for the raw Whisper times and after trimming to voice as the harness does.
    /// The endpointer's own edges are only window-accurate (32 ms) and its onset estimate assumes the onset windows were
    /// consecutive, so this measures agreement, not truth.
    /// </summary>
    public static IReadOnlyList<TimingCheck> TimingChecks(
        IReadOnlyList<EvalWord> raw,
        IReadOnlyList<EvalWord> trimmed,
        IReadOnlyList<SessionEvent> events,
        IReadOnlyDictionary<string, double> endpointer)
    {
        var onsetSeconds = (endpointer.TryGetValue("onsetMs", out var onsetMs) ? onsetMs : new AudioOptions().OnsetMs) / 1000.0;
        var silenceSeconds = (endpointer.TryGetValue("endOfTurnSilenceMs", out var silence) ? silence : new AudioOptions().EndOfTurnSilenceMs) / 1000.0;

        TimingCheck Check(string edge, IReadOnlyList<double> estimates, Func<IReadOnlyList<EvalWord>, double, double?> match)
        {
            List<double> rawDeltas = [], trimmedDeltas = [];
            foreach (var t in estimates)
            {
                if (match(raw, t) is { } r) rawDeltas.Add(r - t);
                if (match(trimmed, t) is { } m) trimmedDeltas.Add(m - t);
            }
            return new TimingCheck(edge, estimates.Count, rawDeltas.Count,
                Stats.Percentile(rawDeltas, 50), Stats.Percentile([.. rawDeltas.Select(Math.Abs)], 90),
                Stats.Percentile(trimmedDeltas, 50), Stats.Percentile([.. trimmedDeltas.Select(Math.Abs)], 90));
        }

        var onsets = events.Where(e => e.Type == "onset").Select(e => e.Seconds - onsetSeconds).ToList();
        var commits = events.Where(e => e.Type == "committed").Select(e => (Estimate: e.Seconds - SilenceBefore(e, silenceSeconds), Commit: e.Seconds)).ToList();
        var commitAt = commits.ToDictionary(c => c.Estimate, c => c.Commit);

        return
        [
            Check("word start vs onset", onsets, (words, t) =>
            {
                var best = words.Select(w => w.Start).OrderBy(s => Math.Abs(s - t)).FirstOrDefault(double.NaN);
                return !double.IsNaN(best) && Math.Abs(best - t) <= 1.0 ? best : null;
            }),
            Check("word end vs commit", [.. commits.Select(c => c.Estimate)], (words, t) =>
            {
                var last = words.LastOrDefault(w => w.Start < commitAt[t]);
                return last is not null && Math.Abs(last.End - t) <= 1.0 ? last.End : null;
            }),
        ];
    }

    /// <summary>
    /// How far before the onset estimate a word may start and still belong to the utterance: the onset windows need not
    /// have been consecutive, so speech can begin a little earlier than <c>onsetMs</c> before the onset.
    /// </summary>
    public const double UnwordedLeadSeconds = 0.5;

    /// <summary>
    /// The live utterances Whisper wrote no word in: each <c>onset</c> up to the <c>committed</c> or <c>abandoned</c>
    /// that closes it, with no word of <paramref name="words"/> starting in [onset less <c>onsetMs</c> less
    /// <see cref="UnwordedLeadSeconds"/>, the closing event]. Whisper drops fillers ("um", "uh"), so a resumption made
    /// only of one leaves exactly this: voice the endpointer heard, and no word. A cough or a breath the endpointer took
    /// for speech leaves it too, so these are candidates, not fillers. Words are matched by where they start, not by
    /// overlap: when Whisper drops a filler, the word before it spans up to the next word (or the chunk's end) and trimming
    /// to voice can stretch it over the filler. That word started before the previous commit, at least
    /// <c>endOfTurnSilenceMs</c> earlier, so it does not count. An onset the recording never closed (the host died) is
    /// left out.
    /// </summary>
    public static IReadOnlyList<UnwordedSpan> UnwordedSpans(
        IReadOnlyList<SessionEvent> events,
        IReadOnlyList<EvalWord> words,
        IReadOnlyDictionary<string, double> endpointer)
    {
        var onsetSeconds = (endpointer.TryGetValue("onsetMs", out var onsetMs) ? onsetMs : new AudioOptions().OnsetMs) / 1000.0;
        var silenceSeconds = (endpointer.TryGetValue("endOfTurnSilenceMs", out var silence) ? silence : new AudioOptions().EndOfTurnSilenceMs) / 1000.0;
        var spans = new List<UnwordedSpan>();
        SessionEvent? onset = null;
        foreach (var e in events)
        {
            if (e.Type == "onset") { onset = e; continue; }
            if (e.Type is not ("committed" or "abandoned") || onset is null) continue;
            var start = Math.Max(0, onset.Seconds - onsetSeconds);
            var committed = e.Type == "committed";
            var end = Math.Max(start, committed ? e.Seconds - SilenceBefore(e, silenceSeconds) : e.Seconds);
            if (!words.Any(w => w.Start >= start - UnwordedLeadSeconds && w.Start <= e.Seconds))
                spans.Add(new UnwordedSpan(Math.Round(start, 3), Math.Round(end, 3), committed));
            onset = null;
        }
        return spans;
    }

    /// <summary>The text a candidate filler gets when it is scored as a word.</summary>
    public const string UnwordedText = "(unworded)";

    /// <summary>
    /// The cut-offs the harness would add if every committed unworded span (<see cref="UnwordedSpans"/>) were a word:
    /// each span becomes a word (trimmed to voice, like the others), the true turns are rebuilt with
    /// <paramref name="rules"/>, and the commits are scored again. A commit that is a cut-off only then is returned.
    /// This is the cut-off Whisper hides when the wearer resumed with only "um" and went quiet: without the filler the
    /// turn ends before the commit, so the commit closes it. The count is kept apart from the harness's own cut-offs
    /// because a span may be a cough, not a filler.
    /// </summary>
    public static IReadOnlyList<CutOffEvent> FillerCutOffs(
        string recordingId,
        IReadOnlyList<EvalWord> words,
        IReadOnlyList<EvalSpurt> others,
        TurnRules rules,
        IReadOnlyList<UnwordedSpan> unworded,
        IReadOnlyList<float> probabilities,
        IReadOnlyList<Commit> commits)
    {
        var fillers = unworded.Where(u => u.Committed).Select(u => new EvalWord(u.Start, u.End, UnwordedText)).ToList();
        if (fillers.Count == 0) return [];
        var with = words.Concat(Alignment.TrimToVoice(fillers, probabilities)).OrderBy(w => w.Start).ToList();
        var before = Score.Compute(recordingId, words, others, Turns.Build(words, others, rules), commits).CutOffEvents.Select(c => c.Time).ToHashSet();
        return [.. Score.Compute(recordingId, with, others, Turns.Build(with, others, rules), commits).CutOffEvents.Where(c => !before.Contains(c.Time))];
    }

    /// <summary>
    /// The live heuristic for a probable cut-off (docs/session-recording.md), applied to replayed commits and the
    /// recording's words: the wearer's next word starts within <paramref name="windowSeconds"/> of a commit, before any
    /// agent began speaking. Only the first word after each commit is judged, as live.
    /// </summary>
    public static int LiveRuleCutOffs(IReadOnlyList<Commit> commits, IReadOnlyList<EvalWord> words, IReadOnlyList<EvalSpurt> others, double windowSeconds = 2.0)
    {
        var count = 0;
        foreach (var c in commits)
        {
            var next = words.FirstOrDefault(w => w.Start >= c.Time);
            if (next is null || next.Start - c.Time > windowSeconds) continue;
            if (others.Any(o => o.Start > c.Time && o.Start <= next.Start)) continue;
            count++;
        }
        return count;
    }

    /// <summary>Writes the session's audio (as the endpointer heard it, float32) and the JSON into <paramref name="directory"/>.</summary>
    public static void Save(SessionImport import, float[] samples, string directory)
    {
        Directory.CreateDirectory(directory);
        var wav = Path.Combine(directory, import.Recording.Audio);
        if (File.Exists(wav)) File.Delete(wav);
        using (var writer = new SessionWavWriter(wav, Replay.SampleRate)) writer.Write(samples);
        Corpus.Save(import.Recording, directory);
    }

    public static string Describe(SessionImport import)
    {
        var r = import.Recording;
        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            string.Format(inv, "{0}: {1} words in {2} chunks ({3:F1} s sent to Whisper), {4} dropped over silence, {8} moved onto the nearest voice; {5} agent spans; {6} zeroed windows{7}.",
                r.Id, r.Words.Count, import.Chunks.Count, import.Chunks.Sum(c => c.Seconds), import.WordsDroppedOverSilence, r.Others.Count,
                import.ZeroedWindows, r.Live?.MuteMicWhilePlaying == true ? " (muteMicWhilePlaying was on)" : "", import.WordsMovedToVoice),
            r.Live is { } live
                ? $"Live counts from {(live.CountedFromEvents ? "the events (no end event: the host died or the recording was still open)" : "the end event")}:commits {Show(live.Commits)}, barge-ins {Show(live.BargeIns)}, probable cut-offs {Show(live.ProbableCutOffs)}, probable talked-over {Show(live.ProbableTalkedOver)}{(live.EarlyEnds is { } early ? $", ended early {early}" : "")}."
                : "No end event: the host stopped without closing the recording.",
            r.Live is { } l
                ? $"Live utterances with no Whisper word (candidate fillers): {l.Unworded.Count(u => u.Committed)} committed{Spans(l.Unworded.Where(u => u.Committed))}, " +
                  $"{l.Unworded.Count(u => !u.Committed)} abandoned as too short (not scored)."
                : "",
            "",
            "| Whisper timing | Events | Matched | Raw median | Raw abs p90 | Trimmed median | Trimmed abs p90 |",
            "|---|---|---|---|---|---|---|",
        };
        lines.AddRange(import.Timing.Select(t =>
            $"| {t.Edge} | {t.Events} | {t.Matched} | {Signed(t.RawMedian)} | {Abs(t.RawAbsP90)} | {Signed(t.TrimmedMedian)} | {Abs(t.TrimmedAbsP90)} |"));
        return string.Join(Environment.NewLine, lines);

        static string Show(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
        static string Spans(IEnumerable<UnwordedSpan> spans)
        {
            var list = spans.Select(u => string.Format(CultureInfo.InvariantCulture, "{0:F2}-{1:F2} s", u.Start, u.End)).ToList();
            return list.Count == 0 ? "" : $" ({string.Join(", ", list)})";
        }
        static string Signed(double s) => double.IsNaN(s) ? "n/a" : $"{s * 1000:+0;-0;0} ms";
        static string Abs(double s) => double.IsNaN(s) ? "n/a" : $"{s * 1000:F0} ms";
    }
}
