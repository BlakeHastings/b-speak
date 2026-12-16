# CLI style guide

How b-speak looks in a terminal. Read this before changing anything a person sees: the help, the welcome, `room tui`, or progress. The code is in `src/BSpeak.Cli/Ui/` (`Theme.cs` owns every color and glyph) and `src/BSpeak.Cli/Tui/`.

## The one rule that comes first

**Machine output never changes.** Every command that prints JSON prints exactly the same JSON, with no color, spinner, banner or extra line, whatever the terminal. `bspeak brief get` is plain text for agents and is just as fixed. The skill, `scripts/smoke.sh` and agents in the wild parse these. `MachineOutputTests` compares them byte for byte with a recording made before the theme.

Styling is for four places only: the help, the welcome (bare `bspeak`), `room tui`, and progress while a person waits. Progress goes to stderr, never stdout.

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
- Help is grouped by who runs a command: "Commands you run" and "Commands your agents run". Agent commands are listed by name only; agents learn them from the skill and `bspeak brief get`. Every command has its own page (`bspeak help <command>` or `bspeak <command> --help`) with its options and an example.
- `room tui` fits any size: header items drop when narrow, the text column goes before names do, the key labels shorten, transcript lines wrap under their text, and a wrapped entry is shown whole or not at all. It redraws in place inside a synchronized update, without clearing first, so it does not flicker.

## Writing

Plain, short, concrete. No em dashes or spaced en dashes; restructure the sentence instead.

## Previews

`dotnet run --project tools/BSpeak.Previews -- docs/cli-previews` redraws the SVG previews in `docs/cli-previews/` (help, welcome, room view frames, progress; dark and light). They are drawn from the same escape codes a terminal gets. Rerun it after a visual change and commit the result, so the change can be reviewed as pictures. `bspeak room tui --demo` shows the room view live with no host and no audio; `--demo --once --at <seconds>` prints one plain frame of it.
