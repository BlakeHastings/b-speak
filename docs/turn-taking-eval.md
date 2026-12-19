# Turn-taking evaluation

How often does b-speak cut people off, and how often does it ship a fragment of a thought to the agents? This page is
the measuring stick and the baseline. It changes no endpointing behaviour: the numbers below are today's
`Endpointer` at today's defaults, replayed over real human conversation, plus a sweep of the one knob people reach for
first (`audio.endOfTurnSilenceMs`).

## Reproduce

```sh
# once: downloads about 850 MB into ~/.bspeak/eval (never into the repository)
dotnet run --project tools/BSpeak.TurnEval -c Release -- import-ami

# the baseline, with the pause distributions and three spot-checked cut-offs
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --pauses --spotcheck 3 --per-recording

# the sweep
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --sweep EndOfTurnSilenceMs=500,750,1000,1500,2000,3000

# the same with other people's voices left in the headset audio
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --sweep EndOfTurnSilenceMs=500,750,1000,1500,2000,3000 --crosstalk raw

# Strategies (below): today against the recommendation, per meeting, with spot checks of what changed
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --jobs 8 --config silence \
  --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500 --per-meeting --spotcheck 4 --diff

# a Smart Turn sweep: --sweep is repeatable and runs every combination
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --jobs 8 --strategy two-stage \
  --sweep FloorMinSilenceMs=0,700,1000,1440 --sweep FloorThreshold=0.5,0.9,0.97 --sweep FloorCapMs=3000
```

The first run computes Silero probabilities for every 32 ms window (about 200 CPU seconds over the corpus, run 4 files
in parallel) and caches them in `~/.bspeak/eval/corpus/.vad`. After that a whole sweep replays in about 2 seconds, and
runs are deterministic. `--set Name=value` changes any `AudioOptions` property, and `--sweep` takes any of them, so
`--sweep OffsetThreshold=0.2,0.3,0.4` works the same way. Run with no arguments for the full option list.

## Corpus

The [AMI Meeting Corpus](https://groups.inf.ed.ac.uk/ami/corpus/), three scenario meetings from the three recording
sites: **ES2002b** (Edinburgh, 38.0 min), **IS1009b** (IDIAP, 34.2 min) and **TS3003b** (TNO, about 36.8 min). Each
meeting has four participants, each wearing a headset microphone, and each headset channel is scored as its own
recording with its wearer as "the user". That is 12 recordings, **436 minutes of headset audio, 17,920 words by the
wearers, 1,130 true turns (528 of them two words or longer), 108.6 minutes of speech inside turns.**

Why AMI: b-speak requires a headset, and AMI gives one headset channel per person, plus manual word transcripts with
times, punctuation and dialogue acts, under a licence that allows this use. Audiobooks are read speech, whose pauses
are unlike someone thinking aloud; YouTube has no ground truth timings and unclear licensing. Meetings are not a person
talking to agents, but they are spontaneous, thinking-aloud speech with real floor changes, which is what decides
whether a pause ends a turn. The neutral format (below) is ready for recordings of the owner talking to agents.

The headset WAVs were checked on import: all 12 are 16 kHz, mono, 16 bit, so no resampling was needed (the importer
would resample with `Resampling.Resample` if one were not).

**Attribution.** The AMI Meeting Corpus is licensed under
[CC BY 4.0](https://groups.inf.ed.ac.uk/ami/corpus/license.shtml). Carletta, J. et al. (2005), "The AMI Meeting
Corpus: A Pre-Announcement", Machine Learning for Multimodal Interaction (MLMI 2005). We use the headset audio and the
manual annotations release 1.6.2 (words, dialogue acts, meeting metadata). We redistribute nothing: the tool downloads
the data on demand. What we derive (per-participant words, sentence and dialogue-act ends, other speakers' talk spurts,
trimmed word times) is described on this page.

## How it works

`tools/BSpeak.TurnEval` replays each WAV through the same path production uses: 512-sample windows at 16 kHz, a fresh
`SileroVad` per file, and `Endpointer` with the given `AudioOptions`. Each commit is scored by **the time the endpointer
decided** (the end of the window that finished it), not by the end of the audio it carries.

### The neutral format

A recording is `<id>.wav` (16 kHz mono) next to `<id>.json`:

```json
{
  "id": "ami-ES2002b.A",
  "source": "AMI ES2002b, participant A, Headset-0",
  "license": "AMI Meeting Corpus, CC BY 4.0 (...)",
  "audio": "ami-ES2002b.A.wav",
  "words":  [ { "start": 203.46, "end": 203.61, "text": "we're", "sentenceEnd": false, "actEnd": false } ],
  "others": [ { "start": 205.10, "end": 207.85, "speaker": "B", "text": "okay so the remote" } ]
}
```

`words` are the wearer's, in seconds. `sentenceEnd` and `actEnd` are optional: with no `sentenceEnd` the scorer reads it
from the text (a word ending in `.`, `?` or `!`), so a recording transcribed with punctuation needs nothing else.
`others` are talk spurts by anyone else, used to know when the floor really passed. The AMI importer joins each other
participant's words into spurts when they are less than 0.5 s apart. Any folder of these pairs can be scored with
`--corpus DIR`. Two optional fields serve session recordings (below): `turns` overrides how the words are cut into true
turns, and `live` carries what the live host counted and the endpointer settings it ran with.

### Plugging in a different strategy

The harness replays through `IEndpointingStrategy` (`tools/BSpeak.TurnEval/Strategies.cs`), which has the same shape
as `Endpointer.Process`: one window and its voice probability in, `None`, `Onset`, `Committed` (with audio) or
`Abandoned` out. To try something new (an audio end-of-turn classifier, a transcript-aware rule), implement it and add
one line to `Strategies.All`:

```csharp
["smart-turn"] = ctx => new SmartTurnStrategy(ctx.Options, modelPath),
```

then `run --strategy smart-turn`, with any `--set` or `--sweep`. (The strategies in the Strategies section are
already there; `--set` and `--sweep` reach their knobs in `TurnOptions` as well as `AudioOptions`, and
`--config name,Name=value,...` runs several strategies side by side.) A strategy that also implements `IFloorStrategy`
decides when the floor opens; any other gets today's room rule. The strategy gets the `AudioOptions` under test and the
recording (for per-file setup only: reading ground truth ahead of the current window is cheating). Because the
interface matches `Endpointer`, a strategy that wins here can move into `CapturePipeline` the same way.

## Metric definitions

- **True turn.** A maximal run of the wearer's words that nobody else took the floor inside. The floor passes between
  two of the wearer's words when another person's talk spurt of **at least 1 s** overlaps the silence between them (by
  100 ms, or all of it if the silence is shorter). Spurts under 1 s are backchannels ("yeah", "mm-hmm", "right") and are
  ignored. Words that touch never split. The turn ends at the end of its last word.
- **CUT-OFF.** A commit decided inside a true turn: after its first word starts and before its **last word starts**,
  so the wearer still had more of the same turn to say. Reported as the share of turns with at least one cut-off (of
  all turns, and of turns of two or more words, since a one-word turn cannot be cut off), and as cut-offs per minute of
  speech, where speech is the summed duration of true turns. Each cut-off is also classed as **filler-only** (every
  word left in the turn is a filled pause such as "um"), **at the length cap** (the endpointer's 45 s
  `MaxUtteranceSeconds` cut, not a pause) and **fragment** (the commit itself shipped a fragment, below).
- **FRAGMENT.** Every wearer word belongs to the commit whose audio span holds the word's midpoint. A commit holding
  wearer words is a fragment when its last word does not end a sentence (`.`, `?` or `!` in the AMI transcript) **or**
  a dialogue act. Reported as a share of commits that hold wearer words. AMI dialogue acts are short (a lone "um" can
  be one), so the column "fragments by sentence only" also shows the stricter reading that ignores dialogue acts.
- **RESPONSIVENESS.** A turn is closed by the first commit decided at or after its last word starts and before the
  wearer's next turn starts. Latency is that decision time minus the end of the last word: median and p90 over closed
  turns. The room then waits 700 ms (`UserGapMs`) more before an agent may speak, and speech to text runs in that time.
- **Merged** turn: delivered, but no commit closed it before the wearer's next turn began (the wearer spoke again
  inside the end-of-turn silence). **Missed** turn: none of its words were in any commit (too quiet for Silero, or
  abandoned as shorter than `MinSpeechMs`).
- **The floor.** Shipping a transcript and letting an agent speak are two decisions. A commit ships; the floor opens
  when an agent may start talking. Today's rule (the room's `UserGap`) opens it 700 ms after you stop (a commit, or an
  onset abandoned as too short) unless you started speaking again first (an announced onset), and only when something
  shipped since it last opened. Strategies that separate the two decisions say themselves when it opens.
- **TALK-OVER.** The floor opened inside a true turn, after its first word starts and before its last word starts: an
  agent could have started talking over the rest of the thought. Reported as the share of 2+ word turns with at least
  one, and per minute of speech. A cut-off the speaker resumes from before the floor opens is not a talk-over.
- **UNREPAIRED FRAGMENT.** A fragment whose next wearer word does not start within 3 s of the commit and before the
  first floor opening at or after it. A fragment continued in time is delivered with its continuation as one merged
  utterance (W2B), so it costs little; the unrepaired ones are what agents actually act on. Share of commits holding
  wearer words.
- **FLOOR LATENCY.** Per delivered turn, the first floor opening at or after its last word starts and before the
  wearer's next turn, minus the end of its last word: median and p90. **Ship latency** is the RESPONSIVENESS latency
  above. A turn with no such opening is **floor held** (the wearer spoke again first).
- **Empty commit:** a commit holding no wearer word (breath, laughter, a cough, or someone else's voice); **on others**
  when other people's speech covers at least half of its span. **Abandoned:** the endpointer announced an onset but the
  speech was shorter than `MinSpeechMs`.

### Two corrections to the raw ground truth

**Word times are trimmed to voice.** AMI word times are forced alignments inside transcription segments, and they are
contiguous: of the 17,920 words, only 286 gaps inside turns are non-zero. A thinking pause is absorbed into the word
before or after it (one "Okay" lasts 1.4 s, one "to" 1.2 s). Left as given, pauses inside a turn are invisible and the
"last word start" that defines a cut-off can sit inside the very pause the endpointer committed on. So each word's
edges are moved inward to the first and last 32 ms window, inside that word's aligned span, where Silero's
probability reaches 0.5 (Silero's standard speech threshold, fixed and independent of the options under test). Words
keep their order and text; a word with no such window keeps its times. This uses the same detector as the system under
test, but only to locate speech inside a span a human said was speech. `--words as-given` turns it off; the baseline
with untrimmed times is 5.30 cut-offs per minute against 5.16 trimmed, and 939 turns against 1,130 (trimming exposes
short gaps that others talked into, which is also why merged turns rise from 35 to 196).

**Crosstalk is masked.** Each headset hears the other three people. In windows where someone else is talking and the
wearer has no word within 200 ms, Silero scored **54.3%** of windows at or above the 0.5 onset threshold: other
people's voices are loud enough in AMI headsets to be "speech" more than half the time. Left in, that produces 1,847
empty commits at the defaults (1,731 of them on other people's speech), stretches segments, and pushes the latency p90
from 960 ms to 4.7 s. b-speak's real setting has no other humans in the mic, so the baseline masks those windows: they
reach the strategy as silence with probability 0. The wearer's own pauses are never masked when nobody else is talking,
and a margin of 200 ms around every wearer word is always kept. The raw numbers are reported too, so masking cannot
silently hide anything: cut-offs barely move (5.21 against 5.16 per minute), because bleed rarely fills a wearer's pause
exactly, while empty commits and latency are where crosstalk shows.

## Baseline: today's defaults

`EndOfTurnSilenceMs` 750, `OnsetThreshold` 0.5, `OffsetThreshold` 0.3, `OnsetMs` 160, `MinSpeechMs` 300,
`PreRollMs` 250, `MaxUtteranceSeconds` 45. Crosstalk masked, word times trimmed.

| | |
|---|---|
| Turns with at least one cut-off | **14.0%** of all 1,130 turns; **29.9%** of the 528 turns of two or more words |
| Cut-offs | **5.16 per minute of speech** (560 in 108.6 min); 7 filler-only, 12 at the 45 s cap |
| Fragments shipped | **14.5%** of commits holding wearer words (212 of 1,466); 26.9% by sentence ends only |
| Latency, turn end to commit | **median 860 ms, p90 960 ms** |
| Turns closed / merged / missed | 903 / 196 / 31 |
| Empty commits | 66 (6 on others' speech); 105 abandoned onsets |

Of the 560 cut-offs, 204 shipped a fragment; the other **356 (64%) were committed right after a complete sentence or
dialogue act**, with the speaker then carrying on with the next one. That matters for the next wave: a rule that only
refuses to end on an incomplete sentence could address at most about a third of today's cut-offs.

The rate varies a lot by person. The TS3003b presenter (participant D, a 330 s turn presenting market research) is cut
off 10.3 times a minute; IS1009b participant D under 2 a minute. Per recording:

| Recording | Turns | 2+ word turns cut off | Cut-offs / min | Fragments | Latency median | Latency p90 |
|---|---|---|---|---|---|---|
| ami-ES2002b.A | 85 | 20.4% (11/54) | 2.63 | 15.2% | 854 ms | 954 ms |
| ami-ES2002b.B | 201 | 33.8% (25/74) | 3.87 | 9.5% | 791 ms | 900 ms |
| ami-ES2002b.C | 33 | 13.0% (3/23) | 3.73 | 7.3% | 832 ms | 950 ms |
| ami-ES2002b.D | 209 | 30.1% (22/73) | 4.00 | 12.8% | 844 ms | 959 ms |
| ami-IS1009b.A | 93 | 25.9% (14/54) | 3.35 | 7.4% | 936 ms | 962 ms |
| ami-IS1009b.B | 55 | 36.4% (8/22) | 3.64 | 6.8% | 950 ms | 966 ms |
| ami-IS1009b.C | 102 | 10.0% (5/50) | 2.16 | 7.3% | 948 ms | 964 ms |
| ami-IS1009b.D | 89 | 13.0% (6/46) | 1.78 | 4.1% | 947 ms | 966 ms |
| ami-TS3003b.A | 84 | 56.1% (32/57) | 9.71 | 18.6% | 802 ms | 964 ms |
| ami-TS3003b.B | 74 | 30.8% (4/13) | 8.18 | 23.9% | 875 ms | 960 ms |
| ami-TS3003b.C | 25 | 37.5% (6/16) | 7.48 | 12.2% | 782 ms | 900 ms |
| ami-TS3003b.D | 80 | 47.8% (22/46) | 10.27 | 29.9% | 795 ms | 952 ms |

## Sweep of EndOfTurnSilenceMs

Crosstalk masked, word times trimmed, every other option at its default.

| EndOfTurnSilenceMs | Turns cut off | 2+ word turns cut off | Cut-offs / min | Cut-offs (filler-only, at cap, fragment) | Fragments | Fragments by sentence only | Latency median | Latency p90 | Closed / merged / missed |
|---|---|---|---|---|---|---|---|---|---|
| 500 | 16.3% | 34.8% | 7.61 | 826 (8, 8, 355) | 20.8% | 33.3% | 630 ms | 736 ms | 941 / 155 / 34 |
| **750 (default)** | **14.0%** | **29.9%** | **5.16** | 560 (7, 12, 204) | **14.5%** | 26.9% | **860 ms** | **960 ms** | 903 / 196 / 31 |
| 1000 | 11.1% | 23.7% | 3.28 | 356 (1, 21, 105) | 8.9% | 21.7% | 1120 ms | 1218 ms | 864 / 239 / 27 |
| 1500 | 7.9% | 16.9% | 1.78 | 193 (1, 35, 52) | 5.4% | 17.2% | 1632 ms | 1730 ms | 785 / 323 / 22 |
| 2000 | 6.9% | 14.8% | 1.27 | 138 (1, 48, 46) | 5.3% | 15.8% | 2112 ms | 2210 ms | 728 / 382 / 20 |
| 3000 | 5.4% | 11.6% | 0.93 | 101 (0, 66, 51) | 7.0% | 17.7% | 3144 ms | 3236 ms | 627 / 488 / 15 |

The curve has no knee. Every extra 500 ms of waiting removes a few more points of cut-offs and adds 500 ms to every
single reply. Even at 3 s, 11.6% of multi-word turns are still cut off, and two thirds of what is left are the 45 s
length cap cutting long monologues, which no silence setting touches. At 750 ms a reply cannot start sooner than about
1.6 s after the user stops (860 ms here plus the 700 ms floor gap); at 3 s it is nearly 4 s.

With crosstalk left in (`--crosstalk raw`) the cut-off rate stays within a point of the masked one up to 1 s; at
longer settings bleed keeps segments open until the 45 s cap cuts them (103 cap cut-offs at 3 s against 66 masked),
so 17.2% of multi-word turns are cut off against 11.6%. Empty commits run from 2,629 (500 ms) to 315 (3 s), and the latency p90 from 3.9 s to 20.7 s, because
other people's voices keep the segment open.

| EndOfTurnSilenceMs (raw) | 2+ word turns cut off | Cut-offs / min | Fragments | Latency median | Latency p90 | Empty commits (on others) |
|---|---|---|---|---|---|---|
| 500 | 35.6% | 7.65 | 23.1% | 626 ms | 3892 ms | 2629 (2518) |
| 750 | 30.9% | 5.21 | 17.4% | 859 ms | 4654 ms | 1847 (1731) |
| 1000 | 25.6% | 3.35 | 11.9% | 1132 ms | 6490 ms | 1263 (1154) |
| 1500 | 19.1% | 1.90 | 9.3% | 1755 ms | 9773 ms | 700 (621) |
| 2000 | 17.4% | 1.46 | 11.2% | 2305 ms | 13789 ms | 476 (430) |
| 3000 | 17.2% | 1.24 | 14.9% | 4002 ms | 20739 ms | 315 (282) |

## What the data says

The question that decides whether any silence threshold can work: how long do people pause inside their own turn,
compared with how long it takes before someone else really comes in?

| Distribution | Count | p50 | p75 | p90 | p95 | p99 | >= 500 ms | >= 750 ms | >= 1 s | >= 1.5 s | >= 2 s | >= 3 s |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Silences inside a turn (VAD, below 0.3) | 2837 | 224 ms | 544 ms | 1024 ms | 1504 ms | 3380 ms | 27.0% | 16.3% | 10.2% | 5.1% | 2.8% | 1.2% |
| Longest silence in each 2+ word turn (VAD) | 528 | 32 ms | 800 ms | 1856 ms | 2944 ms | 10927 ms | 32.6% | 26.3% | 19.7% | 13.4% | 9.7% | 4.9% |
| Gaps between words inside a turn (trimmed words) | 2205 | 320 ms | 704 ms | 1282 ms | 1888 ms | 3998 ms | 36.0% | 23.0% | 15.1% | 7.7% | 4.5% | 1.7% |
| Floor transfer: next other speaker's start minus the wearer's turn end | 586 | 1069 ms | 3440 ms | 9139 ms | 16240 ms | 31176 ms | 63.3% | 57.2% | 51.9% | 41.6% | 36.5% | 27.5% |
| Wearer turn end to the wearer's own next turn | 1118 | 4259 ms | 12368 ms | 32610 ms | 57872 ms | 221268 ms | 88.5% | 84.8% | 81.5% | 74.5% | 68.2% | 58.2% |

- **Pauses inside a turn have a long tail.** Most are short (median 224 ms), but one in six is at least 750 ms, and a
  quarter of multi-word turns contain at least one pause of 750 ms or more. One in ten contains a pause of 2 s or more.
  The cut-off rate in the sweep tracks the "longest silence per turn" row almost exactly (26.3% of turns have a
  pause of 750 ms or more; 29.9% were cut off at 750 ms), so the endpointer is doing just what its rule says: the rule
  is the limit, not the implementation.
- **The two distributions overlap everywhere.** When the floor really passes, the next person starts a median 1.07 s
  after the wearer stops, and 28% of the time they overlap or start within 250 ms. Within-turn pauses of 1 to 3 s
  are common. No single silence length separates "thinking" from "done": any threshold short enough to answer like a
  person (under a second) cuts off a quarter of multi-word turns, and one long enough to cut off almost nobody (over
  3 s) is slower than nearly three quarters of the floor changes in the corpus and still loses to the 45 s cap.
- **Most cut-offs follow a complete sentence.** 64% of today's cut-offs come right after a sentence or dialogue act
  ends, and the speaker then goes on. Silence plus "is the sentence finished" helps with the remaining third. The rest
  need something that hears whether the speaker sounds finished (prosody, an audio end-of-turn model) or an end-of-turn
  rule that treats "a complete sentence then a pause" as tentative: for example, ship the transcript early so the agent
  can think, but hold the floor open a little longer before the agent speaks.

Caveats: meetings are not a person talking to agents. People in a meeting pause knowing others are waiting, and
others' presence makes them hold the floor with fillers; talking to agents alone, people may pause longer. The
owner's own recordings, in the same format, will say. Other speakers' spurts are untrimmed AMI times, so their edges
are a little generous, which can split a wearer's turn at a short gap that someone talked into (these mostly show up
as merged turns, and a commit inside such a gap is not counted as a cut-off).

## Spot check: three cut-offs

`--spotcheck 3` picks cut-offs evenly through the sorted list (deterministic). Each line: trimmed start and end, the
AMI time in brackets, the word; `|` marks a sentence or dialogue-act end.

**ami-ES2002b.D, commit at 683.94 s**, inside a turn from 658.56 to 686.02 s. The speaker is fiddling with a laptop
and thinking aloud. After "Kinda" there is 0.93 s of silence, the endpointer commits, and 30 ms later they carry on:

```
  682.27   682.56   (682.27-682.71)  me |
  682.78   683.01   (682.71-683.95)  Kinda
---- COMMIT at 683.94 ----
  683.97   684.15   (683.95-684.15)  This
  684.15   684.27   (684.15-684.27)  is
  684.27   684.80   (684.27-685.66)  so
  685.70   686.02   (685.66-686.68)  This |
```

"Kinda" went to the agents on its own, as a fragment, and "This is so This" became the next utterance. No one else
spoke in the gap.

**ami-TS3003b.A, commit at 1189.02 s**, inside a turn from 1178.98 to 1189.88 s:

```
 1187.56  1187.72   (1187.56-1187.72)  our
 1187.72  1188.29   (1187.72-1189.25)  product |
---- COMMIT at 1189.02 ----
 1189.28  1189.88   (1189.25-1189.88)  Um |
other B 1188.77-1188.95: Mm
other D 1189.34-1208.63: Yeah 'cause you're you're saying that teletext ...
```

A sentence ends, B backchannels "Mm", and the wearer starts "Um" 0.26 s after the commit, just as D takes the floor.
It counts (the wearer did make a sound inside their turn), but it is one of the 7 filler-only cut-offs, which the
table counts separately so they do not inflate the picture.

**ami-TS3003b.D, commit at 364.99 s**, inside a 330 s presentation turn:

```
  363.78   364.23   (363.78-364.23)  market |
---- COMMIT at 364.99 ----
  365.28   365.32   (365.24-365.32)  They
  365.32   365.39   (365.32-365.39)  are
  365.39   365.56   (365.39-365.56)  not
  365.56   365.89   (365.56-365.89)  really
  365.89   366.16   (365.89-366.16)  very
  366.16   366.57   (366.16-366.57)  interested
  366.57   366.69   (366.57-366.69)  in
  366.69   367.31   (366.69-367.31)  features |
  367.31   367.52   (367.31-367.52)  But
```

The presenter finishes a sentence ("... make up forty percent of the market."), breathes for just over a second and
goes on with the next one. Nobody else spoke. This is the most common kind of cut-off: a complete sentence, a pause,
and more of the same turn. In b-speak, an agent would have been given the floor in the middle of this presentation.

## Strategies: shipping early, holding the floor

The baseline counts cut-offs by when a transcript ships. What hurts is an agent starting to talk over the rest of a
thought, and that is a second decision: when the floor opens. Today it opens 700 ms after a commit, so the two are fused.
This section scores them apart (TALK-OVER, UNREPAIRED FRAGMENT and FLOOR LATENCY, defined above) and tries
[Smart Turn v3.2](https://github.com/pipecat-ai/smart-turn), an audio model that hears whether a speaker sounds
finished, on both decisions.

### The strategies

All are in `tools/BSpeak.TurnEval/TurnStrategy.cs`, on the endpointer's own voice tracking (with the silence rule and
today's floor it reproduces the production `Endpointer` window for window: same 560 cut-offs, same commits). Silence is
counted as the endpointer counts it: windows below the onset threshold since the last speech.

- **silence**: today. Ship after `EndOfTurnSilenceMs` (750) of silence; floor `FloorGapMs` (700) later.
- **smart-turn**: after `SmartSilenceMs` of silence ask Smart Turn; ship if it says done (`ShipThreshold`), else ask
  again every 300 ms of continued silence; ship anyway at `ShipCapMs`. Floor 700 ms after the ship, as today.
- **two-stage**: ship after 750 ms of silence, as today. Open the floor when Smart Turn says done (`FloorThreshold`),
  checked at the ship and every 300 ms after, or once the silence reaches `FloorCapMs`. With `FloorMinSilenceMs`, it
  never opens before that much silence: Smart Turn can then only hold the floor longer, never open it sooner.

Smart Turn hears "the turn so far": the audio from the onset (with the endpointer's 250 ms pre-roll) of the first
utterance since the floor last opened, up to the current window, of which the model keeps the last 8 s. An utterance
you resume before the floor opens is part of the same turn. It hears the same audio the VAD sees, so with crosstalk
masked, other people's voices are silence to it as well. Every answer is cached on disk per recording, crosstalk mode
and window range (`~/.bspeak/eval/corpus/.smartturn`), so a sweep pays for each question once. Scores come from the
int8 `smart-turn-v3.2-cpu.onnx` under **Microsoft.ML.OnnxRuntime 1.22.0**, the version b-speak ships; the int8 model's
scores move by up to about 0.15 across ONNX Runtime versions, so re-check the thresholds below after an ORT upgrade.

### Results

Crosstalk masked, word times trimmed, 1,130 turns (528 of two or more words), 108.6 min of speech. Smart Turn calls
are per minute of headset audio (436 min; each wearer talks about a quarter of the time).

| Configuration | 2+ word turns cut off (ship) | Talk-overs: 2+ word turns (count, per min) | Unrepaired fragments | Ship latency median / p90 | Floor latency median / p90 | Smart Turn calls / min |
|---|---|---|---|---|---|---|
| **silence, today** (ship 750, floor +700) | 29.9% | **17.8%** (212, 1.95) | 1.7% (25) | 860 / 960 ms | **1568 / 1666 ms** | 0 |
| silence, ship 750, floor +1000 | 29.9% | 15.2% (139, 1.28) | 0.8% (12) | 860 / 960 ms | 1856 / 1954 ms | 0 |
| silence, ship 750, floor +1300 | 29.9% | 12.1% (97, 0.89) | 0.4% (6) | 860 / 960 ms | 2176 / 2274 ms | 0 |
| silence 1500 (today's one knob, floor +700) | 16.9% | 11.4% (89, 0.82) | 0.4% (4) | 1632 / 1730 ms | 2336 / 2434 ms | 0 |
| smart-turn, check at 300 ms, T 0.9, cap 2 s | 29.0% | 16.5% (193, 1.78) | 0.8% (11) | 640 / 2124 ms | 1318 / 2826 ms | 12.5 |
| smart-turn, check at 500 ms, T 0.9, cap 3 s | 22.5% | 14.2% (140, 1.29) | 0.5% (6) | 800 / 3113 ms | 1466 / 3823 ms | 12.0 |
| two-stage as first proposed: floor at ship if T >= 0.9, cap 3 s | 29.9% | 18.0% (224, 2.06) | 1.8% (27) | 860 / 960 ms | 964 / 3110 ms | 11.1 |
| two-stage, floor from 1000 ms, T 0.9, cap 2.5 s | 29.9% | 14.0% (162, 1.49) | 1.0% (14) | 860 / 960 ms | 1334 / 2624 ms | 7.7 |
| **two-stage, floor from 1200 ms, T 0.7, cap 2.5 s (recommended)** | 29.9% | **13.8%** (143, 1.32) | **0.8%** (11) | 860 / 960 ms | **1439 / 2597 ms** | **5.4** |
| two-stage, floor from 1200 ms, T 0.9, cap 3 s | 29.9% | 12.9% (122, 1.12) | 0.6% (9) | 860 / 960 ms | 1504 / 3134 ms | 7.4 |
| two-stage as recommended, but ship at 500 ms | 34.8% | 13.8% (143, 1.32) | 0.6% (11) | 630 / 736 ms | 1438 / 2597 ms | 5.4 |

What the sweeps showed (the full grids: smart-turn over check 200/300/500 ms, T 0.5/0.7/0.9 and cap 1.5/2/3 s;
two-stage over ship 500/750 ms, floor threshold 0.5 to 0.97, floor cap 1.5 to 3 s, minimum silence 0 to 1440 ms):

- **Smart Turn cannot tell "end of a sentence" from "end of a turn" in these meetings.** It is confident the speaker is
  done right after a complete sentence, which is where 64% of today's cut-offs are. So shipping on it (smart-turn)
  ships sooner and cuts off more, and opening the floor on it alone (two-stage as first proposed) opens the floor
  sooner than today and talks over as much or more (18.0% against 17.8% at T 0.9; 22.0% at T 0.5). It only reduces
  talk-overs below today's rate when it is allowed to hold the floor, not to open it early.
- **Where it helps is ordering the waits.** Used as a veto on a minimum silence, it opens the floor at that minimum
  when it hears "done" and holds it up to the cap when it hears "not done". Against the silence-only floor at the same
  talk-over rate (floor +1000: 139 talk-overs, median 1856 ms), the recommendation has 143 talk-overs at a median of
  1439 ms: about 400 ms faster for most replies, paid for with a longer tail (p90 2.6 s against 1.95 s), the turns
  where it said "not done" and the speaker had in fact finished.
- **Shipping earlier is free on the floor side.** Ship at 500 ms instead of 750 and the floor numbers do not move (the
  floor rule waits on silence and Smart Turn, not on the ship), unrepaired fragments stay at 11, and agents get the
  transcript 230 ms sooner. The price is more fragments to merge (34.8% of multi-word turns cut at the ship, all but
  11 continued before the floor). That depends on W2B's continuation merging, so it is a follow-up, not part of the
  recommendation.

### Recommendation

**Two-stage: keep shipping as today, and open the floor after at least 1200 ms of silence if Smart Turn says done,
or at 2500 ms of silence if it does not.** Against today, on this corpus:

- talk-overs fall by a third: 212 to 143 (1.95 to 1.32 a minute of speech); multi-word turns talked over 17.8% to 13.8%;
- unrepaired fragments halve: 25 to 11 (1.7% to 0.8% of commits);
- replies start a little sooner for most turns (floor latency median 1568 to 1439 ms) and later for the slowest tenth
  (p90 1666 to 2597 ms);
- shipping (and so the cut-offs counted in the baseline, the fragments, and the time agents get to think) is unchanged.

Cost: Smart Turn runs about 5.4 times a minute of headset audio, about 22 times a minute of the wearer's speech. At
roughly 45 ms each on one core (68 ms measured here with two threads while eight recordings ran at once), that is about
one CPU second per minute of speech, and only while a turn is waiting for the floor. If the model is absent, the
no-model fallback with the closest talk-over rate is the floor at 1000 ms after the commit (139 talk-overs), with a
median about 400 ms slower than the recommendation.

**Production settings** (for the issue that wires this into `CapturePipeline` and the room):

| Setting | Value |
|---|---|
| `AudioOptions.EndOfTurnSilenceMs` (ship) | 750, unchanged |
| `AudioOptions.MaxUtteranceSeconds` | 45, unchanged (see the length cap below) |
| Floor: minimum silence before it can open | 1200 ms, counted from the last window at or above `OnsetThreshold` |
| Floor: Smart Turn threshold | 0.7 (probability of "complete"; under ONNX Runtime 1.22.0) |
| Floor: Smart Turn recheck | every 300 ms of continued silence after the 1200 ms check |
| Floor: cap | 2500 ms of silence opens it regardless (production counts it from the ship: see below) |
| Smart Turn input | the turn so far: from the onset, with the 250 ms pre-roll, of the first utterance since the floor last opened, to now (the model keeps the last 8 s) |
| Room `UserGapMs` | replaced by the rule above after a user commit; still 700 ms after an agent's speech ends |
| Speaking again before the floor opens | holds it (as today: an announced onset), and the next ship restarts the wait |

Per meeting (the win is in all three, not carried by one):

| Meeting | Configuration | 2+ word turns talked over | Talk-overs / min | Unrepaired fragments | Floor latency median / p90 | Smart Turn calls / min |
|---|---|---|---|---|---|---|
| ES2002b | today | 13.4% (30 of 224) | 1.25 (47) | 3 | 1526 / 1656 ms | 0 |
| ES2002b | recommended | 8.5% (19) | 0.80 (30) | 0 | 1438 / 2600 ms | 6.2 |
| IS1009b | today | 14.5% (25 of 172) | 1.33 (48) | 1 | 1650 / 1668 ms | 0 |
| IS1009b | recommended | 12.8% (22) | 0.97 (35) | 0 | 1438 / 2623 ms | 4.5 |
| TS3003b | today | 29.5% (39 of 132) | 3.35 (117) | 21 | 1523 / 1664 ms | 0 |
| TS3003b | recommended | 24.2% (32) | 2.23 (78) | 11 | 1440 / 2572 ms | 5.4 |

**With crosstalk left in** (`--crosstalk raw`), talk-overs fall about as much (207 to 137; 17.2% to 13.1% of
multi-word turns) and unrepaired fragments 24 to 10, but the floor gets much slower: median 1572 to 2512 ms, p90 7.0 to
11.9 s. Other voices keep resetting the silence count and blur what Smart Turn hears. With a headset and no other
humans in the mic this does not arise; in a noisy room the cap would need to count something other than VAD silence.

### Spot check: what changed

`--spotcheck 4 --diff` lists talk-overs today made that the recommendation did not (23 turns), and the reverse (2).
Three of the avoided ones, with today's ship and floor (`A`) and the recommendation's (`B`, which ships at the same
moments):

**ami-ES2002b.D, 874.78 s.** The speaker reads a slide aloud: "... so we'll just read through together. Um", a pause,
then "users dislike the look and feel of current remote controls". Today the floor opens at 874.78 s, 0.1 s before
"users"; the recommendation holds it, and the speaker goes on for another 88 s of the same turn.

```
      871.61   872.35   together |
      872.61   873.31   Um
    ---- A SHIP at 874.08 ----     ---- B SHIP at 874.08 ----
    ---- A FLOOR at 874.78 ----
      874.88   875.21   users
      875.21   875.63   dislike ...
```

**ami-IS1009b.A, 1972.03 s.** "... either for children um", 2.3 s of silence after the "um", then "Five minutes. That
was, I guess, that's the old message." Today an agent would have had the floor 0.9 s before "Five"; Smart Turn heard a
trailing "um" and held it.

**ami-ES2002b.A, 1525.76 s.** "... so that's one perhaps constraint there. Um", then "Okay, the basic thing is there's
a user interface where people ...". Today the floor opens 0.2 s before the speaker carries on; the recommendation
waits.

**The worst new failure** (2 turns in all, both short): ami-ES2002b.B, 1417.66 s. "Course not" ends with a long
trailing word (trimmed 1415.93 to 1417.74 s), Silero hears silence inside it, Smart Turn says done at 1200 ms, and the
floor opens 0.1 s before "There you go." Three words were left, and another participant had already taken the floor
at 1417.41 s. The second is ami-IS1009b.A at 426.40 s: the floor opens at the very start of a closing "Mm 'kay".

The longest new waits are where noise restarts the silence count: ami-ES2002b.D, a turn ending "... us" at 2165.82 s
gets the floor 4.7 s later (today 2.5 s): Smart Turn kept saying "not done", and brief sounds above the onset
threshold (too short to be an utterance) kept the 2.5 s cap from being reached. A production version may want the cap
to count from the ship rather than from the last voiced window.

### The cap counted from the ship (what production does)

`FloorCapFromShip=true` keeps the cap at 2500 ms of silence, but counts it on the clock from where the silence stood
when the turn shipped (the last voiced window before the commit), so noise after the ship cannot push it back; only a
new ship (you carried on) restarts it. Smart Turn's checks still follow the silence count as before. Without noise the
two are identical.

```sh
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --jobs 8 --crosstalk both \
  --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500 \
  --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500,FloorCapFromShip=true
```

| Configuration | Talk-overs: 2+ word turns (count, per min) | Unrepaired fragments | Floor latency median / p90 | Floor held | Smart Turn calls / min |
|---|---|---|---|---|---|
| recommended, cap from the last voiced window (masked) | 13.8% (143, 1.32) | 0.8% (11) | 1439 / 2597 ms | 323 | 5.4 |
| **recommended, cap from the ship (masked)** | 14.0% (146, 1.34) | 0.8% (11) | 1438 / 2595 ms | 323 | 5.3 |
| recommended, cap from the last voiced window (raw) | 13.1% (137, 1.26) | 0.8% (10) | 2512 / 11928 ms | 698 | 8.5 |
| recommended, cap from the ship (raw) | 13.3% (140, 1.29) | 0.8% (10) | 2523 / 10229 ms | 687 | 8.2 |

With crosstalk masked it costs 3 talk-overs (146 against 143; all three in TS3003b) and changes the latencies by a
few milliseconds; it removes the noise-stretched waits, which matter more with a live microphone than in the masked
corpus. With crosstalk left in, the floor p90 falls from 11.9 s to 10.2 s (what remains is other people's speech long
enough to announce an onset, which holds the floor as it should). Production uses it.

### In production

`UserFloor` (`src/BSpeak.Infrastructure.Audio`) runs the rule above in `CapturePipeline`, after the endpointer, on
every window: the recommended settings, the cap counted from the ship, and Smart Turn run off the capture thread. Its
settings are `turn.floorMinSilenceMs`, `turn.floorThreshold`, `turn.floorRecheckMs` and `turn.floorCapMs` in
config.json; without the model the floor opens `turn.floorFallbackGapMs` (1000 ms) after you stop, the "silence, ship
750, floor +1000" row. `ProductionEquivalenceTests` (in `tests/BSpeak.TurnEval.Tests`) feeds audio through the real
`CapturePipeline` with Smart Turn answering at once, then feeds the same windows and voice probabilities to
`TurnStrategy` (two-stage, the recommended settings, `FloorCapFromShip=true`), and requires the same commits, the
same Smart Turn calls and the same floor openings, window for window: on the Kokoro fixtures (4 openings) and, when
the corpus is imported, on four minutes of raw ES2002b.D (21 commits, 10 openings, 23 Smart Turn calls). Live, an
answer arrives about 45 ms after the window it was asked on, and one about a pause you already ended (a sound above
the onset threshold, or an onset, in the meantime) is dropped; the harness has no such race.

### The 45 s length cap

`MaxUtteranceSeconds` cuts an utterance mid-speech. Through `silence-sim` (`--sweep MaxUtteranceSeconds=45,90 --sweep
CapPauseMs=0,300`; `CapPauseMs` makes the cap wait for the first pause of that length, up to twice the cap):

| Ship silence | Cap | 2+ word turns cut off | Talk-overs (2+ word turns) | Fragments |
|---|---|---|---|---|
| 750 ms | 45 s (today) | 29.9% | 17.8% (212) | 14.5% |
| 750 ms | 90 s | 29.9% | 17.8% (212) | 14.2% |
| 750 ms | 45 s, waits for a 300 ms pause | 29.9% | 18.0% (214) | 14.0% |
| 1500 ms | 45 s | 16.9% | 11.4% (89) | 5.4% |
| 1500 ms | 90 s | 15.5% | 11.4% (89) | 3.0% |
| 3000 ms | 45 s | 11.6% | 4.9% (34) | 7.0% |
| 3000 ms | 90 s | 7.6% | 4.5% (29) | 2.3% |
| 3000 ms | 45 s, waits for a 300 ms pause | 9.8% | 6.6% (46) | 3.8% |

At today's 750 ms the cap accounts for 12 of 560 cut-offs, and changing it moves nothing that matters. It never makes a
talk-over: it cuts while the speaker is talking, the onset is announced again within 160 ms, and the floor stays shut.
It matters only at long ship silences, where it is most of what is left (at 3 s, doubling it to 90 s takes multi-word
cut-offs from 11.6% to 7.6% and fragments from 7.0% to 2.3%). Waiting for a pause helps ship cut-offs less than a
longer cap and adds talk-overs (a 300 ms pause plus the 700 ms gap can open the floor). With the recommendation the
ship stays at 750 ms and the floor ignores ship timing, so: **leave the cap at 45 s**; if the ship silence is ever
lengthened past about a second, raise the cap to 90 s rather than make it wait for a pause.

### Plain language

Today b-speak does two things at once when you pause for three quarters of a second: it sends what you said to the
agents, and 0.7 s later lets one of them start talking. About one multi-word turn in six, you were not finished, and an
agent could have started talking over you. Smart Turn, a small model that listens to how your voice ends, turned out to
be fooled by the same thing we are: it thinks you are done whenever you finish a sentence, and most of the time you
were cut off, you had just finished one. So it cannot be trusted to let an agent in early. It is good at the other
half: when you trail off on an "um" or mid-thought it hears that, and holding the floor for a moment longer in those
cases stops a third of the talk-overs. The recommendation is to keep sending your words to the agents exactly as
now, so they can start thinking, but to let them speak only after 1.2 s of quiet if the model hears you finished, or
after 2.5 s if it does not. Most replies come about a tenth of a second sooner than today; the slowest tenth come
about a second later. These are meetings, not someone talking to agents, and three of them; the owner's own
recordings, in the same format, should confirm the thresholds before they are trusted (two sessions so far: see
"Owner sessions" below).

## Session recordings: the owner talking to agents

Meetings are people talking to people. A b-speak session recording (`audio.recordSessionsDir`,
[session-recording.md](session-recording.md)) is one person talking to agents, and it can be scored with the same
metrics and strategies:

```sh
# converts session-*.wav and the .jsonl next to it into ~/.bspeak/eval/sessions (never the AMI corpus folder)
dotnet run --project tools/BSpeak.TurnEval -c Release -- import-session ~/.bspeak/recordings/session-20261213-160306.wav

# scores every imported session; any run option works, e.g. today against the recommendation
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --corpus sessions --per-recording \
  --config silence --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500
```

`--corpus sessions` means `~/.bspeak/eval/sessions` (a bare name is looked up under the eval root first). The owner's
recordings stay in that folder: nothing from them is committed, and the tests use synthetic sessions built in the test.

### How a session becomes ground truth

Nothing in a session is labelled by hand, so the importer derives each part:

- **The wearer's words** come from the local Whisper model (`large-v3-turbo` if installed, else `small.en`;
  `--whisper-model PATH` to choose). Only stretches Silero calls speech are transcribed: speech runs are grouped into
  chunks of at most 28 s, joined across silences shorter than 2 s and padded by 0.25 s, and a run longer than 28 s is
  cut at its least voiced window. Times are shifted back into the session clock. Sentence ends come from Whisper's
  punctuation.
- **Word times** come from whisper.cpp's DTW timestamps (alignment heads for the model), not its segment times. On the
  stand-in below, segment times put words up to a second early and placed "say" on the wrong side of a 1.5 s pause; a
  DTW anchor sits near the word's onset, typically 50 to 150 ms late. Each word spans from its anchor less 200 ms to the
  next word's start, so every boundary falls in the silence before a word, then each word is trimmed to the windows
  Silero calls voiced (the same correction as AMI's). `--timestamps segments` uses the segment times instead.
- **Hallucinations**: a word over audio Silero calls silent everywhere, including windows the host zeroed while an
  agent played, is dropped. The exception is a word that ends within 0.25 s before voice (a quick "I" whose anchor
  landed early), which is moved onto the voice onset.
- **The others are the agents**: each playback from `playback-started` to its `playback-finished` or
  `playback-interrupted` (or the end of the audio if neither was written). With `muteMicWhilePlaying` on, those
  windows are digital silence in the WAV; the importer reads the setting from the session header and reports it.
- **Fillers Whisper drops**: Whisper tends to write no word for "um" or "uh", so the importer also lists every live
  utterance (an `onset` up to its `committed` or `abandoned`) in which no Whisper word starts. These are kept in the
  JSON as `live.unworded` and scored apart; see "Fillers Whisper drops" below.

### The turn rule for one human

AMI's rule (the floor passes when someone else talks for at least 1 s inside the wearer's pause) assumes other people
who choose when to take the floor. In a session the only others are agents, and an agent speaks only when the room let
it. So a true turn of the wearer ends between word *i* and word *i+1* when either:

1. an agent's speech **started** after word *i* started and no later than word *i+1* started, however short it was. An
   agent starting is the floor passing. The wearer talking on over one agent's speech (a barge-in) stays one turn,
   since no new speech started inside it; or
2. the wearer was silent for **5 s or more** between the two words (`--max-pause` to change it). With no agent
   answering, a silence that long is a new thought: it is beyond the AMI within-turn pause p99 (3.4 s) and twice the
   recommended floor cap (2.5 s).

Everything else (cut-off, talk-over, fragment, latencies) is defined exactly as above.

### Live counts against the harness

`run` prints, for each session, the live host's own counts from the JSONL `end` event beside the harness's. They
measure different things:

- The **live probable cut-off** is "your next onset came within 2 s of a commit, before any agent spoke". It needs
  no words, so it counts a quick follow-up thought after a finished sentence the same as a resumed one, never counts
  a resumption after 2 s, and only judges the first onset after each commit.
- The **harness cut-off** is "a commit inside a true turn, before its last word starts". A pause of 2 to 5 s that the
  wearer resumes from counts here and not live; a follow-up that the turn rule ends counts live and not here.
- The column **live rule on the replay** applies the live definition to the replayed commits and Whisper's words, so
  a gap between it and the live count is the replay or the transcript, and a gap between it and the harness count is
  the definition. The table also lists any endpointer setting the session ran with that differs from the replay's
  (use `--set` to match it).
- **Live probable talked-over** (you barged in on an agent that started within 1.5 s of your commit) is not the
  harness's **talk-over** (the floor opened inside a true turn), even when the counts agree.
- **Candidate filler cut-offs** are commits that would be harness cut-offs if the voice Whisper wrote no word for were
  a word. They are not in the harness count, and `run` lists each one with its time so it can be listened to (see
  "Fillers Whisper drops" below).

### Stand-in session (until the owner records one)

No real session existed when this was written, so `synth-session --out DIR` builds one: the Kokoro fixture sentence "I
was going to say that the meeting moved to Thursday." said three times by the wearer, the first time with a 1.5 s pause
mid-sentence, with agent playback after each (silent in the headset) and one barge-in. It runs through the production
`Endpointer` with Silero and is written by the production `TurnObserver` and `SessionRecorder`, so its JSONL is what a
host writes. Whisper `small.en` with DTW recovers all 33 words. Agreement with the endpointer's own edges:

| Whisper timing | Events | Matched | Raw median | Raw abs p90 | Trimmed median | Trimmed abs p90 |
|---|---|---|---|---|---|---|
| word start vs onset | 4 | 4 | +16 ms | 28 ms | 0 ms | 0 ms |
| word end vs commit | 4 | 3 | +264 ms | 264 ms | +14 ms | 17 ms |

"Onset" here is the endpointer's onset less `onsetMs`, "commit" its commit less `endOfTurnSilenceMs`. Raw word ends run
to the next word by construction, so only the trimmed ends mean anything; trimmed edges are Silero's, as are the
endpointer's, so their agreement is partly by construction. What the check does show is that the DTW anchors put the
right words on each side of every pause, and the raw starts land within about 30 ms of where speech began.

| Configuration | 2+ word turns cut off (ship) | Talk-overs: 2+ word turns | Unrepaired fragments | Ship latency median | Floor latency median |
|---|---|---|---|---|---|
| silence, today | 33.3% (1/3) | 33.3% (1) | 1 | 736 ms | 1440 ms |
| two-stage, recommended | 33.3% (1/3) | 33.3% (1) | 1 | 736 ms | 1216 ms |

| Live commits | Replayed commits | Live probable cut-offs | Live rule on the replay | Harness cut-offs | Candidate filler cut-offs | Live probable talked-over | Harness talk-overs |
|---|---|---|---|---|---|---|---|
| 4 | 4 | 1 | 1 | 1 | 0 | 1 | 1 |

The 1.5 s pause is one cut-off by every definition, and the replay reproduces the live commits exactly. The talk-over
counts agree only by coincidence: the live one is the barge-in on the second answer, the harness's is the floor opening
inside the first turn's pause. Smart Turn hears the Kokoro voice as finished at the pause, so the recommendation does
not hold the floor here; synthetic speech says nothing about its thresholds. The owner's sessions will.

### Fillers Whisper drops

Whisper tends to leave out "um" and "uh". When the wearer resumes after a commit with only a filler and then goes
quiet, the words end the turn before the commit, so the commit closes the turn instead of cutting it off, and the
cut-off goes uncounted. (AMI is unaffected: its fillers are transcribed by hand, and the harness counts a cut-off
followed only by fillers as filler-only, 7 of 560 in the baseline.) Whisper is not prompted to keep fillers: that
would change its word timings, and nothing here checks them against a reference. The importer cross-checks against
the endpointer instead, and the result is reported apart from the harness's cut-offs.

1. **At import**, every live utterance (an `onset` up to the `committed` or `abandoned` that closes it) in which no
   Whisper word starts, from 0.5 s before the onset less `onsetMs` to the closing event, is **unworded**. It is saved
   in the recording's JSON as `live.unworded` with its likely voice, from the onset less `onsetMs` to the commit less
   `endOfTurnSilenceMs`, and whether it committed. The import prints them: `Live utterances with no Whisper word
   (candidate fillers): 1 committed (31.52-31.95 s), 0 abandoned as too short (not scored).`
2. Words are matched by where they **start**, not by overlap. When Whisper drops a filler, the word before it spans up
   to the next word (or the end of the chunk) and trimming to voice stretches it over the filler: on the stand-in
   below, "Thursday." ran on to the end of the "um". That word started before the previous commit, so it does not
   count.
3. **At `run`**, for the first configuration, each committed unworded span becomes a word (trimmed to voice like the
   others), the true turns are rebuilt and the commits scored again. A commit that is a cut-off only then is a
   **candidate filler cut-off**: exactly what the harness would have counted, as filler-only, had Whisper written the
   "um". `run` prints the count in the live table and lists each one: `commit at 30.40 s, voice with no word at
   31.52-31.95 s`.

They are candidates, not cut-offs: the endpointer also starts on a cough, a breath or a laugh, and the cross-check
cannot tell those from a filler. So they are in no percentage and no harness count; listen to each one. Abandoned
utterances (too short to commit) are counted at import but not scored, as the live host does not count them either.
What the cross-check does not catch:

- A filler inside a live utterance that also has words ("... moved to, um" with no commit between). Under a
  configuration whose replay commits between the word and the filler, that cut-off stays hidden.
- A filler Whisper writes as a real word. It is then an ordinary cut-off, not a filler-only one. Kokoro fillers alone
  in a chunk came back from `small.en` as "Um.", "M-M.", "MHM.", "Hem.", but also "arm", "I." and "Amams.".
- Talk-overs. A dropped filler hides the floor opening before it in the same way; only cut-offs are cross-checked.
- The stretched word distorts the rest of that turn: on the stand-in, "Thursday." moved into the filler's commit, so the
  sentence's own commit was scored as a fragment.

**Evidence on the stand-in.** `synth-session --filler FILLER.wav` adds a fourth turn: the sentence again, 1 s of
silence (the endpointer commits after 750 ms), then only the filler, then an agent answers 1.6 s later. With the
committed fixture `tests/BSpeak.Infrastructure.Tests/Fixtures/kokoro-af_heart-um.wav` (Kokoro saying "Um."):

```sh
dotnet run --project tools/BSpeak.TurnEval -c Release -- synth-session --out DIR \
  --filler tests/BSpeak.Infrastructure.Tests/Fixtures/kokoro-af_heart-um.wav
dotnet run --project tools/BSpeak.TurnEval -c Release -- import-session DIR/session-*.wav --out DIR/sessions
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --corpus DIR/sessions --per-recording
```

`small.en` wrote no word for the "um" (44 words: the sentence four times), as Whisper does on its own:

| Live commits | Replayed commits | Live probable cut-offs | Live rule on the replay | Harness cut-offs | Candidate filler cut-offs | Live probable talked-over | Harness talk-overs |
|---|---|---|---|---|---|---|---|
| 6 | 6 | 2 | 1 | 1 | 1 | 1 | 1 |

The live host counts two probable cut-offs, the mid-sentence pause and the filler resumption, because its rule needs
no words. On the replay with Whisper's words, the same rule and the harness each find only the pause. The candidate
count finds the filler resumption, at the commit after the fourth sentence. When the filler instead came about 2 s
after the sentence (1.2 s of silence plus the clip's own lead-in), Whisper heard it alone in its own chunk and wrote
"Um.": then the harness counted both, 2 cut-offs, 1 of them filler-only, and the candidate count was 0. The two
readings agree on the total. `import-session --drop-fillers` (testing only) leaves out the fillers Whisper does write,
before the words are placed, to reproduce the dropped case on demand; on that session it gives 1 harness cut-off and
1 candidate.

The unit tests (`SessionImportTests`) do the same on tone bursts with a fake transcriber: a resumption made only of a
dropped filler is one candidate and no harness cut-off; with the word before it stretched over it, still one; written
as "um", it is the same commit as a filler-only harness cut-off and no candidate; a cough after an agent started and
an abandoned noise are not candidates.

## Owner sessions

Everything above is meetings. This section scores the owner talking to an agent: **owner sessions (2, about 2.8 h)**,
172 minutes of mic audio from two b-speak sessions with one agent in the room, run with today's production settings
(ship at 750 ms, the Smart Turn floor from 1200 ms at 0.7 with the cap at 2500 ms from the ship). Only aggregates are
reported here; the recordings, their transcripts and the clips listened to stay on the owner's machine.

```sh
dotnet run --project tools/BSpeak.TurnEval -c Release -- import-session ~/.bspeak/sessions/session-<id>.wav   # each session
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --corpus sessions --per-recording --pauses --session-checks \
  --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500,FloorCapFromShip=true --config silence \
  --exclude <session-id>@<from>-<to>
# a flagged moment, cut out and transcribed for listening (the clip goes to scratch space, never the repository)
dotnet run --project tools/BSpeak.TurnEval -c Release -- clip --corpus sessions --out <scratch dir> --at <session-id>@<seconds>
```

The owner speaks for very little of that time: **25 true turns, 539 words, 3.0 minutes inside turns** (Whisper
`small.en`; `large-v3-turbo` is not installed). Most of each session is quiet: the owner working while the agents
work, and about 12 minutes of agent speech. Every number below is a count of a handful of events, so this section checks the AMI result against
this speaker; it is far too small to tune on by itself. The second session was copied while it was still being
recorded, so it has no `end` event: `import-session` now takes the live counts from the events themselves in that case
(commits, `probable-cut-off` and `probable-talked-over` events, and onsets while an agent was playing as barge-ins).

**Talking to someone else.** In one stretch of the second session (7.5 minutes, 6 of its utterances, 81 words) the
owner was talking to another agent while b-speak listened. Nothing in the room answered any of it for 11 minutes, and
the owner then told the room so in their next utterance. That stretch holds 3 of the 4 cut-offs and 2 of the 3
talk-overs at today's settings. "Meant for b-speak" below leaves it out (`--exclude`, which feeds that audio as silence
and drops its words), "all owner speech" keeps it. The two other ways a session can carry speech not meant for the
room, a cough and the agent's own voice, are below.

**Agent audio in the mic.** Agent replies played for 11.6 minutes away from the owner's words, and Silero called
**0.03%** of those windows speech (6 of about 21,800), against 54% of other people's voices in the AMI headsets. The
agents' voices do not reach the mic, so they distort none of the counts, and masking them (the AMI correction) changes
nothing here (masked and raw replays are identical). The 4 owner words inside agent speech are the owner talking over
an agent on purpose.

### Today's settings

| Corpus | Configuration | 2+ word turns cut off (ship) | Fragments | Unrepaired fragments | Talk-overs (2+ word turns) | Ship latency median / p90 | Floor latency median / p90 |
|---|---|---|---|---|---|---|---|
| Owner, meant for b-speak (22 turns, 2.4 min) | silence, the old room rule | 4.5% (1/22) | 4.3% (1/23) | 1 | 1 | 736 / 768 ms | 1440 / 1472 ms |
| Owner, meant for b-speak | **today** | **4.5% (1/22)** | **4.3% (1/23)** | **1** | **1** | **736 / 768 ms** | **1248 / 2496 ms** |
| All owner speech (25 turns, 3.0 min) | today | 16.0% (4/25) | 10.3% (3/29) | 2 | 3 | 736 / 768 ms | 1248 / 2496 ms |
| AMI (528 turns of 2+ words) | today | 29.9% | 14.5% | 11 (0.8%) | 14.0% (146 talk-overs) | 860 / 960 ms | 1438 / 2595 ms |

The replay makes as many commits as the live host did (30 of 30), and each flagged one at the same window as live. The live host released the floor 24 times for
speech meant for b-speak, 19 of them on Smart Turn and 5 at the cap.

### Live counters against the replay

| | Live | Replay with the live rule | Harness |
|---|---|---|---|
| Probable cut-offs (all owner speech) | 2 | 2 | 4 cut-offs |
| Probable talked-over (all owner speech) | 0 | | 3 talk-overs |
| Barge-ins | 6 | | |

- **Cut-offs, 2 live against 4 in the harness.** Both live ones are harness cut-offs too. The harness also counts two
  resumptions the live rule cannot: one 2.5 s after the commit and one 4.3 s after, both past the live rule's 2 s and
  inside the 5 s turn rule. The first is in the other-agent stretch, the second is a new thought (below). All three
  that are in the other-agent stretch, including both live ones, are out of the "meant for b-speak" count.
- **Talk-overs, 0 live against 3.** The harness counts the floor opening inside a turn. Live, an agent then needs time
  to answer: after a commit, **the agent started speaking a median 9.2 s later (p10 6.2 s)**, so in none of the three
  did an agent actually start before the owner carried on. Live "probable talked-over" needs real agent speech within
  1.5 s of the commit, which never happened.
- **Barge-ins.** Of the 6 onsets while an agent was playing, 4 are the owner deliberately interrupting (after 8.7 to
  24 s of agent speech). **2 were sounds too short to be speech** (abandoned under `MinSpeechMs`), and each stopped the
  agent's playback anyway; after the first, the owner had to ask the agent to repeat itself. That is not a floor
  problem, but it is the one live failure these sessions show. Fixed by ducking (issue #14, "Barge-ins on a noise" below).

### Spot check by ear

Every flagged cut-off at ship 400, 500 and 750 ms (14 distinct moments; 4 of them at today's 750) and every talk-over
(the 4 floor openings inside a turn across the floor sweep, plus the 6 live barge-ins) was cut out (5 s before to 6 s
after) and transcribed with Whisper, then classified:

| Class | Cut-offs, all 14 | Cut-offs at today's 750 ms | Talk-overs, all 10 |
|---|---|---|---|
| Real cut-off or talk-over of speech meant for b-speak | 8 | **0** | **0** |
| Intended follow-up (a new thought after a finished one) | 1 | 1 | 1 |
| The owner talking to someone else | 5 | 3 | 3 |
| The owner interrupting the agent on purpose | | | 4 |
| Cough or noise | 0 | 0 | 2 |
| Timing artifact | 0 | 0 | 0 |

- **At today's settings no flag is a real cut-off or talk-over of speech meant for b-speak.** The one flag left after
  the exclusion is a single moment counted both ways: a finished question, then 4.3 s later the owner answering it
  themselves. Two of the three flags in the other-agent stretch would have been real cut-offs had they been meant for
  the room (a trailing word 0.5 s after the commit, and an "and then" 1.9 s after); the third is a second, separate
  answer.
- **All 8 real cut-offs happen only at ship 400 or 500 ms**: mid-sentence breaths (4 of them at 500 ms, 8 at 400 ms).
- One flag shows a timing artifact as a side effect: a word's DTW anchor landed 0.35 s late, across the commit, so the
  replay scored the commit as ending one word early (a fragment) where the live transcript had it complete. It is
  still a cut-off either way.

### Ship at 500 ms (issue #3)

| Ship silence | Owner, meant: 2+ word turns cut off | Owner, meant: fragments | Owner, meant: unrepaired | All owner speech: cut off / fragments / unrepaired | AMI: cut off / fragments / unrepaired | Ship latency median (owner / AMI) |
|---|---|---|---|---|---|---|
| 400 | 5/22 | 8 | 1 | 8/25, 12, 2 | 37.9%, 533, 10 | 384 / 500 ms |
| 500 | 3/22 | 4 | 1 | 6/25, 8, 2 | 34.8%, 367, 11 | 512 / 630 ms |
| 600 | 1/22 | 1 | 1 | 4/25, 4, 2 | 32.4%, 289, 11 | 608 / 730 ms |
| **750 (today)** | **1/22** | **1** | **1** | 4/25, 3, 2 | 29.9%, 212, 11 | **736 / 860 ms** |
| 1000 | 1/22 | 1 | 1 | 4/25, 3, 2 | 23.7%, 109, 11 | 992 / 1120 ms |

Floor numbers do not move with the ship silence on either corpus (the floor waits on silence and Smart Turn), and
neither do unrepaired fragments. What 500 ms buys is the transcript about 225 ms sooner (owner) or 230 ms (AMI). What
it costs on the owner's speech is 4 real cut-offs where today has none (the spot check confirmed all four; 3 of them
ship mid-sentence fragments), all repaired by continuation merging. With agents that take a median 9.2 s to start
answering, 225 ms is under 3% of the wait. **Recommendation: do not ship at 500 ms; keep 750.** (600 ms costs nothing
on the owner's speech but 2.5 points of multi-word cut-offs and 77 more fragments on AMI, for 130 ms.)

### The floor

`FloorMinSilenceMs` 800 to 1500, `FloorThreshold` 0.5, 0.7 and 0.9, `FloorCapMs` 2000, 2500 and 3000, all with the cap
from the ship (36 combinations). A few rows:

| Floor rule | Owner, meant: talk-overs | Owner, meant: floor latency median / p90 | All owner speech: talk-overs | AMI: 2+ word turns talked over (talk-overs) | AMI: floor latency median / p90 |
|---|---|---|---|---|---|
| min 800, T 0.5, cap 2000 | 1 | 832 / 1872 ms | 4 | 21.4% (280) | 1014 / 2080 ms |
| min 1000, T 0.7, cap 2500 | 1 | 1024 / 2058 ms | 3 | 15.3% (182) | 1212 / 2596 ms |
| **min 1200, T 0.7, cap 2500 (today)** | **1** | **1248 / 2496 ms** | **3** | **14.0% (146)** | **1438 / 2595 ms** |
| min 1200, T 0.7, cap 3000 | 1 | 1248 / 2656 ms | 2 | 13.6% (140) | 1438 / 3088 ms |
| min 1200, T 0.9, cap 3000 | 1 | 1248 / 3008 ms | 2 | 12.9% (122) | 1472 / 3129 ms |
| min 1500, T 0.7, cap 2500 | 1 | 1536 / 2496 ms | 3 | 13.1% (114) | 1726 / 2601 ms |

On speech meant for b-speak, no floor rule in the grid changes the one talk-over (it is the 4.3 s self-answer, which
any floor under 3 s opens into). Smart Turn heard this speaker as finished at its first check for most turns, so the
median floor latency is simply `FloorMinSilenceMs` plus a window. A lower minimum would answer this speaker sooner at
no measured cost here, but on AMI 800 ms nearly doubles the talk-overs (146 to 280), and with agents taking 9 s to
answer, 400 ms of floor latency is not what the owner waits for today. A longer cap removes one talk-over in the
other-agent stretch for 160 to 500 ms on the slowest turns. **Recommendation: keep the floor as it is.**

### The continuation window

`room.continuationWindowMs` (3000) merges a resumption into the utterance before it when the owner starts again within
3 s of it being recorded and before any agent speech plays. The harness's repair window (`RepairWindowSeconds` 2, 3
and 5) changes no number on either corpus, because the floor opens within about 1.75 s of the ship and the harness
counts a fragment as repaired only before the floor. Live, what breaks a chain is agent speech, and that comes a median
9.2 s after a commit. After a commit, the owner carried on before any agent spoke 9 times across all their speech: 3
times within 3 s (inside the window), once 4.3 s later (the self-answer, rightly a new utterance), and 5 times after more
than 10 s (new requests). Nothing falls between 3 and 4 s. **Recommendation: keep 3000 ms.**

### How the owner differs from AMI

| Distribution | Owner, meant for b-speak | All owner speech | AMI |
|---|---|---|---|
| Silences inside a turn (VAD): p50 / p90 | 160 / 483 ms | 160 / 525 ms | 224 / 1024 ms |
| 2+ word turns whose longest silence is 750 ms or more | 4.5% | 16.0% | 26.3% |
| Floor transfer: the other side's start minus the turn's end, median | 10.0 s (agents) | 10.0 s | 1.07 s (people) |

The owner pauses less inside a turn than the meeting participants: talking to an agent, they mostly say a request in one
breath, then wait. The other side is ten times slower than a person, so the costs AMI weighs (a reply that starts 400 ms
later against a talk-over) are both small here: a talk-over needs a pause of about 6 s or more, and floor latency is
hidden behind the agent's own time to answer. Both favour leaving the defaults where they are.

### Stretched words (issue #9)

`run --session-checks` counts words whose span holds a silence of 0.3 s or more (7 of 458 meant for b-speak, 8 of
539 in all) and words that hold a whole commit, starting before the commit's silence began and ending after the commit,
which is what moves a word into the next commit and mis-scores the turn: **none at today's 750 ms**, 3 at 500 ms (all owner speech).
`run --clip-stretched` ends every session word at its first such silence (the candidate fix): it changes **no number
at 750 or at 500 ms** on either view of the owner's speech, and it does not apply to AMI. There were no candidate filler
cut-offs either (the one committed utterance with no Whisper word was a noise the live transcriber also heard as
nothing). On real speech the stretched word does not mis-score a turn, so the importer is left as it is.

### Barge-ins on a noise (issue #14)

The endpointer announces an onset after `OnsetMs` (160 ms) of voice but drops a turn shorter than `MinSpeechMs` (300
ms) as noise, and only once the end-of-turn silence has followed it. Playback used to stop at the onset, so a cough
stopped the agent for good. Two fixes were possible: duck playback at the onset and stop it only once the sound lasts
`MinSpeechMs`, or stop at the onset and resume (or replay the interrupted sentence) when the onset is dropped. b-speak
ducks (`audio.bargeInDuckDb`, -12 dB):

- **A real barge-in still registers at the onset.** The agent drops audibly at the same moment it used to stop, and
  goes silent 128 ms later. Resuming would keep the full stop at the onset, but a cough would then silence the agent for
  about 0.75 s (the end-of-turn silence the endpointer waits for before dropping it) and bring it back mid-word, or
  repeat a sentence.
- **Nothing is lost on a noise.** The agent keeps talking underneath at a quarter of the level and comes back to full
  level when the onset is dropped; with a resume, the owner would hear a gap.
- **Nothing has to be undone.** Until the sound is speech, no speech is interrupted or withdrawn, so no
  `speech-interrupted` reaches the agent's inbox and `probable talked-over` and the barge-in counts see only real
  interruptions. A resume or replay would have to take back an interruption the agent may already have read.

`run --session-checks` replays the production endpointer over each session and lists every onset inside agent speech:
whether it committed (speech) or was dropped (noise), and for speech how long after its first voiced window the onset
and the confirmation came. On the owner sessions it finds the same 6 barge-ins as the live host:

| Barge-ins | Speech | Noise | Agent goes quiet (before: stops; after: ducks) | Agent stops (after) | Added before the stop | Noise: ducked for |
|---|---|---|---|---|---|---|
| 6 | 4 | 2 | 160 ms (every one) | 288 ms (every one) | 128 ms | 736 and 768 ms, then full level |

Times are from the first voiced window to the end of the window where the endpointer decided, the same for before and
after; the device's own output latency (one PortAudio buffer) and the 15 ms ramp come on top of both. With ducking,
both noises would have left the agent talking, and none of the 4 deliberate interruptions changes except the 128 ms
between the duck and the stop. Live, `turnTaking.noiseBargeIns` counts the barge-ins that turned out to be noise, and a
recording now has a `confirmed` event for each onset that became speech.

### Result

**Today's defaults are right for this speaker, and no default changes.** At today's settings no flag on speech meant
for b-speak is a real cut-off or talk-over; every setting that ships or opens the floor sooner either adds real
mid-sentence cut-offs on the owner's speech (ship 500 ms) or adds talk-overs on AMI (a lower floor minimum), for time
the owner does not wait on today. Two things are worth doing outside these settings:

- **A noise should not stop an agent.** Two of six live barge-ins were sounds too short to be speech that still cut
  the agent off. Done: playback is now ducked at the onset and stopped only once the onset has lasted `MinSpeechMs`
  (see "Barge-ins on a noise" above).
- **Record more.** 2.4 minutes of speech meant for the room is enough to check AMI's direction, not to tune. Rerun
  this section when the owner has a few hours of their own speech.

## Words to the agents sooner (issue #56)

From the last thing you say to an agent holding your words there were two waits in a row: 750 ms of silence, to be sure
you are done, then Whisper. This section measures removing the second and shortening the first.

```sh
# part 1, the real Whisper: runs thrown away, text, cancellation, and the real pipeline in real time
dotnet run --project tools/BSpeak.TurnEval -c Release -- stt --corpus sessions --starts 100,150,200,250,300,400 --cancellation
dotnet run --project tools/BSpeak.TurnEval -c Release -- stt --corpus sessions --starts 200 --real-time
# part 2, the rule production uses (the first run with ShipText transcribes every pause; later ones read the cache)
dotnet run --project tools/BSpeak.TurnEval -c Release -- run --jobs 1 \
  --config two-stage,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500,FloorCapFromShip=true \
  --config two-stage-smart,FloorMinSilenceMs=1200,FloorThreshold=0.7,FloorCapMs=2500,FloorCapFromShip=true,ShipCapMs=750,SmartSilenceMs=500,ShipRecheckMs=100,ShipMinSilenceMs=600,ShipThreshold=0.7,ShipText=1
```

The owner's corpus has grown since the section above: **5 sessions, 3.9 h, 49 true turns, 1,144 words meant for
b-speak** (the same 7.5 minute stretch left out). Replayed at today's settings it has 5 cut-offs in 3 turns. Whisper is
`small.en` on Vulkan, with no other speech work running; the desktop's own programs kept the GPU 10 to 40% busy.

### Transcribing during the pause

Whisper starts after `audio.transcribeAfterSilenceMs` of quiet (every window below the offset threshold) that follows
enough speech to be a turn. A window at or above the offset threshold throws the run away, because its audio was not in
it. The endpointer is not consulted and not changed, so every commit, cut-off and fragment is what it was; the pipeline
run below checks that each commit falls on the window the endpointer alone gives.

| Starts after | Runs started (62 commits) | Thrown away | Same words as the whole audio (61) | Word edits | Last speech to transcript, before | After |
|---|---|---|---|---|---|---|
| 100 ms | 145 | 58% | 57 | 10 of 1,223 | 1022 / 1157 ms | 736 / 768 ms |
| 150 ms | 118 | 48% | 60 | 3 | 1033 / 1178 ms | 736 / 768 ms |
| **200 ms** | **109** | **44%** | **60** | **1** | **1048 / 1199 ms** | **736 / 768 ms** |
| 250 ms | 96 | 36% | 61 | 0 | 1036 / 1190 ms | 736 / 768 ms |
| 300 ms | 91 | 33% | 61 | 0 | 1038 / 1196 ms | 736 / 782 ms |
| 400 ms | 81 | 25% | 60 | 1 | 1040 / 1191 ms | 768 / 842 ms |

Times are median / p90, worked out from each run's own duration. One commit of the 62 had a faint sound late in the
silence, so it had no good run and was transcribed afterwards, as before. 200 ms is the default: the text is the same
(the differences at 200 ms are punctuation, and one word), and it leaves the early end below enough time. Whisper alone
takes a median of 280 ms, and gives the same text every time it hears the same audio.

**Cancelling a run.** Whisper.net gives a cancelled call back within 2 ms, but the step already on the GPU finishes
first. A real run queued at the moment of the cancel took 418 to 494 ms (median) against 411 to 439 ms alone, on the ten
longest utterances, whenever the cancel came. The worst single run was about 120 ms slower than the slowest one alone. That
is all a person who pauses again and again can cost: only one run is ever going, and each new one waits for at most the
end of one cancelled step.

**Through the real pipeline, in real time.** Every utterance was fed to the real `CapturePipeline` at the speed of speech,
on the speech meant for b-speak, twice. The three modes took turns on each recording, so a busier GPU falls on all of them.
The last row is the next section's rule.

| | Turns | Last speech to transcript, median / p90 / max | Mean | Turn's end to transcript, median / p90 | Ended early |
|---|---|---|---|---|---|
| before | 112 | 1176 / 1388 / 1615 ms | 1207 ms | 421 / 623 ms | 0 |
| **transcribing from 200 ms** | 112 | **738 / 860 / 1047 ms** | 772 ms | 0 / 69 ms | 0 |
| **and turns may end early** | 112 | **705 / 840 / 1059 ms** | 718 ms | 0 / 71 ms | 60 |

**On AMI** (300 commits, 10 without a good run): the same words in 271 of 290, 44 word edits in 2,461 words (1.8%), against 1 in
1,223 on the owner's speech; AMI headsets pick up other people. Of the 2,644 runs its 1,532 commits start, 44% are thrown away.
Last speech to transcript goes from 1011 / 1155 to 748 / 864 ms (worked out from run times).

### Ending the turn early

Three ways to decide that the silence need not run to 750 ms, all with 750 ms as the fallback (`ShipCapMs=750`). Before
looking at AMI the margin was set at 1.0 point of multi-word turns cut off, 0.5 points of fragments, and no more
unrepaired fragments. On the owner's speech there is no margin.

| Rule | Owner: cut-offs | Owner: fragments | Owner: ship latency median / p90 | AMI: 2+ word turns cut off | AMI: cut-offs | AMI: fragments | AMI: unrepaired | AMI: ship latency median / p90 |
|---|---|---|---|---|---|---|---|---|
| **750 ms of silence, before** | 5 | 5 | 736 / 768 ms | 29.9% (158) | 560 | 14.5% (212) | 11 | 860 / 960 ms |
| 600 ms of silence | 5 | 5 | 608 / 640 ms | 32.4% (171) | 694 | 17.8% (289) | 11 | 730 / 832 ms |
| *Smart Turn alone* | | | | | | | | |
| from 200 ms, T 0.7 | 14 | 11 | 224 / 746 ms | 38.8% (205) | 908 | 19.5% (361) | 10 | 409 / 860 ms |
| from 300 ms, T 0.9 | 10 | 8 | 320 / 768 ms | 35.4% (187) | 739 | 16.4% (274) | 10 | 594 / 940 ms |
| from 300 ms, T 0.95 | 10 | 8 | 400 / 768 ms | 33.1% (175) | 680 | 15.3% (245) | 10 | 768 / 950 ms |
| from 300 ms, T 0.98 | 8 | 7 | 736 / 768 ms | 31.2% (165) | 610 | 14.7% (223) | 11 | 822 / 958 ms |
| from 400 ms, T 0.9 | 7 | 6 | 416 / 768 ms | 32.8% (173) | 681 | 15.5% (250) | 10 | 684 / 942 ms |
| from 500 ms, T 0.9 | 7 | 6 | 544 / 768 ms | 31.2% (165) | 629 | 14.5% (224) | 11 | 752 / 944 ms |
| from 500 ms, not before 600, T 0.7 | 5 | 5 | 640 / 768 ms | 30.9% (163) | 604 | 14.4% (218) | 11 | 812 / 936 ms |
| *The transcript alone (T 0)* | | | | | | | | |
| ends a sentence, from 300 ms | 11 | 9 | 512 / 714 ms | 32.0% (169) | 690 | 16.3% (264) | 11 | 650 / 944 ms |
| *Both* | | | | | | | | |
| from 300 ms, T 0.5 | 6 | 5 | 528 / 746 ms | 31.2% (165) | 638 | 14.7% (229) | 11 | 742 / 948 ms |
| from 300 ms, T 0.7 | 6 | 5 | 528 / 746 ms | 31.1% (164) | 633 | 14.7% (228) | 11 | 768 / 950 ms |
| from 300 ms, T 0.95 | 6 | 5 | 592 / 768 ms | 30.5% (161) | 601 | 14.4% (218) | 11 | 800 / 956 ms |
| from 500 ms, not before 544, T 0.7 | 6 | 5 | 576 / 768 ms | 30.3% (160) | 608 | 14.6% (222) | 11 | 772 / 950 ms |
| from 500 ms, not before 576, T 0.7 | 5 | 5 | 608 / 768 ms | 30.3% (160) | 598 | 14.6% (221) | 11 | 794 / 950 ms |
| **from 500 ms, not before 600, T 0.7 (production)** | **5** | **5** | **640 / 768 ms** | **30.3% (160)** | **588** | **14.3% (215)** | **11** | **818 / 952 ms** |
| from 500 ms, not before 600, T 0.9 | 5 | 5 | 640 / 768 ms | 30.3% (160) | 585 | 14.3% (214) | 11 | 822 / 954 ms |
| from 500 ms, not before 650, T 0.7 | 5 | 5 | 672 / 768 ms | 30.1% (159) | 582 | 14.4% (215) | 11 | 839 / 952 ms |

Smart Turn is asked every 100 ms after its first check in every row (asking once loses most of the gain at high
thresholds and changes no conclusion), transcription starts at 200 ms, and "both" waits for the text as long as Whisper
really took. The floor numbers are the same in every row to within a window: the floor counts silence from your last speech.

- **Below 600 ms, neither signal is enough alone.** Smart Turn hears the fall at the end of a clause and ships half sentences;
  the transcript has a full stop on many half sentences too. They are wrong in different places: together, at any
  threshold from 0.5 to 0.95, they add one cut-off on the owner's speech and no fragment.
- **That one cut-off is real, and no threshold removes it.** The owner finishes a sentence, pauses for about 0.6 s, and goes
  on with the same request in a new sentence. The sentence was complete, so both signals are right about it; only waiting tells. This is
  what limits the rule: from 576 ms on it is gone, so production does not end a turn before 600 ms (19 windows, two more
  than the last setting that fails).
- **A refinement that did not help.** Refusing a sentence that ends on a word like "and" or "so" (`ShipText=2`)
  changed AMI by 3 cut-offs at most and the owner's sessions not at all once Smart Turn agrees too. It is not in production.
- **On AMI** the rule costs 0.4 points of multi-word turns cut off (2 turns; 28 more cut-offs in all, 25 of them after finished
  sentences), and 3 fragments more among 33 more commits. Shipping at a fixed 600 ms costs 2.5 points and 77 more fragments.
- **The owner's sessions do not show that the models are needed at 600 ms.** On speech meant for b-speak, a plain 600 ms of
  silence adds no cut-off either, nor does Smart Turn without the transcript, and the plain silence is faster (608 / 640 ms).
  The case for the rule is AMI, where plain 600 ms adds 134 cut-offs and the rule 28 (Smart Turn without the transcript:
  44), and all of the owner's speech with the left-out stretch, where plain 600 ms adds one cut-off and the rule none.

**What this rests on.** 49 turns of one speaker, and the 600 ms was chosen on the same sessions it is scored on. The
failing case sat two windows away. Recordings mark early commits (`earlyAfterMs`), so new sessions can be scored
against it, and `turn.earlyEnd: false` turns it off.

**Live, it gains less than the replay says.** The replay gives a ship median of 640 ms with Whisper times measured on a
quieter GPU (median 298 ms). In the real-time run above the early end took the median from 738 to 705 ms and the mean from
772 to 718 ms. 60 of 112 turns ended early, at 646 ms on average; 21 had no transcript yet when the silence ran out, in 14 Smart Turn
was not sure, 11 did not end a sentence, and in 6 both agreed too late. An earlier run that did not alternate the modes showed no
gain (752 and 753 ms, 20 of 56 turns early). A faster Whisper, not a looser rule, is what would end more turns early.

### What limits a fast agent now

The floor never opens before 1200 ms of silence. Before, the transcript itself came later than that in 9 to 14 of 56 turns,
depending on how busy the GPU was. Now it does in none of the 56 (3 of 300 on AMI). So the floor is always the last thing a fast
agent waits for: it has its words about 460 ms before the floor can open, and any reply ready sooner than that waits for the
floor (median 1248 ms, p90 2496 ms from your last word in the replay). Ending a turn early gives an agent longer to think, and makes a
reply audible sooner only when the agent needs more than that. The floor rule itself is unchanged.

Two things moved with the transcript. The continuation window (3 s) runs from when an utterance is recorded, so it now closes
about 0.3 to 0.4 s sooner after your last word. In the owner's recordings no resumption fell where that matters (none between 2.3 and
3.7 s after the transcript). And agents have their words sooner, but not a sooner floor.
