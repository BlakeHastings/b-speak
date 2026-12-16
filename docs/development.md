# Development

Everything you need to build, test and change b-speak from a clone. How changes get merged and released is in [CONTRIBUTING.md](../CONTRIBUTING.md); how the pieces fit together is in [architecture.md](architecture.md).

- [Prerequisites](#prerequisites)
- [Build and test](#build-and-test)
- [Run your build](#run-your-build)
- [Project layout](#project-layout)
- [Working on the terminal UI](#working-on-the-terminal-ui)
- [Working on turn-taking](#working-on-turn-taking)

## Prerequisites

- The [.NET 10 SDK](https://dotnet.microsoft.com/download).
- Bash for the scripts (Git Bash works on Windows).
- Optional: a headset, for trying the real audio path. Everything else runs with audio off.
- Optional: Docker, for the fastest voice and for recording the demo GIF.

## Build and test

```sh
git clone https://github.com/BlakeHastings/b-speak.git
cd b-speak
dotnet build
dotnet test                      # domain, application, infrastructure and CLI tests
```

Then the end-to-end smoke test: a real host and the CLI, audio off, in a throwaway profile, so it never touches your `~/.bspeak`:

```sh
dotnet build src/BSpeak.Cli
scripts/smoke.sh                 # on Linux/macOS: scripts/smoke.sh src/BSpeak.Cli/bin/Debug/net10.0/bspeak
```

CI runs both on every pull request.

## Run your build

Without installing, run the CLI from the build output:

```sh
dotnet run --project src/BSpeak.Cli -- room tui --demo   # no host, no audio
dotnet run --project src/BSpeak.Cli -- serve --no-audio  # a host that prints speech instead of playing it
```

To use your build for real, install it over your current `bspeak`:

```sh
scripts/install-from-source.sh   # publishes to ~/.bspeak/bin and installs the Claude Code skill
```

A copy built from source never updates itself. Set `BSPEAK_HOME` to keep a development profile apart from your everyday one.

## Project layout

The design is layered: the domain knows nothing about audio, models or the CLI. [architecture.md](architecture.md) has the full picture.

| Project | Role |
|---|---|
| `src/BSpeak.Domain` | Room and Speech aggregates, events, rules (addressing, control phrases, spoken text) |
| `src/BSpeak.Application` | `RoomService`: commands, policies, waits, ports, the agent brief |
| `src/BSpeak.Infrastructure.Speech` | Silero VAD, Whisper and remote STT, Kokoro, Phonon and remote TTS, model downloads |
| `src/BSpeak.Infrastructure.Audio` | PortAudio capture and render, endpointer, resampling, the capture and playback pipelines |
| `src/BSpeak.Host` | The resident host: config, HTTP API, audio runtime, updates |
| `src/BSpeak.Cli` | The `bspeak` command, the help, and `room tui` |
| `skills/b-speak` | The agent skill, installed by `bspeak skill install` |
| `tools/BSpeak.Previews` | Renders the CLI's screens to SVG in `docs/cli-previews` |
| `tools/BSpeak.TurnEval` | Replays real conversations through the endpointer and scores cut-offs, fragments and latency |
| `tests/*` | One test project per layer, plus the CLI and TurnEval |
| `scripts/` | Smoke test, install from source, the PR title check, release publishing, the demo recording |

## Working on the terminal UI

Read [cli-style.md](cli-style.md) first. The one rule: **JSON output and `bspeak brief get` never change**; `MachineOutputTests` compares them byte for byte. Color, glyphs and animation are only for a person at a terminal.

To see your change without a terminal, render the previews and open the SVGs in `docs/cli-previews`:

```sh
dotnet run --project tools/BSpeak.Previews -- docs/cli-previews
```

The README's demo GIF is recorded from `bspeak room tui --demo` with [VHS](https://github.com/charmbracelet/vhs). Rerecord it after a visible change to the room view (needs Docker):

```sh
scripts/record-demo.sh           # writes docs/media/room-tui-demo.gif from docs/media/room-tui-demo.tape
```

The README's "how it works" diagram is `docs/media/how-it-works.excalidraw`. Open it at [excalidraw.com](https://excalidraw.com) (menu, Open), edit it, and export it as SVG over `how-it-works-light.svg`, and again with dark mode on over `how-it-works-dark.svg`. Keep "Embed scene" off and the background on.

## Working on turn-taking

Changes to when a turn ends, or when an agent may speak, are measured, not judged by ear. [turn-taking-eval.md](turn-taking-eval.md) replays real conversations through the endpointer and scores cut-offs, fragments and latency against a baseline. [session-recording.md](session-recording.md) records your own sessions (opt-in, local only) to replay the same way.
