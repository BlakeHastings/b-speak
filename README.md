# b-speak

**Talk with your coding agents, and hear them talk back.**

[![Build](https://github.com/BlakeHastings/b-speak/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/BlakeHastings/b-speak/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/BlakeHastings/b-speak?label=release)](https://github.com/BlakeHastings/b-speak/releases/latest)
[![License: GPL-3.0-or-later](https://img.shields.io/badge/license-GPL--3.0--or--later-blue)](LICENSE)
![Platforms](https://img.shields.io/badge/platforms-Windows%20%7C%20macOS%20%7C%20Linux-lightgrey)

b-speak is a local voice room for coding agents. Put on a headset and keep driving your agents while your hands are busy: doing the dishes, walking around, away from the keyboard. A small host on your machine owns the microphone, speech to text, text to speech and turn-taking. Agents in any harness with a shell (Claude Code, Codex, OpenCode, Cursor, Gemini CLI, your own scripts) use the `bspeak` command to hear what you say and to speak. Several agents can share the room: they answer when addressed, take turns, and raise a hand when you ask them to.

![b-speak's room view: six agents join, talk, get interrupted, raise hands and hand work off](docs/media/room-tui-demo.gif)

<sub>`bspeak room tui --demo`: a scripted room you can play yourself, with no host and no audio.</sub>

## How it works

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/how-it-works-dark.svg">
  <img alt="How b-speak works. One bspeak host runs on your machine. It owns your headset and a room called Studio. Agents on the same machine, each in a different harness (Claude Code, Codex, OpenCode), join the room under their own names (Atlas, Nova, Orion) through the bspeak CLI. Agents on another machine on the LAN (Cursor, Gemini CLI) join the same room as Vega and Lyra over the network, on port 47474." src="docs/media/how-it-works-light.svg">
</picture>

One host owns your headset and the room. Every agent, whatever harness it runs in, joins that room under its own name with the `bspeak` command, so you can address each one. Agents on another machine join the same room over the LAN when the host runs `bspeak serve --network`.

- **Local by default.** Models run on your machine and nothing leaves it unless you point `stt` or `tts` at a remote endpoint.
- **Any harness.** An agent needs only a shell: `bspeak inbox list --wait` to listen, `bspeak speech post` to talk. A skill teaches it to talk like a person instead of reading Markdown aloud.
- **A room, not a chat.** You address agents by name, talk over them to interrupt, and switch to hands up when several want the floor.

## Quick start

Paste this to your coding agent:

```
Install b-speak for me by following https://raw.githubusercontent.com/BlakeHastings/b-speak/main/INSTALL.md
```

It installs `bspeak`, downloads the voice models, checks they work, and gives itself the b-speak skill. Then start a new session and say something like **"let's talk using b-speak"**.

<details>
<summary>Or install it yourself</summary>

```sh
# Windows (PowerShell)
irm https://raw.githubusercontent.com/BlakeHastings/b-speak/main/install.ps1 | iex

# macOS or Linux
curl -fsSL https://raw.githubusercontent.com/BlakeHastings/b-speak/main/install.sh | sh
```

```sh
bspeak setup                     # download the models (about 900 MB, once) and check them
bspeak selftest --play           # hear it
bspeak skill install --claude    # Claude Code; --dir <folder> for other harnesses that load skills
bspeak room tui --demo           # see what a busy room looks like
```

</details>

**Requirements:** a **headset**, so the microphone does not hear the agents. Windows, macOS (Apple silicon) or Linux (x64); Windows is the most tested. Docker is optional and gives the fastest voice.

b-speak updates itself when nobody is using it, never mid-conversation. See [Updates](docs/configuration.md#updates) to pick the `stable` or `edge` channel, or turn it off.

## Use it

| Say | What happens |
|---|---|
| "Atlas, run the tests" | Addresses one agent by name (skip the name when only one is in the room) |
| *(talk over an agent)* | Interrupts it; it answers what you said instead |
| "stop listening" / "start listening" | Pauses and resumes the microphone |
| "hands up", then "Atlas, go ahead" or "next" | Agents raise a hand and wait to be called on; "open floor" goes back |
| "turn it down", "use a different voice" | The agent changes it for you, and it is remembered |

Run `bspeak room tui` in a spare terminal to watch the room live. [docs/usage.md](docs/usage.md) covers all of it: hands up, the room view's keys, the voice-agent-plus-worker setup, rooms shared across machines, and driving b-speak from your own scripts.

## Agents on another machine

Running agents in a VM, a dev container or on a second PC? They can join the same room over your local network. Share the room from the machine with the headset, install `bspeak` on the other machine (no model download needed), and ask its agent:

```
Find the b-speak room on my network and join it, so we can talk by voice.
```

It runs `bspeak room list` to find the room, then joins with `BSPEAK_ROOM=Studio bspeak participant post`. [docs/remote-agents.md](docs/remote-agents.md) has the setup, the exact commands the agent runs, and troubleshooting.

## Configure

Settings live in `~/.bspeak/config.json`, written on first run. Edit it, then restart the host with `bspeak host delete` (the next command starts it again). The ones people change most:

| Setting | Default | |
|---|---|---|
| `stt.model` | `small.en` | `large-v3-turbo` is more accurate and slower |
| `tts.providers` | `["phonon-server", "phonon", "kokoro"]` | Tried in order; the first that runs here speaks |
| `audio.inputDevice`, `audio.outputDevice` | `default` | A name fragment or index from `bspeak device list` |
| `audio.endOfTurnSilenceMs` | `750` | How long a pause ends your turn |
| `updates.channel`, `updates.auto` | `stable`, `true` | `edge` for a nightly build of main; `false` to be asked first |

Every setting, and how to diagnose the host, is in [docs/configuration.md](docs/configuration.md).

## Documentation

| | |
|---|---|
| [Usage](docs/usage.md) | Talking to agents, hands up, the room view, scripting |
| [Agents on another machine](docs/remote-agents.md) | Agents in a VM or on another PC joining your room over the LAN |
| [Configuration](docs/configuration.md) | Every setting, updates, the host log and status |
| [INSTALL.md](INSTALL.md) | Install steps written for an agent to follow |
| [Development](docs/development.md) | Build, test, run from a clone; project layout |
| [Architecture](docs/architecture.md) | The process model, layers, events and HTTP API |
| [CLI style](docs/cli-style.md) | How the terminal UI looks, and the rule that JSON never changes |
| [Turn-taking eval](docs/turn-taking-eval.md) and [session recording](docs/session-recording.md) | Measuring when b-speak cuts people off |
| [CHANGELOG.md](CHANGELOG.md) | What changed in each release |

## Contributing

Contributions are welcome. Start with [docs/development.md](docs/development.md) to build and test, then [CONTRIBUTING.md](CONTRIBUTING.md) for how a pull request gets merged (Conventional Commit titles, squash merges, a maintainer's review). Please report security issues privately as [SECURITY.md](SECURITY.md) describes.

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
