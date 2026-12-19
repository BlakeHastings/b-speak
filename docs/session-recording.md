# Session recording and the probable cut-off counts

Two things for answering "how often does it cut me off?" from real use rather than guesswork:

- **Live counts**, always on: `bspeak host get` shows `turnTaking` with the number of commits, barge-ins (and how many of them were noise), the two probable cut-off heuristics below, and floor releases by reason (`floorReleases`). The host log gets a `[turns]` line for each probable cut-off.
- **Session recording**, off unless you turn it on: the mic exactly as the endpointer heard it, plus the turn events, so a session can be replayed offline against a changed endpointer.

## Privacy

Recording writes your voice to disk. It is off by default. When `audio.recordSessionsDir` is set, the host writes two files per run into that folder and nowhere else, and nothing is ever uploaded. Delete the folder to delete the recordings. A relative path is under the b-speak folder (`~/.bspeak`); `~` is your home folder.

```json
{ "audio": { "recordSessionsDir": "recordings" } }
```

`bspeak host get` shows the WAV being written under `audio.recording`.

## The heuristics

All times are in the capture clock: seconds of audio fed to the endpointer (the sample offsets below, divided by 16 000).

- **Commit**: the endpointer ended your turn and sent it to speech to text.
- **Barge-in**: the endpointer heard you start (onset) while an agent's speech was playing. With `audio.bargeInDuckDb` set (the default) the onset only ducks the agent; it stops once the sound lasts `minSpeechMs` (a `confirmed` event).
- **Noise barge-in** (`noiseBargeIns`): a barge-in the endpointer then dropped as too short to be speech. With ducking the agent carried on at full level; without it, it was stopped.
- **Probable cut-off**: after a commit, your next onset came within **2 s** of the commit, before any agent speech began playing. The endpointer probably ended your turn mid-thought. Logged as `[turns] probable cut-off: resumed 0.9 s after commit`.
- **Probable talked-over**: a barge-in on agent speech that began within **1.5 s** of your previous commit. The agent probably started over the rest of your thought.

Both "probable" verdicts are taken at the onset but only counted once the new turn commits, so a cough the endpointer drops as noise does not count. Only the first turn after a commit is judged. The onset is reported about `onsetMs` (160 ms) after you actually started again, so "resumed after" slightly overstates the gap; the 2 s window allows for that. These are heuristics: a quick follow-up thought also counts as a cut-off, and a deliberate interruption of a fast agent counts as talked-over.

## Files

Per host run, in `recordSessionsDir`: `session-yyyyMMdd-HHmmss.wav` and `session-yyyyMMdd-HHmmss.jsonl` (local start time; `-2`, `-3` and so on if the name is taken).

### WAV

- 16 kHz, mono, 32-bit IEEE float (format 3), a plain 44-byte header, then samples. Nothing follows the data chunk. About 230 MB per hour.
- The samples are exactly what the endpointer and voice detection saw: after resampling from the device rate, cut into 512-sample windows, and **after** the mute-while-playing zeroing (with `audio.muteMicWhilePlaying` on, agent playback shows as digital silence; it is off by default). Only whole windows are written, so the sample index of the WAV is the capture clock.
- The header's lengths are patched about once a second and on close. If the host dies, the header may be stale or zero: read samples from byte 44 to the end of the file (`SessionWav.Read` does). Readers that trust the header still get a valid WAV up to the last patch.
- The writer runs on its own task; the capture thread only queues the window it already has.

### JSONL

One JSON object per line. Every line has `type`, `sample` (offset into the WAV, the capture clock) and `at` (wall-clock UTC, for lining up with `host.log`). Lines are written in the order they were queued, which can differ slightly from `sample` order across threads: sort by `sample` when replaying.

| `type` | When | Other fields |
|---|---|---|
| `session` | first line | `version` (1), `sampleRate`, `windowSamples`, `wav` (file name), `audio` (what the samples are), `endpointer` (every endpointer setting in force: `onsetThreshold`, `offsetThreshold`, `onsetMs`, `minSpeechMs`, `endOfTurnSilenceMs`, `preRollMs`, `maxUtteranceSeconds`, `muteMicWhilePlaying`, `deviceSampleRate`), `heuristics` (`cutOffWindowSeconds`, `talkedOverWindowSeconds`), `bargeIn` (`duckDb`: `audio.bargeInDuckDb`, null when an onset stops playback at once), `floor` (the floor rule in force: `rule` `smart-turn` or `fallback`, `fallbackReason` when there is one, `minSilenceMs`, `threshold`, `recheckMs`, `capMs`, `capFrom` (`ship`), `fallbackGapMs`), `earlyEnd` (the rule that may end a turn early: `minSilenceMs`, `threshold`, `recheckMs`; absent when every turn ends by silence) |
| `onset` | the endpointer announced you started speaking (the end of the window where it did) | |
| `confirmed` | the sound since that onset lasted `minSpeechMs`: it is speech, and a barge-in now stops the agent (older hosts did not write it; their header has no `bargeIn`) | |
| `committed` | the endpointer ended your turn | `utterance` (1, 2, ...), `startSample` (first sample of the audio sent to speech to text, pre-roll included), `earlyAfterMs` (only when the turn ended early: the silence it came after; without it the whole `endOfTurnSilenceMs`, or the length cap, ended the turn) |
| `abandoned` | a turn was dropped as too short to be speech | |
| `transcript` | the turn's text was ready: often at the commit, since speech to text starts during the pause (runs thrown away because you carried on are never recorded) | `utterance`, `text`; `sample` is the commit's offset, `arrivedAtSample` when the text arrived |
| `floor-released` | the floor rule let an agent have the floor after your turn (the end of the window where it did) | `reason` (`smart-turn`, `cap` or `fallback`), `probability` (Smart Turn's answer, for `smart-turn` only), `checkedAtSample` (the end of the audio Smart Turn heard; earlier than `sample` when its answer came back a window or two later) |
| `probable-cut-off` | a turn that began as a probable cut-off committed | `utterance`, `resumedAfterSeconds` |
| `probable-talked-over` | a turn that began as a probable talked-over committed | `utterance`, `agentStartedAfterSeconds` |
| `playback-started` | an agent's speech began playing | `speechId`, `participant` |
| `playback-finished` | it played to the end | `speechId`, `participant` |
| `playback-interrupted` | it was cut off (you talked, or playback failed) | `speechId`, `participant`, `heardThrough` (sentences heard) |
| `end` | last line, on any clean stop (including the empty-room stop) | `commits`, `bargeIns`, `probableCutOffs`, `probableTalkedOver`, `noiseBargeIns`, `earlyEnds`, `floorReleases` (`smartTurn`, `cap`, `fallback`) |

Playback events come from the room's event log and are stamped with the capture clock when the observer sees them, a few milliseconds late at most.

Example, from the fixture test (a sentence with a 1.6 s pause inserted mid-way):

```
{"type":"session","sample":0,"at":"2026-12-13T22:03:06.64+00:00","version":1,"sampleRate":16000,"windowSamples":512,"wav":"session-20261213-160306.wav","audio":"endpointer input: 16 kHz mono float32","endpointer":{"onsetThreshold":0.5,"offsetThreshold":0.3,"onsetMs":160,"minSpeechMs":300,"endOfTurnSilenceMs":750,"preRollMs":250,"maxUtteranceSeconds":45,"muteMicWhilePlaying":false,"deviceSampleRate":16000},"heuristics":{"cutOffWindowSeconds":2,"talkedOverWindowSeconds":1.5}}
{"type":"onset","sample":8192,"at":"..."}
{"type":"committed","sample":32256,"at":"...","utterance":1,"startSample":1536}
{"type":"transcript","sample":32256,"at":"...","utterance":1,"text":"...","arrivedAtSample":33280}
{"type":"onset","sample":49152,"at":"..."}
{"type":"committed","sample":84992,"at":"...","utterance":2,"startSample":42496}
{"type":"probable-cut-off","sample":84992,"at":"...","utterance":2,"resumedAfterSeconds":1.06}
{"type":"transcript","sample":84992,"at":"...","utterance":2,"text":"...","arrivedAtSample":84992}
{"type":"end","sample":96256,"at":"...","commits":2,"bargeIns":0,"probableCutOffs":1,"probableTalkedOver":0}
```

## Where it hooks in

`CapturePipeline` takes an optional `ICaptureObserver` and makes one call per 32 ms window (`Window(window, result)`, right after the endpointer and before the room hears about it) one per transcript (`Transcribed(text)`), and one per floor release (`FloorReleased(release)`). It does not change endpointing or the floor. In the host the observer is `TurnObserver`, which owns the capture clock, feeds `TurnMetrics` (in the application layer, pure and unit tested), follows the room's event log for agent playback, and hands audio and events to `SessionRecorder`. `AudioRuntime.RunCaptureAsync` closes the observer when the host's stopping token is cancelled, which every stop path does: `bspeak host delete`, the empty-room stop, Ctrl+C.

## Relation to the turn-taking eval corpus

The turn-taking harness (`docs/turn-taking-eval.md`, `tools/BSpeak.TurnEval`) converts a recording with `import-session path/to/session-*.wav` (the JSONL must sit beside the WAV) into `~/.bspeak/eval/sessions`, kept apart from the AMI corpus, and scores it with `run --corpus sessions`. The wearer's words come from local Whisper, the others are the agents' playback spans, and the live counts in the `end` event are printed beside the harness's. See "Session recordings" in that document for the turn rule and how the two cut-off counts differ. Whisper drops fillers such as "um", so the importer also uses the `onset` and `committed` events to find utterances with no Whisper word, and `run` reports the cut-offs they would add as a separate count of candidates ("Fillers Whisper drops" there).
