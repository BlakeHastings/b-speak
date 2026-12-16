# b-speak

Talk with your coding agents and hear them talk back, so you can keep driving them while your hands are busy: doing the dishes, walking around, away from the keyboard. A small local host owns your headset, speech to text and text to speech. Agents in any harness with a shell (Claude Code, Codex, OpenCode, Cursor, Gemini CLI, your own scripts) use the `bspeak` command to hear what you say and to speak. Several agents can share the room: they answer when addressed and take turns.

## Get started

Paste this to your coding agent:

```
Install b-speak for me by following https://raw.githubusercontent.com/BlakeHastings/b-speak/main/INSTALL.md
```

It installs the `bspeak` command, downloads the voice models, checks they work, and gives itself the b-speak skill if your harness supports skills. Then start a new session and say something like "let's talk using b-speak".

You need a **headset**, so the microphone does not hear the agent's voice. Windows, macOS (Apple silicon) and Linux (x64) are supported; Windows is the most tested. Docker is optional and gives the fastest voice.

### Install it yourself

- Windows (PowerShell): `irm https://raw.githubusercontent.com/BlakeHastings/b-speak/main/install.ps1 | iex`
- macOS or Linux: `curl -fsSL https://raw.githubusercontent.com/BlakeHastings/b-speak/main/install.sh | sh`

Then `bspeak setup` to download the models (about 900 MB, once) and `bspeak selftest --play` to hear it. Claude Code users: `bspeak skill install --claude`.

### Updates

The host checks for a new release once a day and downloads it in the background. It installs it when nobody is using b-speak: when the host stops because the room is empty, or when you run `bspeak host delete`. Never in the middle of a conversation. The next time an agent joins, its brief says what changed. If anything goes wrong, b-speak stays on the version it had and says so. You can also run `bspeak update` yourself, or rerun the install line.

Settings, in `~/.bspeak/config.json`:

```json
{ "updates": { "channel": "stable", "auto": true } }
```

- `channel`: `stable` (tagged releases, the default) or `edge` (a nightly build of main, published only on nights when main has changed and its tests pass).
- `auto`: `false` to be asked instead. The agent's first command (`bspeak brief get`) then tells it to ask you, and it runs `bspeak update` if you agree.

Going from `edge` back to `stable` never installs an older version: you stay on the edge build until a newer stable release ships. Copies built from source never update themselves; use git.

## Use it

Start a sentence with an agent's name ("Atlas, run the tests") when more than one is in the room. Talk over an agent to interrupt it. Say "stop listening" to pause the microphone and "start listening" to resume; you hear a tone each time. Ask an agent to turn the volume down or up, or to use a different voice; it changes them for you, and both are remembered.

With several agents, say "hands up" to stop them taking turns on their own. Each agent then raises a hand (you hear a soft chime) and waits until you call on it: "Atlas, go ahead", or "next" for whoever was first. Agents keep working while their hand is up and keep what they want to say current, so you never get a stale message. Answers to something you asked an agent skip the line. Ask "who has their hand up?" to hear the list, and say "open floor" to go back.

To see the room, run `bspeak room tui` in a spare terminal. It shows who is in the room, who is talking, who has a hand up and what they want to say, and a running log of what was said. Space pauses or resumes listening, `+` and `-` change the volume, `h` switches between hands up and an open floor, number keys (or `n` for next) call on a hand, and `q` quits. `bspeak room tui --demo` plays a scripted room with no host and no audio, to see what it looks like.

The usual setup pairs a quick conversational agent with a deeper one working in the background, so the conversation never waits on a long tool call. The skill and `bspeak brief get` describe it.

Without a mic, or to test: `bspeak utterance post "Atlas, what's the status?"` types as if you had said it, and `bspeak serve --no-audio` prints speech instead of playing it.

## Configure

`~/.bspeak/config.json` is written on first run. Edit it and restart the host (`bspeak host delete`; the next command starts it again).

| Setting | Default | |
|---|---|---|
| `stt.provider`, `stt.model` | `whisper`, `small.en` | Or `large-v3-turbo` for accuracy; `openai` with `stt.endpoint` for a remote `/v1/audio/transcriptions` |
| `tts.providers` | `["phonon-server", "phonon", "kokoro"]` | Tried in order: the first that runs on this machine speaks, and the next takes over if it fails. `phonon-server` runs Gradium's streaming server in Docker for you (container `bspeak-phonon`, left running between hosts; `docker rm -f bspeak-phonon` removes it); `phonon` is their CLI; Kokoro runs anywhere. `openai` with `tts.openAi.endpoint` adds any `/v1/audio/speech` server (Gradium's streaming `ptts-openai-server`, a LiteLLM gateway) |
| `tts.phonon.voices`, `tts.kokoro.voices` | six built-in voices each | Phonon names come from Gradium's catalog; voices map across providers by position |
| `audio.inputDevice`, `audio.outputDevice` | `default` | A name fragment or index from `bspeak device list` |
| `audio.endOfTurnSilenceMs` | `750` | How long a pause ends your turn and sends your words to the agents (they start thinking; they may not speak yet) |
| `audio.bargeInDuckDb` | `-12` | When you seem to start talking over an agent, its voice drops by this much at once, and stops only once the sound has lasted long enough to be speech (about 0.3 s). A cough or a click is dropped as noise and the agent carries on at full level. `null` stops the agent at the first sound, cough or not |
| `turn.smartTurn` | `true` | Decide when an agent may start talking (the floor) with Pipecat's Smart Turn model (8.7 MB, downloaded on first use), which hears whether you sound finished. `false`, or a missing or failing model, opens the floor `turn.floorFallbackGapMs` after you stop. `bspeak host get` shows which rule is in force under `audio.floor` |
| `turn.floorMinSilenceMs` | `1200` | The floor never opens before this much silence. Lower answers sooner and talks over more thinking pauses |
| `turn.floorThreshold` | `0.7` | How sure Smart Turn must be that you finished. Higher holds the floor more often (fewer talk-overs, more waits up to the cap). Measured under ONNX Runtime 1.22.0 |
| `turn.floorRecheckMs` | `300` | While Smart Turn hears "not done", ask again this often. Lower notices you finished sooner, at more CPU |
| `turn.floorCapMs` | `2500` | The floor opens at this much silence whatever Smart Turn says, counted from your last speech before the turn was sent, so noise cannot stretch it. Lower bounds the slowest replies, and talks over more long pauses |
| `turn.floorFallbackGapMs` | `1000` | Without Smart Turn: the floor opens this long after you stop. Lower answers sooner and talks over more |
| `room.userGapMs` | `700` | The pause after one agent finishes before the next may start, and after a typed `bspeak utterance post` |
| `audio.keepAliveDb` | `-80` | A faint noise floor between speeches so wireless headsets do not power down and clip the next sentence; `null` turns it off |
| `audio.recordSessionsDir` | `null` (off) | Opt-in: records your voice. Each host run writes a WAV of the mic exactly as the turn detector heard it, and a JSONL of turn events, into this folder (relative paths are under `~/.bspeak`). Nothing is written anywhere else and nothing is uploaded. For tuning turn-taking; see [docs/session-recording.md](docs/session-recording.md) |
| `audio.enabled` | `true` | `false` runs without devices |
| `room.shutdownWhenEmptySeconds` | `10` | Once the last agent has left and nothing is left to play, the host stops after this many seconds unless someone joins. A host nobody has joined yet keeps running. `null` or `0` keeps it running until `bspeak host delete` |

The host log is `~/.bspeak/host.log`; `bspeak host get` shows audio state, devices, who is in the room, and `turnTaking`: how many turns ended, how many times you talked over an agent (`bargeIns`, and `noiseBargeIns`: how many of those were sounds too short to be speech, which only ducked the agent), two counts of probable cut-offs (you started again within 2 s of a turn ending, before any agent spoke; or an agent started within 1.5 s and you talked over it), and `floorReleases`: how many times the floor opened because Smart Turn heard you finish, because the cap was reached, or by the fixed gap. The cut-off counts are heuristics, so they say "probable".

## Layout

| Project | Role |
|---|---|
| `src/BSpeak.Domain` | Room and Speech aggregates, events, rules (addressing, control phrases, spoken text) |
| `src/BSpeak.Application` | `RoomService`: commands, policies, waits, ports, the agent brief |
| `src/BSpeak.Infrastructure.Speech` | Silero VAD, Whisper and remote STT, Kokoro and remote TTS, model downloads |
| `src/BSpeak.Infrastructure.Audio` | PortAudio capture and render, endpointer, resampling, the capture and playback pipelines |
| `src/BSpeak.Host` | The resident host: config, HTTP API, audio runtime |
| `src/BSpeak.Cli` | The `bspeak` command |
| `skills/b-speak` | The Claude Code skill |
| `tools/BSpeak.TurnEval` | Replays real conversations through the endpointer and scores cut-offs, fragments and latency ([docs/turn-taking-eval.md](docs/turn-taking-eval.md)) |

The design is in [docs/architecture.md](docs/architecture.md). To build and install from a clone (needs the .NET 10 SDK):

```sh
scripts/install-from-source.sh   # publishes to ~/.bspeak/bin and installs the Claude Code skill
dotnet test                      # domain, application and infrastructure tests
scripts/smoke.sh                 # host and CLI end to end, audio off
```

Releases: a nightly build of main goes out on the edge channel when main has changed. Stable releases come from release-please: merge its Release PR to tag `vX.Y.Z`, update [CHANGELOG.md](CHANGELOG.md) and publish. PR titles follow Conventional Commits because they become the changelog; see [CONTRIBUTING.md](CONTRIBUTING.md).

## License

b-speak is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. See [LICENSE](LICENSE).

Copyright (C) 2026 Blake Hastings.

### Third-party components

b-speak downloads models and tools at runtime rather than shipping them. Each keeps its own license:

| Component | Used for | License |
|---|---|---|
| Phonon 31M English, Gradium `ptts` and `ptts-openai-server` | Text to speech | Apache-2.0 (model); MIT or Apache-2.0 (runtime) |
| Kokoro-82M and KokoroSharp | Text to speech fallback | Apache-2.0 (model); MIT (engine) |
| espeak-ng (bundled by KokoroSharp in the publish output) | Phonemes for Kokoro | GPL-3.0 |
| Whisper and Whisper.net / whisper.cpp | Speech to text | MIT |
| Silero VAD | Voice activity detection | MIT |
| PortAudio and PortAudioSharp2 | Audio devices | MIT-style / Apache-2.0 |
| NAudio.Core | Resampling | MIT |
| ONNX Runtime | Model inference | MIT |
