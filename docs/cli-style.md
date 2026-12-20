# CLI style guide

How b-speak looks in a terminal. Read this before changing anything a person sees: the help, the welcome, `room tui`, a command screen, or progress. The code is in `src/BSpeak.Cli/Ui/` (`Theme.cs` owns every color and glyph) and `src/BSpeak.Cli/Tui/`.

## The one rule that comes first

**Machine output never changes.** Every command that prints JSON prints exactly the same JSON, with no color, spinner, banner or extra line, whatever the terminal. `bspeak brief get` is plain text for agents and is just as fixed. The skill, `scripts/smoke.sh` and agents in the wild parse these. `MachineOutputTests` compares them byte for byte with a recording. JSON may gain a field, on purpose and with the recording updated; nothing in it is renamed, removed or given another meaning.

Styling is for these places only: the help, the welcome (bare `bspeak`), `room tui`, `update` and `update check`, `setup` and `selftest`, the screens of the commands a person runs (below), and progress while a person waits. Progress goes to stderr, never stdout.

`update`, `update check`, `setup`, `selftest` and the command screens show only when a person is watching (both streams are terminals) and `--json` is not given. Otherwise they print the JSON they always did, byte for byte. Agent commands (`brief`, `participant`, `utterance`, `inbox`, `handoff`, `speech`, `event`) print JSON even at a terminal.

## Command screens

The commands help lists under "Commands you run" show a screen instead of JSON at a terminal: `host post`, `get`, `patch` and `delete`, `room list`, `version`, `config get`, `device list`, `model list`, `model get`, `model patch`, `voice list`, `volume`, `listening`, `turns` and `skill install`, and their errors. (`setup`, `selftest`, `update` and `room tui` have screens of their own.) They are built from the pieces in `Ui/Layout.cs`, so they look like one product:

- **A headline**: a glyph and a bold sentence. ✓ done, ✗ failed (the message from the JSON, not the JSON), ! attention, ● running or on, ○ not running or off.
- **A card**: labelled rows under the headline, labels gray and padded so the values line up. Text values wrap under themselves; a path stays whole so it can be copied.
- **A table**: a gray header row and columns two spaces apart. When it is too wide, the name column gives up space and its cells end in an ellipsis.
- **A hint**: gray text under the screen saying what to do next, with commands in teal. A command is never split across lines.
- **One-line states** for `volume`, `listening` and `turns`: the state as a sentence, with a ✓ when the command changed it.

What each screen says:

| Command | Shows |
|---|---|
| `host get`, `host post` | Running since when, the build and pid, audio (on, off, starting, or failed with the error), microphone and speakers, what it hears with and whether that is on the GPU, who is in the room in their agent colors, whether it is shared: the name, port, addresses, how another machine joins, and the NO AUTHENTICATION warning in amber. With no host running, `host get` says so and starts nothing. |
| `host patch`, `host delete` | Shared or no longer shared; stopped, or nothing to stop. |
| `room list` | A table of rooms (name, address:port, version, how many agents), or "No rooms found" with what to check: sharing, the firewall, `--discovery-port`, `--timeout`. |
| `version` | Version, channel, install method, platform, folder, and whether a downloaded update is waiting. |
| `config get` | Where the file is and only the settings that differ from the defaults. A setting whose name holds key, token or secret is shown as "(set, not shown)". `--json` gives every setting. |
| `device list` | Microphones and speakers, ● on the one b-speak uses, the system default noted. A setting that matches no device is called out in amber. |
| `model list` | Each model, here with its size or missing, how to get what is missing, and where speech to text runs. |
| `model get` | Three lists (speech to text model, where it runs, voice engines): ● on what is in use, what each one means in a few plain words, and "in use", "ready", "download 141 MB" or "needs Docker". |
| `model patch` | What changed, from what, and what is left to do: a download, a host restart. With no options at a terminal it asks first (see The questions). |
| `voice list` | Each voice, the agent using it, and the one the next agent gets. |
| `skill install` | Where it went, how it stays up to date, and what to do next. |

`dotnet run --project tools/BSpeak.Previews` draws each of these, with their empty and error cases.

**On the CPU, and nobody chose it**: an amber "! Speech to text is on the CPU", the reason, what to run, and how to stop the warning (`ModelScreen.Warning`). `setup`, `selftest`, `model list` and `model get` show it whole, `host get` under "Hears with", `room tui` as one line under its header. Choosing the CPU, or having no GPU build for the platform, is a plain "on the CPU" with no warning.

## The questions

`model patch` with no options asks at most three: the speech to text model, where it runs, and which voice engine goes first. Each is a bold title, one gray line, the choices numbered with the current one in bold, and `Pick 1-6, or press Enter for small.en:`. Enter keeps what is set, so Enter alone is always a fine way through. A name works as well as a number; anything else asks again.

Nothing ever prompts unless a person can answer: the input and both outputs are terminals, without `--json` or `--yes`, and no agent harness or CI runner is driving (`Picker.CanAsk` lists the variables it looks for). Every answer can also be given as an option.

## When there is color, and when there is not

`Caps.Detect` decides once per stream:

| Situation | Result |
|---|---|
| stdout is not a terminal (piped, captured by an agent, a file) | Plain text. No escape codes, no animation, no mark. |
| `NO_COLOR` set to anything | No color codes. A live view still moves the cursor, since it cannot work without it. |
| `TERM=dumb` | Plain text, no animation. |
| Windows console where VT processing cannot be turned on | No color. |
| Windows Terminal, VS Code, iTerm, `COLORTERM=truecolor` | 24-bit color. |
| `TERM=*256color` | 256 colors (nearest cube color). |
| Anything else with color | 16 colors (each style names its fallback). |

Glyphs are Unicode on Windows Terminal, VS Code, ConEmu, mintty and on Unix with a UTF-8 locale. The classic Windows console and the Linux text console get ASCII. `BSPEAK_ASCII=1` forces ASCII.

Progress shows only when both stdout and stderr are terminals, so a person is watching and nothing can end up in captured output.

`BSPEAK_TERMINAL=1` treats both streams as a terminal even when they are captured. It exists for tests and recordings (the update previews are captured with it); nothing else sets it.

## Palette

Every color sits at the same perceived lightness (OKLCH L 0.60), the middle of the scale, so each one reads on a dark and on a light background: 4.6 to 5.3:1 against black, 3.7 to 4.3:1 against white. No agent's name is louder than another's: equal lightness, different hue. There is no violet in it.

| Name | Hex | 16-color | Used for |
|---|---|---|---|
| Signal teal | `#059488` | cyan | The brand, the mark, **you**, commands and keys, the speaking pulse |
| Sky | `#0c8bbb` | cyan | The far end of the mark's gradient |
| Gray | `#7a828c` | bright black | Muted text: hints, times, room notes, placeholders |
| Green | `#2e9848` | green | Done (✓), listening again |
| Amber | `#b17000` | yellow | Attention: hands up, waiting, cut off |
| Red | `#ca564d` | red | Failed (✗), not listening |

Agents get a name color when they join and keep it while they are in the room (and in the transcript after they leave). Each new agent takes the first color nobody present is using, in this order, chosen so neighbors are far apart in hue:

| Order | Hex | 16-color |
|---|---|---|
| 1 blue | `#4c7dd9` | blue |
| 2 gold | `#9e7b0b` | yellow |
| 3 orchid | `#a55fb9` | magenta |
| 4 lime | `#669014` | green |
| 5 coral | `#c95a37` | red |
| 6 sky | `#0c8bbb` | bright blue |
| 7 rose | `#c25485` | bright magenta |

Teal is kept for you, so seven agents plus you all look different. An eighth agent reuses blue.

Color is never the only signal. Every state has a word or a glyph too: "talking", "hand up", "✓", "(cut off)".

## Glyphs

| Meaning | Unicode | ASCII |
|---|---|---|
| Done | ✓ | + |
| Failed | ✗ | x |
| Warning | ! | ! |
| Talking now | ▶ | > |
| Up next | » | >> |
| Waiting to speak | … | ~ |
| Hand up (with its place) | ↑1 | ^1 |
| Listening / not | ● / ○ | * / o |
| You addressed someone | you → Atlas | you -> Atlas |
| Separator | · | - |
| List item | • | - |
| Levels (meters, bars, the mark) | ▁▂▃▄▅▆▇█ | . . : : \| \| \| # |

Only single-width characters. No emoji: their width differs between terminals and breaks alignment.

## The mark

The mark is the waveform of someone saying "b-speak", two rows tall: a short burst for "b", a breath for the hyphen, a long rise and fall for "speak". It is drawn from a fresh seed each run, so it is never quite the same twice, and colored teal to sky from left to right. It appears only on the welcome (bare `bspeak`) and the top of `bspeak help`, and only on a terminal. Nowhere else.

## Motion

- The speaking pulse is a small level meter (`Mark.Meter`). It moves for whoever is talking in `room tui`, next to "b-speak" in its header while anyone talks, and as the spinner in progress.
- Animation only on a live terminal, about seven frames a second.
- Animation is driven by the local clock, never by asking the host more often. `room tui` polls the host exactly as it did before the theme; the frames in between are drawn locally.
- Anything animated takes its frame from a clock and a seed, so tests and previews can pin both.

## Layout

- Help and the welcome fit in 80 columns, and wrap to fit when the terminal is narrower. Usage lines wrap at whole options (`[--as <name>]` stays together) with a six-space hanging indent.
- Two-space indent under a heading. Headings are bold. Commands are teal and bold, options teal, placeholders gray.
- One sentence per description. Plain words.
- A command someone may copy stays on one line where it can.
- A progress line that does not fit the terminal shortens its bar first, then drops the speed, then is cut with an ellipsis.
- Help is grouped by who runs a command: "Commands you run" and "Commands your agents run". Agent commands are listed by name only; agents learn them from the skill and `bspeak brief get`. Every command has its own page (`bspeak help <command>` or `bspeak <command> --help`) with its options and an example.
- `room tui` fits any size: header items drop when narrow, the text column goes before names do, the key labels shorten, transcript lines wrap under their text, and a wrapped entry is shown whole or not at all. It redraws in place inside a synchronized update, without clearing first, so it does not flicker.

## The update

`bspeak update` at a terminal, top to bottom:

1. A header: `Updating b-speak`, the old version (gray) `→` the new one (teal, bold), and the channel on the next line. An edge or nightly build says it is a preview build.
2. What changed: up to five entries under the changelog's own headings (Features, Bug Fixes, ...), then "and N more" and the link. Without notes, just the link.
3. With agents in the room, and no `--yes`: who is there, in their agent colors, and `Update now? [y/N]`. Anything but y is no. An agent who joins during the download is asked about before the host stops.
4. One tick per step, labels padded so the notes line up: downloaded (with the waveform bar, sizes and speed while it runs), checksum verified, unpacked, stopped the host (and who was in the room), installed, skill refreshed, cleaned up old files.
5. The ending: a bold sentence with a tick, and what happens next in plain words. A failure says what failed in one sentence, the error in gray, whether b-speak is unchanged (read from the install, not assumed), and what to try next.

`bspeak update check` shows the header, what changed and how to install it, or "up to date" with the channel and the note when there is one. A source install gets an explanation of how to update it and how to switch to a release install, not an error. The welcome shows one line after b-speak changes version (`welcome.json` in the profile remembers the last one it showed). `bspeak update --demo` plays a scripted update of about twelve seconds against a fake release, touching nothing; `--demo --fail` fails its checksum.

## The setup

`bspeak setup` at a terminal, top to bottom:

1. A header: `Setting up b-speak`, and one muted line on what it does (downloads the models once, then checks b-speak can speak and hear). With `--play`, a line saying the sentence will play through the speakers. It asks nothing: it uses what config.json says, or the defaults.
2. One line per model, with a plain name ("Voice activity", "Speech to text: Whisper small.en", "GPU backend: Whisper Vulkan 1.9.1", "Voice: Phonon 31M English"), names padded so the sizes line up: a tick and "already here", or, while it downloads, the waveform bar with sizes and speed, then a tick and "downloaded in 4.1s", or a cross and "did not download". A model made of several files is one line. Paths and sources are left to `--json` and `model list`. The GPU backend is optional: if it does not download, its line gets a cross, a warning says why, and setup goes on. Then the total: "7 models, 913 MB, all here".
3. The self-test, one tick per step: loaded the speech engines, spoke a test sentence, heard it back (played it, with `--play`).
4. A short result: what it said, what it heard and whether they match, the voice and its engine, where Whisper ran ("Whisper on the GPU (NVIDIA GeForce RTX 4070, Vulkan)"), and two timings: time to first sound and time to transcribe a sentence. On the CPU when nobody chose it, the warning follows.
5. The ending: "b-speak is ready.", after `setup` one line on what it uses and that `bspeak model patch` changes it ("Using Whisper small.en (GPU) and Phonon."), and the next steps (`bspeak host post`, `bspeak room tui`, and the skill for agents), or a failure in one sentence, the error in gray, and what to try next.

`bspeak selftest` at a terminal shows a `Checking b-speak` header, then steps 3 to 5. Exit codes are the JSON commands' own: 0 when b-speak is ready, 1 otherwise. `bspeak setup --demo` plays a scripted setup of about fifteen seconds with fake downloads, touching nothing; `--demo --fail` fails a download.

## Writing

Plain, short, concrete. No em dashes or spaced en dashes; restructure the sentence instead.

## Previews

`dotnet run --project tools/BSpeak.Previews -- docs/cli-previews` redraws the SVG previews in `docs/cli-previews/` (help, welcome, room view frames, progress, the update and setup screens, the command screens; dark and light). `-- docs/cli-previews --capture <file> <name>` draws the final screen of a run captured with `BSPEAK_TERMINAL=1`. They are drawn from the same escape codes a terminal gets. Rerun it after a visual change and commit the result, so the change can be reviewed as pictures. `bspeak room tui --demo` shows the room view live with no host and no audio; `--demo --once --at <seconds>` prints one plain frame of it.
