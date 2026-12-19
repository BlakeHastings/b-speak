using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;
using BSpeak.TurnEval;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var command = args.Length > 0 ? args[0] : "help";
var positional = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
var opts = Args.Parse(args.Skip(positional is null ? 1 : 2));
var root = opts.One("root") ?? Corpus.DefaultRoot;
var corpusDir = Runner.ResolveCorpus(opts.One("corpus"), root);

switch (command)
{
    case "import-ami":
    {
        var meetings = opts.One("meetings")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? AmiImporter.DefaultMeetings;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        await new AmiImporter(Path.Combine(root, "ami"), corpusDir, http, Console.Error).ImportAsync(meetings);
        return 0;
    }
    case "import-session":
        return await Runner.ImportSessionAsync(positional, opts, root);
    case "synth-session":
    {
        var speech = opts.One("speech") ?? Path.Combine("tests", "BSpeak.Infrastructure.Tests", "Fixtures", "kokoro-af_heart-meeting.wav");
        var outDir = opts.One("out") ?? throw new ArgumentException("synth-session needs --out DIR.");
        var model = await VadCache.EnsureModelAsync(opts.One("model") ?? VadCache.DefaultModelPath);
        var (wav, events) = StandInSession.Build(speech, model, outDir, fillerWav: opts.One("filler"));
        Console.WriteLine($"Wrote {wav} and {events}.");
        return 0;
    }
    case "run":
        return await Runner.RunAsync(opts, corpusDir);
    case "clip":
        return await Runner.ClipAsync(opts, corpusDir);
    case "stt":
        return await Runner.SttAsync(opts, corpusDir);
    default:
        Console.WriteLine("""
            bspeak-turneval: measure how often endpointing cuts people off and ships fragments.

              import-ami [--meetings ES2002b,IS1009b,TS3003b]   download AMI meetings into the corpus
              import-session SESSION.wav [--out DIR]           convert a b-speak session recording (WAV plus its JSONL) into
                                                               ROOT/sessions (owner data, kept apart from the AMI corpus);
                                                               --whisper-model PATH (default large-v3-turbo if installed,
                                                               else small.en), --max-pause SECONDS (default 5),
                                                               --timestamps dtw|segments (default dtw), --drop-fillers
                                                               (testing: leave out the fillers Whisper does write)
              synth-session --out DIR [--speech FIXTURE.wav]   build a stand-in session from a fixture voice, through the
                                                               production endpointer and recorder, for testing the path;
                                                               --filler FILLER.wav adds a fourth turn: a sentence, then only
                                                               the filler after the commit
              run [options]                                    replay the corpus and score the commits
              stt [options]                                    what transcribing during the pause does, with the real Whisper:
                                                               runs thrown away, text against the whole utterance, Whisper
                                                               times; --starts 200 (ms, comma separated), --limit N
                                                               utterances per start (default 100), --cancellation,
                                                               --real-time (the real pipeline fed in real time),
                                                               --show-differences (prints transcripts), and run's --only,
                                                               --exclude and --crosstalk
              clip --at ID@SECONDS [--at ...] --out DIR        cut the audio around each moment (--before 4, --after 4
                                                               seconds) into DIR and print what Whisper hears in it, with
                                                               '<<' marking the moment: for listening to a flagged
                                                               cut-off or talk-over (owner audio: DIR must be scratch space)

            run options:
              --strategy silence             endpointing strategy: silence, silence-sim, smart-turn, two-stage, two-stage-smart
              --config name[,Name=v...]      a strategy with its own settings (repeatable; replaces --strategy), e.g.
                                             --config two-stage,FloorThreshold=0.7,FloorCapMs=2000
              --set Name=value               set an AudioOptions or TurnOptions property (repeatable), e.g. OffsetThreshold=0.35
              --sweep Name=v1,v2,...         one row per value, e.g. EndOfTurnSilenceMs=500,750,1000 (repeatable: every combination)
              --crosstalk masked|raw|both    masked (default) silences windows where only other people talk
              --words trimmed|as-given      trimmed (default) shrinks each word to the voiced windows inside it
              --spotcheck N                  print N cut-offs from the first row with the words around them
              --diff                         with --spotcheck N: N talk-overs the first row made and the second did not,
                                             then the second row's new talk-overs and longest floor waits
              --pauses                       print the within-turn pause and floor transfer distributions
              --per-recording                print one row per recording for the first configuration
              --per-meeting                  print one row per meeting for every configuration
              --clip-stretched               sessions only: end each word at its first inner silence of 0.3 s or more (the
                                             candidate fix for issue #9), to measure what stretched words change
              --session-checks               per recording: agent speech the mic picked up, words stretched over a commit
                                             (issue #9), how soon the wearer resumed after each commit, and for sessions
                                             each barge-in: speech or noise, and how long before it ducks and stops the
                                             agent (issue #14)
              --only id1,id2                 only these recordings
              --exclude ID@FROM-TO           leave seconds FROM to TO of a recording out (audio fed as silence, its words
                                             dropped), e.g. where the wearer was talking to someone else (repeatable)
              --model PATH                   Silero model (default ~/.bspeak/models/silero_vad.onnx, downloaded if missing)
              --smart-turn-model PATH        Smart Turn model (default ~/.bspeak/models/smart-turn-v3.2-cpu.onnx)
              --texts DIR                    where transcripts for ShipText are cached (default CORPUS/.eagertext)
              --jobs N                       recordings processed in parallel (default 4)

            common: --root DIR (default ~/.bspeak/eval), --corpus DIR (default ROOT/corpus; a bare name such as
                    sessions means ROOT/sessions when that folder exists)
            """);
        return command == "help" ? 0 : 1;
}

namespace BSpeak.TurnEval
{
    internal sealed class Args
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);

        public static Args Parse(IEnumerable<string> args)
        {
            var a = new Args();
            string? key = null;
            foreach (var arg in args)
            {
                if (arg.StartsWith("--"))
                {
                    key = arg[2..];
                    if (!a._values.ContainsKey(key)) a._values[key] = [];
                }
                else if (key is not null) { a._values[key].Add(arg); key = null; }
                else throw new ArgumentException($"Unexpected argument '{arg}'.");
            }
            return a;
        }

        public bool Has(string key) => _values.ContainsKey(key);
        public string? One(string key) => _values.TryGetValue(key, out var v) && v.Count > 0 ? v[^1] : null;
        public IReadOnlyList<string> All(string key) => _values.TryGetValue(key, out var v) ? v : [];
    }

    /// <summary>Whisper for the strategies that read the eager transcript, or nothing.</summary>
    internal sealed class WhisperHolder(string? model) : IDisposable
    {
        public WhisperSpeechToText? Whisper { get; } = Load(model);

        private static WhisperSpeechToText? Load(string? model)
        {
            if (model is null) return null;
            var whisper = new WhisperSpeechToText(model, "en");
            for (var i = 0; i < 3; i++) whisper.TranscribeAsync(new float[16_000]).GetAwaiter().GetResult(); // the first call compiles GPU shaders
            return whisper;
        }

        public void Dispose() => Whisper?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal sealed record Config(string Label, string Strategy, AudioOptions Options, TurnOptions Turn, bool Masked);

    internal static class Runner
    {
        public static async Task<int> RunAsync(Args opts, string corpusDir)
        {
            var started = Stopwatch.StartNew();
            var configs = Configs(opts);
            var strategyName = string.Join(", ", configs.Select(c => c.Strategy).Distinct());
            var model = await VadCache.EnsureModelAsync(opts.One("model") ?? VadCache.DefaultModelPath);
            SmartTurnDetector? smartTurn = null;
            var smartTurnModel = opts.One("smart-turn-model") ?? Path.Combine(Path.GetDirectoryName(VadCache.DefaultModelPath)!, "smart-turn-v3.2-cpu.onnx");
            if (configs.Any(c => Strategies.NeedsSmartTurn(c.Strategy)))
                smartTurn = new SmartTurnDetector(smartTurnModel, threads: int.Parse(opts.One("smart-turn-threads") ?? "2", CultureInfo.InvariantCulture));
            using var whisperHolder = new WhisperHolder(configs.Any(c => c.Turn.ShipText > 0) ? opts.One("whisper-model") ?? WhisperWordTranscriber.DefaultModelPath : null);
            var smartTurnSeconds = 0.0;
            var inferences = 0L;
            var recordings = Corpus.LoadAll(corpusDir);
            if (opts.One("only") is { } only)
            {
                var ids = only.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                recordings = recordings.Where(r => ids.Contains(r.Id)).ToList();
            }
            var excluded = Exclusions(opts);
            recordings = [.. recordings.Select(r => excluded.TryGetValue(r.Id, out var spans) ? Exclude(r, spans) : r)];
            if (recordings.Count == 0) { Console.Error.WriteLine($"No recordings in {corpusDir}. Run import-ami (or import-session) first."); return 1; }

            var jobs = int.Parse(opts.One("jobs") ?? "4", CultureInfo.InvariantCulture);
            var scores = new ConcurrentDictionary<(int Config, string Id), Score>();
            var replays = new ConcurrentDictionary<(int Config, string Id), ReplayResult>();
            var turnsById = new ConcurrentDictionary<string, IReadOnlyList<TrueTurn>>();
            var pauses = new ConcurrentDictionary<string, PauseStats>();
            var crosstalk = new ConcurrentDictionary<string, (int OthersOnly, int Voiced)>();
            var rules = new TurnRules();
            var vadSeconds = 0.0;
            long totalWindows = 0;
            var trim = (opts.One("words") ?? "trimmed").ToLowerInvariant() switch
            {
                "trimmed" => true,
                "as-given" => false,
                var other => throw new ArgumentException($"--words must be trimmed or as-given, not '{other}'."),
            };
            var scoredWords = new ConcurrentDictionary<string, IReadOnlyList<EvalWord>>();
            var fillerCutOffs = new ConcurrentDictionary<string, IReadOnlyList<CutOffEvent>>();
            var checks = new ConcurrentDictionary<string, SessionChecks>();

            Parallel.ForEach(recordings, new ParallelOptions { MaxDegreeOfParallelism = jobs }, recording =>
            {
                var (samples, rate) = WavAudio.Decode(File.ReadAllBytes(recording.AudioPath));
                if (rate != Replay.SampleRate) samples = Resampling.Resample(samples, rate, Replay.SampleRate);
                var windows = Replay.Windows(samples);
                Interlocked.Add(ref totalWindows, windows.Length);
                var vadClock = Stopwatch.StartNew();
                var probabilities = VadCache.Probabilities(recording, windows, model, Path.Combine(corpusDir, ".vad"));
                if (excluded.TryGetValue(recording.Id, out var cut)) Silence(windows, probabilities, cut);
                lock (crosstalk) vadSeconds += vadClock.Elapsed.TotalSeconds;
                var mask = Replay.OthersOnlyMask(windows.Length, recording.Words, recording.Others);
                var masked = probabilities.Select((p, i) => mask[i] ? 0f : p).ToArray();
                var words = trim ? Alignment.TrimToVoice(recording.Words, masked) : recording.Words;
                if (opts.Has("clip-stretched") && recording.Live is not null)
                    words = [.. words.Select(w => SessionChecks.ClipAtFirstGap(w, masked))];
                scoredWords[recording.Id] = words;
                var turns = Turns.Build(words, recording.Others, recording.Turns ?? rules);
                turnsById[recording.Id] = turns;

                var onset = configs[0].Options.OnsetThreshold;
                crosstalk[recording.Id] = (mask.Count(m => m), mask.Select((m, i) => m && probabilities[i] >= onset).Count(x => x));
                pauses[recording.Id] = PauseStats.Compute(words, recording.Others, turns, masked, configs[0].Options.OffsetThreshold, recording.Turns ?? rules);

                // Smart Turn hears exactly what the strategy is fed: masked windows are silence.
                var scorers = new Dictionary<bool, SmartTurnCache>();
                SmartTurnCache? Scorer(bool masked)
                {
                    if (smartTurn is null) return null;
                    if (!scorers.TryGetValue(masked, out var s))
                        scorers[masked] = s = new SmartTurnCache(smartTurn, Replay.Fed(windows, masked ? mask : null),
                            SmartTurnCache.PathFor(Path.Combine(corpusDir, ".smartturn"), CacheIdentity(recording, excluded), masked, smartTurnModel));
                    return s;
                }

                var eager = new Dictionary<bool, EagerTranscriptCache>();
                EagerTranscriptCache? Texts(Config config)
                {
                    if (config.Turn.ShipText == 0 || whisperHolder.Whisper is not { } whisper) return null;
                    if (!eager.TryGetValue(config.Masked, out var t))
                        eager[config.Masked] = t = new EagerTranscriptCache(whisper, Replay.Fed(windows, config.Masked ? mask : null),
                            Path.Combine(opts.One("texts") ?? Path.Combine(corpusDir, ".eagertext"), $"{CacheIdentity(recording, excluded).Id}.{(config.Masked ? "masked" : "raw")}.json"));
                    return t;
                }

                var stClock = Stopwatch.StartNew();
                for (var c = 0; c < configs.Count; c++)
                {
                    var config = configs[c];
                    var context = new StrategyContext(config.Options, recording, config.Turn, Strategies.NeedsSmartTurn(config.Strategy) ? Scorer(config.Masked) : null, Texts(config));
                    var strategy = Strategies.All[config.Strategy](context);
                    var result = Replay.Run(strategy, windows, probabilities, config.Masked ? mask : null, config.Turn.FloorGapMs);
                    replays[(c, recording.Id)] = result;
                    var score = Score.Compute(recording.Id, words, recording.Others, turns, result.Commits, result.Abandoned,
                        config.Options.MaxUtteranceSeconds, result.Floors, config.Turn.RepairWindowSeconds);
                    score.SmartTurnCalls = result.ModelCalls;
                    score.AudioSeconds = windows.Length * Replay.WindowSeconds;
                    scores[(c, recording.Id)] = score;
                }
                if (opts.Has("session-checks"))
                    checks[recording.Id] = SessionChecks.Compute(words, recording.Others, probabilities, replays[(0, recording.Id)].Commits,
                        configs[0].Options.OnsetThreshold, configs[0].Options.EndOfTurnSilenceMs / 1000.0);
                if (opts.Has("session-checks") && recording.Live is not null)
                    checks[recording.Id].AddBargeIns(windows, probabilities, configs[0].Options, recording.Others);
                // Sessions only: commits that would be cut-offs if the voice Whisper wrote no word for were a filler.
                if (recording.Live is { } session)
                    fillerCutOffs[recording.Id] = SessionImporter.FillerCutOffs(recording.Id, words, recording.Others, recording.Turns ?? rules,
                        session.Unworded, masked, replays[(0, recording.Id)].Commits);

                foreach (var t in eager.Values) t.Save();
                foreach (var s in scorers.Values)
                {
                    s.Save();
                    Interlocked.Add(ref inferences, s.Inferences);
                }
                lock (crosstalk) smartTurnSeconds += stClock.Elapsed.TotalSeconds;
            });

            var ordered = recordings.Select(r => r.Id).Order(StringComparer.Ordinal).ToList();
            var totals = configs.Select((_, c) =>
            {
                var total = new Score();
                foreach (var id in ordered) total.Add(scores[(c, id)]);
                return total;
            }).ToList();

            var audioMinutes = totalWindows * Replay.WindowSeconds / 60;
            Console.WriteLine($"Corpus: {recordings.Count} recordings, {audioMinutes:F1} min of headset audio, " +
                              $"{totals[0].Turns} true turns, {totals[0].Words} words, {totals[0].SpeechSeconds / 60:F1} min inside turns. Strategy: {strategyName}.");
            Console.WriteLine();
            Console.WriteLine(Header);
            for (var c = 0; c < configs.Count; c++) Console.WriteLine(Row(configs[c].Label, totals[c]));
            Console.WriteLine();
            Console.WriteLine(FloorHeader);
            for (var c = 0; c < configs.Count; c++) Console.WriteLine(FloorRow(configs[c].Label, totals[c]));

            var (othersOnly, voiced) = crosstalk.Values.Aggregate((0, 0), (a, x) => (a.Item1 + x.OthersOnly, a.Item2 + x.Voiced));
            Console.WriteLine();
            Console.WriteLine($"Crosstalk: {othersOnly * Replay.WindowSeconds / 60:F1} min where only other people talk; Silero scored " +
                              $"{100.0 * voiced / Math.Max(1, othersOnly):F1}% of those windows at or above the onset threshold.");

            if (opts.Has("per-recording"))
            {
                Console.WriteLine();
                Console.WriteLine(Header.Replace("| Configuration", "| Recording"));
                foreach (var id in ordered) Console.WriteLine(Row(id, scores[(0, id)]));
                Console.WriteLine();
                Console.WriteLine(FloorHeader.Replace("| Configuration", "| Recording"));
                foreach (var id in ordered) Console.WriteLine(FloorRow(id, scores[(0, id)]));
            }

            if (opts.Has("per-meeting"))
            {
                var meetings = ordered.GroupBy(Meeting).ToList();
                Console.WriteLine();
                Console.WriteLine(FloorHeader.Replace("| Configuration", "| Configuration | Meeting").Replace("|---|", "|---|---|"));
                for (var c = 0; c < configs.Count; c++)
                    foreach (var m in meetings)
                    {
                        var s = new Score();
                        foreach (var id in m) s.Add(scores[(c, id)]);
                        Console.WriteLine(FloorRow($"{configs[c].Label} | {m.Key}", s));
                    }
            }

            if (opts.Has("pauses"))
            {
                var all = new PauseStats();
                foreach (var id in ordered) all.Add(pauses[id]);
                PrintPauses(all);
            }

            var sessions = recordings.Where(r => r.Live is not null).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
            if (sessions.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"Live against replayed, first configuration ({configs[0].Label}). The live heuristic: next onset within 2 s of a commit, before any agent speech.");
                Console.WriteLine("| Recording | Live commits | Replayed commits | Live probable cut-offs | Live rule on the replay | Harness cut-offs | Candidate filler cut-offs | Live probable talked-over | Harness talk-overs | Settings that differ from the replay |");
                Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|");
                foreach (var r in sessions)
                {
                    var live = r.Live!;
                    var s = scores[(0, r.Id)];
                    var liveRule = SessionImporter.LiveRuleCutOffs(replays[(0, r.Id)].Commits, scoredWords[r.Id], r.Others);
                    Console.WriteLine($"| {r.Id}{(live.CountedFromEvents ? " (live counts from the events: no end event)" : "")} | {Show(live.Commits)}{(live.EarlyEnds is { } early ? $" ({early} early)" : "")} | {s.Commits} | {Show(live.ProbableCutOffs)} | {liveRule} | {s.CutOffs} | {fillerCutOffs[r.Id].Count} | " +
                                      $"{Show(live.ProbableTalkedOver)} | {s.TalkOvers} | {Differences(live, configs[0].Options)} |");
                }
                Console.WriteLine();
                Console.WriteLine("Candidate filler cut-offs are not in the harness count: each is a commit that would be a cut-off if the voice after it, " +
                                  "which the endpointer heard but Whisper wrote no word for (an \"um\" Whisper dropped, or a cough), were a word. Listen to check:");
                foreach (var r in sessions)
                    foreach (var c in fillerCutOffs[r.Id])
                    {
                        var voice = r.Live!.Unworded.Where(u => u.Committed && u.Start >= c.Time - 1e-6).Select(u => string.Create(CultureInfo.InvariantCulture, $", voice with no word at {u.Start:F2}-{u.End:F2} s")).FirstOrDefault("");
                        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {r.Id}: commit at {c.Time:F2} s{voice}"));
                    }
                static string Show(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            }

            if (opts.Has("session-checks"))
            {
                var all = new SessionChecks();
                Console.WriteLine();
                Console.WriteLine($"Session checks, first configuration ({configs[0].Label}):");
                foreach (var id in ordered)
                {
                    Console.WriteLine(checks[id].Describe(id));
                    all.Add(checks[id]);
                }
                Console.WriteLine(all.Describe("All"));
            }

            if (int.TryParse(opts.One("spotcheck"), out var n) && n > 0)
            {
                if (opts.Has("diff") && configs.Count >= 2)
                    SpotCheckDiff(configs, ordered, replays, turnsById, recordings.ToDictionary(r => r.Id), scoredWords, scores, n);
                else
                    SpotCheck(totals[0], recordings.ToDictionary(r => r.Id), scoredWords, n);
            }

            smartTurn?.Dispose();
            Console.Error.WriteLine($"[turneval] {started.Elapsed.TotalSeconds:F1} s ({vadSeconds:F1} s in VAD, {smartTurnSeconds:F1} s replaying with " +
                                    $"{inferences} new Smart Turn inferences, across threads)");
            return 0;
        }

        public static async Task<int> SttAsync(Args opts, string corpusDir)
        {
            var model = await VadCache.EnsureModelAsync(opts.One("model") ?? VadCache.DefaultModelPath);
            var only = opts.One("only")?.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var excluded = Exclusions(opts);
            var masked = (opts.One("crosstalk") ?? "masked") != "raw";
            var inputs = new List<SttLatency.Input>();
            foreach (var recording in Corpus.LoadAll(corpusDir).Where(r => only is null || only.Contains(r.Id)))
            {
                var (samples, rate) = WavAudio.Decode(File.ReadAllBytes(recording.AudioPath));
                if (rate != Replay.SampleRate) samples = Resampling.Resample(samples, rate, Replay.SampleRate);
                var windows = Replay.Windows(samples);
                var probabilities = VadCache.Probabilities(recording, windows, model, Path.Combine(corpusDir, ".vad"));
                if (excluded.TryGetValue(recording.Id, out var cut)) Silence(windows, probabilities, cut);
                if (masked)
                {
                    var mask = Replay.OthersOnlyMask(windows.Length, recording.Words, recording.Others);
                    windows = [.. Replay.Fed(windows, mask)];
                    for (var i = 0; i < windows.Length; i++) if (mask[i]) probabilities[i] = 0f;
                }
                inputs.Add(new SttLatency.Input(recording.Id, windows, probabilities));
            }
            var starts = (opts.One("starts") ?? "200").Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            await SttLatency.RunAsync(inputs, starts, opts.One("whisper-model") ?? WhisperWordTranscriber.DefaultModelPath,
                int.Parse(opts.One("limit") ?? "100", CultureInfo.InvariantCulture), opts.Has("cancellation"), opts.Has("real-time"), opts.Has("show-differences"),
                opts.One("smart-turn-model") ?? Path.Combine(Path.GetDirectoryName(VadCache.DefaultModelPath)!, "smart-turn-v3.2-cpu.onnx"));
            return 0;
        }

        private static void Silence(float[][] windows, float[] probabilities, List<(double From, double To)> spans)
        {
            foreach (var (from, to) in spans)
                for (var i = Math.Max(0, (int)(from / Replay.WindowSeconds)); i < windows.Length && i * Replay.WindowSeconds < to; i++)
                {
                    windows[i] = new float[Endpointer.WindowSamples];
                    probabilities[i] = 0f;
                }
        }

        /// <summary>
        /// <c>--exclude ID@FROM-TO</c> (seconds, repeatable): stretches of a recording left out of the score, such as a
        /// session where the wearer was talking to someone other than the room. The audio there is fed as silence, and
        /// the words, agent spans and candidate fillers in it are dropped.
        /// </summary>
        private static Dictionary<string, List<(double From, double To)>> Exclusions(Args opts)
        {
            var result = new Dictionary<string, List<(double From, double To)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var spec in opts.All("exclude"))
            {
                var at = spec.LastIndexOf('@');
                var dash = spec.IndexOf('-', at + 1);
                if (at <= 0 || dash < 0) throw new ArgumentException($"--exclude takes ID@FROM-TO in seconds, not '{spec}'.");
                var from = double.Parse(spec[(at + 1)..dash], CultureInfo.InvariantCulture);
                var to = double.Parse(spec[(dash + 1)..], CultureInfo.InvariantCulture);
                if (!result.TryGetValue(spec[..at], out var list)) result[spec[..at]] = list = [];
                list.Add((from, to));
            }
            return result;
        }

        private static EvalRecording Exclude(EvalRecording r, List<(double From, double To)> spans)
        {
            bool In(double t) => spans.Any(s => t >= s.From && t < s.To);
            return r with
            {
                Words = [.. r.Words.Where(w => !In(w.Mid))],
                Others = [.. r.Others.Where(o => !In(o.Start))],
                Live = r.Live is { } live ? live with { Unworded = [.. live.Unworded.Where(u => !In(u.Start))] } : null,
            };
        }

        /// <summary>The recording as the Smart Turn cache knows it: a recording with stretches excluded hears different audio, so it gets its own cache.</summary>
        private static EvalRecording CacheIdentity(EvalRecording r, Dictionary<string, List<(double From, double To)>> excluded) =>
            excluded.TryGetValue(r.Id, out var spans)
                ? r with { Id = r.Id + ".excluding-" + string.Join("_", spans.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.From:F0}-{s.To:F0}"))) }
                : r;

        /// <summary>The k-th of <paramref name="n"/> picks spread evenly through <paramref name="count"/> items; every item in order when n covers them all.</summary>
        private static int Spread(int k, int count, int n) => n >= count ? k : (int)((k + 0.5) * count / n);

        private static string Meeting(string id) => id.Contains('.') ? id[..id.LastIndexOf('.')] : id;

        /// <summary>
        /// --corpus as given, except that a bare name (no folder separators) means ROOT/name when that folder exists, so
        /// <c>--corpus sessions</c> scores the imported session recordings.
        /// </summary>
        public static string ResolveCorpus(string? corpus, string root)
        {
            if (corpus is null) return Path.Combine(root, "corpus");
            if (!Path.IsPathRooted(corpus) && corpus.IndexOfAny(['/', '\\']) < 0 && Directory.Exists(Path.Combine(root, corpus)))
                return Path.Combine(root, corpus);
            return corpus;
        }

        /// <summary>Endpointer settings the live session ran with that differ from the replay's, e.g. "EndOfTurnSilenceMs 1000 (replay 750)".</summary>
        private static string Differences(LiveSession live, AudioOptions replay)
        {
            var diffs = new List<string>();
            foreach (var (name, value) in live.Endpointer.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (name.Equals("deviceSampleRate", StringComparison.OrdinalIgnoreCase)) continue; // the WAV is already 16 kHz
                var p = typeof(AudioOptions).GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (p?.GetValue(replay) is not { } v) continue;
                var ours = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (Math.Abs(ours - value) > 1e-6) diffs.Add($"{p.Name} {value:G} (replay {ours:G})");
            }
            if (live.MuteMicWhilePlaying) diffs.Add("muteMicWhilePlaying on: agent playback is zeroed in the WAV");
            return diffs.Count == 0 ? "none" : string.Join("; ", diffs);
        }

        /// <summary>import-session: converts one session recording into the neutral format under ROOT/sessions.</summary>
        public static async Task<int> ImportSessionAsync(string? wavPath, Args opts, string root)
        {
            wavPath ??= opts.One("session");
            if (wavPath is null || !File.Exists(wavPath)) { Console.Error.WriteLine("import-session needs the path of a session-*.wav (its .jsonl beside it)."); return 1; }
            var eventsPath = SessionImporter.EventsPathFor(wavPath);
            if (!File.Exists(eventsPath)) { Console.Error.WriteLine($"{eventsPath} is missing: the JSONL must sit next to the WAV."); return 1; }
            var outDir = opts.One("out") ?? Path.Combine(root, "sessions");
            var whisperModel = opts.One("whisper-model") ?? WhisperWordTranscriber.DefaultModelPath;
            var maxPause = double.Parse(opts.One("max-pause") ?? "5", CultureInfo.InvariantCulture);

            var (samples, rate) = SessionWav.Read(wavPath);
            if (rate != Replay.SampleRate) samples = Resampling.Resample(samples, rate, Replay.SampleRate);
            var events = SessionEvent.Parse(await File.ReadAllTextAsync(eventsPath));
            var vadModel = await VadCache.EnsureModelAsync(opts.One("model") ?? VadCache.DefaultModelPath);
            var windows = Replay.Windows(samples);
            float[] probabilities;
            using (var vad = new SileroVad(vadModel))
            {
                vad.Reset();
                probabilities = [.. windows.Select(vad.Probability)];
            }

            var id = SessionImporter.IdFor(wavPath);
            var clock = Stopwatch.StartNew();
            var dtw = (opts.One("timestamps") ?? "dtw").ToLowerInvariant() switch
            {
                "dtw" => true,
                "segments" => false,
                var other => throw new ArgumentException($"--timestamps must be dtw or segments, not '{other}'."),
            };
            await using var whisper = new WhisperWordTranscriber(whisperModel, dtw, dropFillers: opts.Has("drop-fillers"));
            var import = await SessionImporter.ImportAsync(id, id + ".wav", samples, events, probabilities, whisper, TurnRules.OneHuman(maxPause));
            SessionImporter.Save(import, samples, outDir);
            Console.WriteLine($"Whisper model {Path.GetFileName(whisperModel)} ({WhisperSpeechToText.Runtime}), word times from {(whisper.UsesDtw ? "DTW anchors" : "segment times")}, {clock.Elapsed.TotalSeconds:F1} s.{(whisper.DropsFillers ? " Fillers dropped on purpose (--drop-fillers, for testing)." : "")}");
            Console.WriteLine(SessionImporter.Describe(import));
            Console.WriteLine();
            Console.WriteLine($"Wrote {Path.Combine(outDir, id)}.json and .wav. Score with: run --corpus {(outDir == Path.Combine(root, "sessions") ? "sessions" : outDir)} --per-recording");
            return 0;
        }

        /// <summary>
        /// clip: for each <c>--at ID@SECONDS</c>, writes the audio from <c>--before</c> seconds before the moment to
        /// <c>--after</c> seconds after it into <c>--out</c>, and prints what Whisper hears in that stretch, with "&lt;&lt;"
        /// where the moment falls and the agent speech that overlaps it. For spot-checking flags by ear.
        /// </summary>
        public static async Task<int> ClipAsync(Args opts, string corpusDir)
        {
            var outDir = opts.One("out") ?? throw new ArgumentException("clip needs --out DIR.");
            var before = double.Parse(opts.One("before") ?? "4", CultureInfo.InvariantCulture);
            var after = double.Parse(opts.One("after") ?? "4", CultureInfo.InvariantCulture);
            var recordings = Corpus.LoadAll(corpusDir).ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(outDir);
            await using var whisper = new WhisperWordTranscriber(opts.One("whisper-model") ?? WhisperWordTranscriber.DefaultModelPath);
            var audio = new Dictionary<string, float[]>();
            foreach (var at in opts.All("at"))
            {
                var sep = at.LastIndexOf('@');
                if (sep <= 0) throw new ArgumentException($"--at takes ID@SECONDS, not '{at}'.");
                var r = recordings[at[..sep]];
                var t = double.Parse(at[(sep + 1)..], CultureInfo.InvariantCulture);
                if (!audio.TryGetValue(r.Id, out var samples))
                {
                    var (s, rate) = WavAudio.Decode(File.ReadAllBytes(r.AudioPath));
                    audio[r.Id] = samples = rate == Replay.SampleRate ? s : Resampling.Resample(s, rate, Replay.SampleRate);
                }
                var from = Math.Max(0, (int)((t - before) * Replay.SampleRate));
                var to = Math.Min(samples.Length, (int)((t + after) * Replay.SampleRate));
                var clip = samples[from..to];
                var path = Path.Combine(outDir, string.Create(CultureInfo.InvariantCulture, $"{r.Id}-{t:F2}.wav"));
                using (var writer = new SessionWavWriter(path, Replay.SampleRate)) writer.Write(clip);
                var offset = from / (double)Replay.SampleRate;
                var words = await whisper.TranscribeAsync(clip);
                var text = new List<string>();
                var marked = false;
                foreach (var w in words)
                {
                    if (!marked && offset + w.Start >= t) { text.Add("<<"); marked = true; }
                    text.Add(w.Text.Trim());
                }
                if (!marked) text.Add("<<");
                var agents = r.Others.Where(o => o.End > offset && o.Start < offset + clip.Length / (double)Replay.SampleRate)
                    .Select(o => string.Create(CultureInfo.InvariantCulture, $"{o.Speaker} {o.Start - t:+0.0;-0.0;0.0} to {o.End - t:+0.0;-0.0;0.0} s"));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{r.Id} @ {t:F2} s: {string.Join(' ', text)}"));
                var agentList = string.Join(", ", agents);
                if (agentList.Length > 0) Console.WriteLine($"    agent speech: {agentList}");
            }
            return 0;
        }

        private const string FloorHeader =
            "| Configuration | 2+ word turns cut off (ship) | Talk-overs: 2+ word turns | Talk-overs / min | Fragments | Unrepaired fragments | Ship latency median | Ship latency p90 | Floor latency median | Floor latency p90 | Floor held | Smart Turn calls / min |\n" +
            "|---|---|---|---|---|---|---|---|---|---|---|---|";

        private static string FloorRow(string label, Score s) =>
            $"| {label} | {s.PercentMultiWordTurnsCutOff:F1}% ({s.MultiWordTurnsCutOff}/{s.MultiWordTurns}) | {s.PercentMultiWordTurnsTalkedOver:F1}% ({s.MultiWordTurnsTalkedOver}) | " +
            $"{s.TalkOversPerMinute:F2} ({s.TalkOvers}) | {s.PercentFragments:F1}% ({s.Fragments}) | {s.PercentUnrepairedFragments:F1}% ({s.UnrepairedFragments}) | " +
            $"{Ms(s.LatencyMedian)} | {Ms(s.LatencyP90)} | {Ms(s.FloorLatencyMedian)} | {Ms(s.FloorLatencyP90)} | {s.TurnsFloorHeld} | {s.SmartTurnCallsPerMinute:F1} |";

        private const string Header =
            "| Configuration | Turns | Turns cut off | 2+ word turns cut off | Cut-offs / min | Cut-offs (filler-only, at cap, fragment) | Commits | Fragments | Fragments by sentence only | Latency median | Latency p90 | Closed / merged / missed | Empty commits (on others) | Abandoned |\n" +
            "|---|---|---|---|---|---|---|---|---|---|---|---|---|---|";

        private static string Row(string label, Score s) =>
            $"| {label} | {s.Turns} | {s.PercentTurnsCutOff:F1}% ({s.TurnsCutOff}) | {s.PercentMultiWordTurnsCutOff:F1}% ({s.MultiWordTurnsCutOff}/{s.MultiWordTurns}) | " +
            $"{s.CutOffsPerMinute:F2} | {s.CutOffs} ({s.CutOffsBeforeFillerOnly}, {s.CutOffsAtLengthCap}, {s.CutOffFragments}) | {s.Commits} | " +
            $"{s.PercentFragments:F1}% ({s.Fragments}/{s.CommitsWithWords}) | {s.PercentSentenceFragments:F1}% | {Ms(s.LatencyMedian)} | {Ms(s.LatencyP90)} | " +
            $"{s.TurnsClosed} / {s.TurnsMerged} / {s.TurnsMissed} | {s.EmptyCommits} ({s.EmptyCommitsOnOthers}) | {s.Abandoned} |";

        private static string Ms(double seconds) => double.IsNaN(seconds) ? "n/a" : $"{seconds * 1000:F0} ms";

        private static List<Config> Configs(Args opts)
        {
            var baseOptions = new AudioOptions();
            var baseTurn = new TurnOptions();
            foreach (var set in opts.All("set"))
            {
                var (name, value) = Split(set);
                SetOption(baseOptions, baseTurn, name, value);
            }

            // Strategies: --config entries, or the one --strategy.
            var bases = new List<(string Label, string Strategy, AudioOptions Options, TurnOptions Turn)>();
            var specs = opts.All("config").Count > 0 ? opts.All("config") : [opts.One("strategy") ?? "silence"];
            foreach (var spec in specs)
            {
                var parts = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (!Strategies.All.ContainsKey(parts[0]))
                    throw new ArgumentException($"Unknown strategy '{parts[0]}'. Known: {string.Join(", ", Strategies.All.Keys)}.");
                var o = Clone(baseOptions);
                var t = Clone(baseTurn);
                foreach (var part in parts.Skip(1))
                {
                    var (name, value) = Split(part);
                    SetOption(o, t, name, value);
                }
                var label = opts.All("config").Count > 0 ? string.Join(" ", parts) : (opts.All("set").Count == 0 ? "defaults" : string.Join(" ", opts.All("set")));
                bases.Add((label, parts[0], o, t));
            }

            // Every combination of the sweeps.
            var variants = bases;
            foreach (var sweep in opts.All("sweep"))
            {
                var (name, values) = Split(sweep);
                variants = [.. variants.SelectMany(v => values.Split(',').Select(value =>
                {
                    var o = Clone(v.Options);
                    var t = Clone(v.Turn);
                    SetOption(o, t, name, value.Trim());
                    var label = v.Label is "defaults" ? $"{name}={value.Trim()}" : $"{v.Label} {name}={value.Trim()}";
                    return (label, v.Strategy, o, t);
                }))];
            }

            var modes = (opts.One("crosstalk") ?? "masked").ToLowerInvariant() switch
            {
                "masked" => new[] { true },
                "raw" => [false],
                "both" => [true, false],
                var other => throw new ArgumentException($"--crosstalk must be masked, raw or both, not '{other}'."),
            };

            return [.. variants.SelectMany(v => modes.Select(m =>
                new Config(modes.Length > 1 ? $"{v.Label} ({(m ? "masked" : "raw")})" : v.Label, v.Strategy, v.Options, v.Turn, m)))];
        }

        private static (string, string) Split(string s)
        {
            var eq = s.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"Expected Name=value, got '{s}'.");
            return (s[..eq], s[(eq + 1)..]);
        }

        /// <summary>Sets an <see cref="AudioOptions"/> property, or failing that a <see cref="TurnOptions"/> one.</summary>
        private static void SetOption(AudioOptions o, TurnOptions t, string name, string value)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
            object target = o;
            var p = typeof(AudioOptions).GetProperty(name, flags);
            if (p is null) { target = t; p = typeof(TurnOptions).GetProperty(name, flags); }
            if (p is null) throw new ArgumentException($"Neither AudioOptions nor TurnOptions has a property '{name}'.");
            var type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            p.SetValue(target, Convert.ChangeType(value, type, CultureInfo.InvariantCulture));
        }

        private static T Clone<T>(T source) where T : new()
        {
            var o = new T();
            foreach (var p in typeof(T).GetProperties().Where(p => p.CanWrite)) p.SetValue(o, p.GetValue(source));
            return o;
        }

        private static readonly double[] Thresholds = [0.25, 0.5, 0.75, 1.0, 1.5, 2.0, 3.0];

        private static void PrintPauses(PauseStats p)
        {
            Console.WriteLine();
            Console.WriteLine("| Distribution | Count | p50 | p75 | p90 | p95 | p99 | " + string.Join(" | ", Thresholds.Select(t => $">= {t * 1000:F0} ms")) + " |");
            Console.WriteLine("|---|---|---|---|---|---|---|" + string.Concat(Thresholds.Select(_ => "---|")));
            Line("Within-turn gaps between words", p.WithinTurnWordGaps);
            Line("Longest word gap per turn (2+ words)", p.LongestWordGapPerTurn);
            Line("Within-turn VAD silences", p.WithinTurnVadSilences);
            Line("Longest VAD silence per turn (2+ words)", p.LongestVadSilencePerTurn);
            Line("Floor transfer offset (others start after wearer ends)", p.FloorTransferOffsets);
            Line("Wearer turn end to wearer next turn", p.WearerTurnToTurnGaps);
        }

        private static void Line(string name, List<double> values)
        {
            string Pct(double q) => double.IsNaN(Stats.Percentile(values, q)) ? "n/a" : $"{Stats.Percentile(values, q) * 1000:F0} ms";
            var over = Thresholds.Select(t => values.Count == 0 ? "n/a" : $"{100.0 * values.Count(v => v >= t) / values.Count:F1}%");
            Console.WriteLine($"| {name} | {values.Count} | {Pct(50)} | {Pct(75)} | {Pct(90)} | {Pct(95)} | {Pct(99)} | {string.Join(" | ", over)} |");
        }

        /// <summary>Prints cut-offs spread evenly through the sorted list, with the wearer's and others' words around each.</summary>
        private static void SpotCheck(Score score, Dictionary<string, EvalRecording> recordings, IReadOnlyDictionary<string, IReadOnlyList<EvalWord>> scored, int n)
        {
            Console.WriteLine();
            Console.WriteLine("Each word: scored start and end (after trimming to voice), then the corpus times, then the text; '|' marks a sentence or dialogue-act end.");
            var events = score.CutOffEvents.OrderBy(e => e.RecordingId, StringComparer.Ordinal).ThenBy(e => e.Time).ToList();
            Console.WriteLine();
            Console.WriteLine($"Spot check: {Math.Min(n, events.Count)} of {events.Count} cut-offs (first configuration).");
            for (var k = 0; k < Math.Min(n, events.Count); k++)
            {
                var e = events[Spread(k, events.Count, n)];
                var r = recordings[e.RecordingId];
                Console.WriteLine();
                Console.WriteLine($"{e.RecordingId}: commit decided at {e.Time:F2} s, inside a turn {e.Turn.Start:F2}-{e.Turn.End:F2} s " +
                                  $"whose last word starts at {e.Turn.LastWordStart:F2} s.");
                var from = e.Time - 4;
                var to = e.Time + 4;
                var marked = false;
                var words = scored[e.RecordingId];
                for (var i = 0; i < words.Count; i++)
                {
                    var w = words[i];
                    if (w.End < from || w.Start > to) continue;
                    if (!marked && w.Start >= e.Time) { Console.WriteLine($"    ---- COMMIT at {e.Time:F2} ----"); marked = true; }
                    var given = r.Words[i];
                    Console.WriteLine($"    {w.Start,8:F2} {w.End,8:F2}   ({given.Start:F2}-{given.End:F2})  {w.Text}{(w.EndsUnit ? " |" : "")}");
                }
                foreach (var o in r.Others.Where(o => o.End >= from && o.Start <= to))
                    Console.WriteLine($"    other {o.Speaker} {o.Start:F2}-{o.End:F2}: {o.Text}");
            }
        }

        /// <summary>
        /// Compares the first two configurations (A and B): talk-overs A made in turns where B made none, B's talk-overs in
        /// turns where A made none (most words left first), and B's longest waits for the floor, each with the words around it.
        /// </summary>
        private static void SpotCheckDiff(
            List<Config> configs,
            List<string> ordered,
            IReadOnlyDictionary<(int Config, string Id), ReplayResult> replays,
            IReadOnlyDictionary<string, IReadOnlyList<TrueTurn>> turnsById,
            Dictionary<string, EvalRecording> recordings,
            IReadOnlyDictionary<string, IReadOnlyList<EvalWord>> scored,
            IReadOnlyDictionary<(int Config, string Id), Score> scores,
            int n)
        {
            Console.WriteLine();
            Console.WriteLine($"Diff: A = {configs[0].Label} ({configs[0].Strategy}), B = {configs[1].Label} ({configs[1].Strategy}).");
            Console.WriteLine("Each word: scored start and end, the corpus times, the text; '|' marks a sentence or dialogue-act end. SHIP is a commit decided, FLOOR the floor opening.");

            List<CutOffEvent> Events(int c) => [.. ordered.SelectMany(id => scores[(c, id)].TalkOverEvents)
                .GroupBy(e => (e.RecordingId, e.Turn.First)).Select(g => g.First())];
            var a = Events(0);
            var b = Events(1);
            var aTurns = a.Select(e => (e.RecordingId, e.Turn.First)).ToHashSet();
            var bTurns = b.Select(e => (e.RecordingId, e.Turn.First)).ToHashSet();

            var avoided = a.Where(e => !bTurns.Contains((e.RecordingId, e.Turn.First))).ToList();
            Console.WriteLine();
            Console.WriteLine($"Talked over by A, not by B: {avoided.Count} turns (A talked over {a.Count}, B {b.Count}). {Math.Min(n, avoided.Count)} spread through them:");
            for (var k = 0; k < Math.Min(n, avoided.Count); k++)
                Timeline(avoided[Spread(k, avoided.Count, n)], "A talks over");

            int Left(CutOffEvent e) => scored[e.RecordingId].Skip(e.Turn.First).Take(e.Turn.WordCount).Count(w => w.Start >= e.Time);
            var fresh = b.Where(e => !aTurns.Contains((e.RecordingId, e.Turn.First))).OrderByDescending(Left).ToList();
            Console.WriteLine();
            Console.WriteLine($"Talked over by B, not by A: {fresh.Count} turns. The {Math.Min(n, fresh.Count)} with the most words left:");
            foreach (var e in fresh.Take(n)) Timeline(e, $"B talks over, {Left(e)} words left");

            var waits = new List<(CutOffEvent Event, double Wait)>();
            foreach (var id in ordered)
            {
                var turns = turnsById[id];
                var floors = replays[(1, id)].Floors;
                for (var t = 0; t < turns.Count; t++)
                {
                    var next = t + 1 < turns.Count ? turns[t + 1].Start : double.PositiveInfinity;
                    var f = floors.FirstOrDefault(x => x >= turns[t].LastWordStart && x < next, double.NaN);
                    if (!double.IsNaN(f)) waits.Add((new CutOffEvent(id, f, turns[t]), f - turns[t].End));
                }
            }
            Console.WriteLine();
            Console.WriteLine($"B's longest waits from turn end to floor:");
            foreach (var (e, wait) in waits.OrderByDescending(w => w.Wait).Take(n)) Timeline(e, $"B floor after {wait * 1000:F0} ms");

            void Timeline(CutOffEvent e, string title)
            {
                var r = recordings[e.RecordingId];
                var words = scored[e.RecordingId];
                Console.WriteLine();
                Console.WriteLine($"{e.RecordingId}: {title} at {e.Time:F2} s, turn {e.Turn.Start:F2}-{e.Turn.End:F2} s (last word starts {e.Turn.LastWordStart:F2} s).");
                var from = e.Time - 5;
                var to = e.Time + 4;
                var lines = new List<(double Time, int Order, string Text)>();
                for (var i = 0; i < words.Count; i++)
                {
                    var w = words[i];
                    if (w.End < from || w.Start > to) continue;
                    var given = r.Words[i];
                    lines.Add((w.Start, 1, $"    {w.Start,8:F2} {w.End,8:F2}   ({given.Start:F2}-{given.End:F2})  {w.Text}{(w.EndsUnit ? " |" : "")}"));
                }
                foreach (var (c, name) in new[] { (0, "A"), (1, "B") })
                {
                    var replay = replays[(c, e.RecordingId)];
                    foreach (var commit in replay.Commits.Where(x => x.Time >= from && x.Time <= to))
                        lines.Add((commit.Time, 0, $"    ---- {name} SHIP at {commit.Time:F2} ----"));
                    foreach (var f in replay.Floors.Where(x => x >= from && x <= to))
                        lines.Add((f, 0, $"    ---- {name} FLOOR at {f:F2} ----"));
                }
                foreach (var line in lines.OrderBy(l => l.Time).ThenBy(l => l.Order)) Console.WriteLine(line.Text);
                foreach (var o in r.Others.Where(o => o.End >= from && o.Start <= to))
                    Console.WriteLine($"    other {o.Speaker} {o.Start:F2}-{o.End:F2}: {o.Text}");
            }
        }
    }
}
