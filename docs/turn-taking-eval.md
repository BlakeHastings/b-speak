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
`--corpus DIR`.

### Plugging in a different strategy

The harness replays through `IEndpointingStrategy` (`tools/BSpeak.TurnEval/Strategies.cs`), which has the same shape
as `Endpointer.Process`: one window and its voice probability in, `None`, `Onset`, `Committed` (with audio) or
`Abandoned` out. To try something new (an audio end-of-turn classifier, a transcript-aware rule), implement it and add
one line to `Strategies.All`:

```csharp
["smart-turn"] = ctx => new SmartTurnStrategy(ctx.Options, modelPath),
```

then `run --strategy smart-turn`, with any `--set` or `--sweep`. The strategy gets the `AudioOptions` under test and the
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
  turns. The room then waits `FloorGapMs` (700 ms) more before an agent may speak, and speech to text runs in that time.
- **Merged** turn: delivered, but no commit closed it before the wearer's next turn began (the wearer spoke again
  inside the end-of-turn silence). **Missed** turn: none of its words were in any commit (too quiet for Silero, or
  abandoned as shorter than `MinSpeechMs`).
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
