# Configuration

`~/.bspeak/config.json` is written on first run. The speech models are easier to change with `bspeak model patch`, which asks. For the rest, edit the file. Then restart the host: `bspeak host delete` stops it, and the next `bspeak` command starts it again. `bspeak config get` shows where the file is and what it says.

- [Settings](#settings)
- [Models and the GPU](#models-and-the-gpu)
- [Updates](#updates)
- [Diagnostics](#diagnostics)

## Settings

| Setting | Default | |
|---|---|---|
| `stt.provider`, `stt.model` | `whisper`, `small.en` | Or `large-v3-turbo` for accuracy; `openai` with `stt.endpoint` for a remote `/v1/audio/transcriptions` |
| `stt.backend` | `auto` | Where Whisper runs: `auto` (the GPU when there is one, else the CPU), `vulkan` or `cpu`. See [Models and the GPU](#models-and-the-gpu) |
| `tts.providers` | `["phonon-server", "phonon", "kokoro"]` | Tried in order: the first that runs on this machine speaks, and the next takes over if it fails. `phonon-server` runs Gradium's streaming server in Docker for you (container `bspeak-phonon`, left running between hosts; `docker rm -f bspeak-phonon` removes it); `phonon` is their CLI; Kokoro runs anywhere. `openai` with `tts.openAi.endpoint` adds any `/v1/audio/speech` server (Gradium's streaming `ptts-openai-server`, a LiteLLM gateway) |
| `tts.phonon.voices`, `tts.kokoro.voices` | six built-in voices each | Phonon names come from Gradium's catalog; voices map across providers by position |
| `audio.inputDevice`, `audio.outputDevice` | `default` | A name fragment or index from `bspeak device list` |
| `audio.endOfTurnSilenceMs` | `750` | How long a pause ends your turn and sends your words to the agents (they start thinking; they may not speak yet). A turn you have clearly finished may end a little sooner: `turn.earlyEnd` |
| `audio.transcribeAfterSilenceMs` | `200` | Speech to text starts after this much quiet, while the pause that may end your turn is still running, so your words are usually ready the moment the turn ends. On a CPU too slow to finish within the pause it waits for the turn to end, as a run thrown away would hold up the next one. If you carry on, that run is thrown away. It does not change when a turn ends. Higher throws fewer runs away (less GPU or CPU work in your pauses) and may deliver later; `0` waits for the turn to end. Local Whisper only: a remote endpoint is only ever sent finished turns |
| `audio.bargeInDuckDb` | `-12` | When you seem to start talking over an agent, its voice drops by this much at once, and stops only once the sound has lasted long enough to be speech (about 0.3 s). A cough or a click is dropped as noise and the agent carries on at full level. `null` stops the agent at the first sound, cough or not |
| `turn.smartTurn` | `true` | Decide when an agent may start talking (the floor) with Pipecat's Smart Turn model (8.7 MB, downloaded on first use), which hears whether you sound finished. `false`, or a missing or failing model, opens the floor `turn.floorFallbackGapMs` after you stop. `bspeak host get` shows which rule is in force under `audio.floor` |
| `turn.floorMinSilenceMs` | `1200` | The floor never opens before this much silence. Lower answers sooner and talks over more thinking pauses |
| `turn.floorThreshold` | `0.7` | How sure Smart Turn must be that you finished. Higher holds the floor more often (fewer talk-overs, more waits up to the cap). Measured under ONNX Runtime 1.22.0 |
| `turn.floorRecheckMs` | `300` | While Smart Turn hears "not done", ask again this often. Lower notices you finished sooner, at more CPU |
| `turn.floorCapMs` | `2500` | The floor opens at this much silence whatever Smart Turn says, counted from your last speech before the turn was sent, so noise cannot stretch it. Lower bounds the slowest replies, and talks over more long pauses |
| `turn.floorFallbackGapMs` | `1000` | Without Smart Turn: the floor opens this long after you stop. Lower answers sooner and talks over more |
| `turn.earlyEnd` | `true` | Send your words before the whole `audio.endOfTurnSilenceMs` when two things agree that you finished: Smart Turn hears it in your voice, and the text transcribed during the pause ends a sentence. `false`, or no Smart Turn, no local Whisper or `audio.transcribeAfterSilenceMs` at `0`, always waits for the whole pause. It never changes when an agent may start talking |
| `turn.earlyEndMinSilenceMs` | `600` | A turn never ends early before this much silence. Lower sends sooner, and splits a request when you pause between two of its sentences |
| `turn.earlyEndThreshold` | `0.7` | How sure Smart Turn must be that you finished before a turn ends early. Higher does it less often |
| `room.userGapMs` | `700` | The pause after one agent finishes before the next may start, and after a typed `bspeak utterance post` |
| `audio.keepAliveDb` | `-80` | A faint noise floor between speeches so wireless headsets do not power down and clip the next sentence; `null` turns it off |
| `audio.recordSessionsDir` | `null` (off) | Opt-in: records your voice. Each host run writes a WAV of the mic exactly as the turn detector heard it, and a JSONL of turn events, into this folder (relative paths are under `~/.bspeak`). Nothing is written anywhere else and nothing is uploaded. For tuning turn-taking; see [session-recording.md](session-recording.md) |
| `audio.enabled` | `true` | `false` runs without devices |
| `room.shutdownWhenEmptySeconds` | `10` | Once the last agent has left and nothing is left to play, the host stops after this many seconds unless someone joins. A host nobody has joined yet keeps running. `null` or `0` keeps it running until `bspeak host delete` |
| `host.network` | `false` | `true` shares every host the CLI starts on the local network, with no authentication. Without it, a room is local until you share it: `bspeak host post --network`, or `bspeak host patch --network on` while it runs ([remote-agents.md](remote-agents.md)) |
| `port` | `0` | The TCP port a shared room listens on (`0` means 47474). A host started local listens on it for this machine's own commands instead (`0` picks a free port), so sharing that host later needs another port: `bspeak host patch --network on --port <n>`. `--port` on `host post` or `host patch` overrides it |
| `room.name` | the machine name | What agents on other machines join the room by |

## Models and the GPU

`bspeak model get` shows the speech to text models, where they run and the voice engines, with what is in use and what needs a download. `bspeak model patch` changes them:

```sh
bspeak model patch                                  # at a terminal: asks, and Enter keeps what is set
bspeak model patch --stt base.en --backend cpu      # or say it
bspeak model patch --tts kokoro,phonon              # the voice engines to try, in order
```

It changes only those settings in `config.json` and keeps your comments. A running host keeps its old settings until it restarts. `bspeak setup` asks the same questions at a terminal (`--yes` skips them).

**The GPU backend.** On Windows and Linux (x64), Whisper uses a GPU from any maker through Vulkan. That needs an extra 35 MB download, which `bspeak setup`, `bspeak model pull` and the host's first start fetch when Vulkan offers a GPU. It is the official [Whisper.net.Runtime.Vulkan](https://www.nuget.org/packages/Whisper.net.Runtime.Vulkan) package from nuget.org, checked against a checksum built into b-speak, and kept in `~/.bspeak/models/whisper-vulkan-<version>`. On Apple silicon Whisper uses Metal, with nothing to download.

| `stt.backend` | |
|---|---|
| `auto` | The GPU when there is one. Downloads the GPU backend only when Vulkan offers a GPU |
| `vulkan` | The same, and downloads the GPU backend even when no GPU was found |
| `cpu` | Never the GPU, and no warning about it |

Whatever is set, b-speak falls back to the CPU rather than not start. On a desktop CPU a 4 second sentence takes `small.en` about 3.7 seconds, against a quarter of a second on its GPU; `base.en` takes about 1 second on the CPU.

**When it is on the CPU and you did not choose that**, `bspeak setup`, `selftest`, `host get`, `model list` and the room view say why and what to run, and your agent tells you once. In JSON it is `audio.sttBackend` in `bspeak host get`, with the reason in `why`:

| `why` | |
|---|---|
| `chosen` | `stt.backend` is `cpu` |
| `not-supported` | There is no GPU build for this platform |
| `no-device` | Vulkan found no GPU, or only a software one (such as llvmpipe), which runs on the CPU |
| `not-downloaded`, `download-failed`, `downloading` | The backend is not here. A host waits up to 30 seconds for it when it starts, then goes on with the CPU |
| `restart-needed` | It arrived after this host started |
| `damaged` | A file does not match its checksum. `bspeak model pull` replaces it |
| `load-failed` | It is here but did not load, or the GPU would not take the model, for example with no memory left |

The GPU named is the first one Whisper's own device list offers, which is the one it uses. b-speak does not measure whether that GPU is faster than your CPU: `bspeak selftest` shows how long a sentence takes.

## Updates

```json
{ "updates": { "channel": "stable", "auto": true } }
```

- `channel`: `stable` (tagged releases, the default), `edge` (a build of every merge to main, once its tests pass) or `nightly` (a build of main once a night, published only on nights when main has changed and its tests pass). On `edge` and `nightly` you also get a stable release when it is newer than the channel's build. Edge and nightly built from the same commit have the same version, so switching between them installs nothing until a newer build ships.
- `auto`: `false` to be asked instead. The agent's first command (`bspeak brief get`) then tells it to ask you, and it runs `bspeak update` if you agree.

The host checks for a new release once a day and downloads it in the background. It installs it only when nobody is using b-speak: when the host stops because the room is empty, or when you run `bspeak host delete`. Never in the middle of a conversation. The next time an agent joins, its brief says what changed. If anything goes wrong, b-speak stays on the version it had and says so. You can also run `bspeak update` yourself, or rerun the install line.

Switching channel never installs an older version: going from `edge` or `nightly` back to `stable`, you stay on your build until a newer stable release ships, and going from `edge` to `nightly` (usually a little behind it) you stay on the edge build until a newer nightly ships. Copies built from source never update themselves; use git.

## Diagnostics

The host log is `~/.bspeak/host.log`; `bspeak host get` shows audio state, devices, who is in the room, and `turnTaking`: how many turns ended, how many times you talked over an agent (`bargeIns`, and `noiseBargeIns`: how many of those were sounds too short to be speech, which only ducked the agent), two counts of probable cut-offs (you started again within 2 s of a turn ending, before any agent spoke; or an agent started within 1.5 s and you talked over it), `earlyEnds` (turns that did not wait for the whole pause, see `turn.earlyEnd`), and `floorReleases`: how many times the floor opened because Smart Turn heard you finish, because the cap was reached, or by the fixed gap. The cut-off counts are heuristics, so they say "probable".
