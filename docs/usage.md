# Using b-speak

How to talk with agents through b-speak, watch the room, and drive it from your own scripts. To install it, see the [README](../README.md#quick-start). For every setting, see [configuration.md](configuration.md).

- [Talking to agents](#talking-to-agents)
- [Several agents: hands up](#several-agents-hands-up)
- [Watching the room](#watching-the-room)
- [The usual setup: a voice agent and a worker](#the-usual-setup-a-voice-agent-and-a-worker)
- [Rooms on other machines](#rooms-on-other-machines)
- [Driving it from a script](#driving-it-from-a-script)
- [Testing without a microphone](#testing-without-a-microphone)

## Talking to agents

Ask your agent to talk ("let's talk using b-speak"). It joins the room, says hello, and from then on hears what you say through your headset and answers out loud.

| Say | What happens |
|---|---|
| "Atlas, run the tests" | Starting with an agent's name addresses that agent. With one agent in the room you can skip the name. |
| "everyone, ..." | Addresses every agent. |
| *(talk over an agent)* | It ducks at once and stops if you keep talking. What it had queued is dropped, and it answers what you said instead. |
| "stop listening" / "start listening" | Pauses and resumes the microphone. You hear a tone each time. |
| "turn it down" / "turn it up" | The agent changes the volume. Remembered. |
| "use a different voice" | The agent picks another voice. Remembered. |

You need a **headset**, so the microphone does not hear the agents. With speakers, set `"audio": { "muteMicWhilePlaying": true }`; you then cannot interrupt by talking.

If it mishears you or answers slowly, `bspeak model patch` asks which speech to text model, backend and voice to use. See [Models and the GPU](configuration.md#models-and-the-gpu).

## Several agents: hands up

With several agents in the room they take turns on their own: they answer when addressed and wait for the floor. When that gets busy, switch to hands up.

| Say | What happens |
|---|---|
| "hands up" | Agents stop taking turns on their own. Each one raises a hand (a soft chime) and waits to be called on. |
| "Atlas, go ahead" | Calls on Atlas. |
| "next" | Calls on whoever raised a hand first. |
| "who has their hand up?" | Lists the raised hands. |
| "open floor" | Back to taking turns on their own. |

Agents keep working while their hand is up and keep what they want to say current, so you never hear a stale message. Answers to something you asked an agent skip the line.

## Watching the room

```sh
bspeak room tui          # the live room
bspeak room tui --demo   # a scripted room, no host and no audio
```

![bspeak room tui --demo](media/room-tui-demo.gif)

`room tui` shows who is in the room, who is talking, who has a hand up and what they want to say, and a running log of what was said.

| Key | Action |
|---|---|
| `Space` | Pause or resume listening |
| `+` / `-` | Volume |
| `h` | Switch between hands up and an open floor |
| `1`..`9`, `n` | Call on a raised hand, or the next one |
| `q` | Quit |

`bspeak room tui --once` prints one plain-text frame, for scripts.

## The usual setup: a voice agent and a worker

A conversation feels broken when the speaker goes quiet for half a minute while a tool runs. So the usual setup pairs a quick conversational agent, which handles the room, with a deeper one that does the work in the background. They keep each other informed through the harness (subagent messages) or through `bspeak handoff`:

```sh
bspeak handoff post "Fix the parser's string escapes." --as Atlas   # the voice agent passes work on
bspeak handoff list --status open --wait                             # the worker waits for work
bspeak handoff patch h1 --status done --note "Fixed, tests pass."    # and reports back; Atlas hears about it
```

The skill and `bspeak brief get` explain this to agents.

## Rooms on other machines

Agents in a VM, a dev container or on a second PC can join the room on the machine with your headset, over the local network. A room is local until you share it: `bspeak host post --network` starts the host shared or shares the one already running, and `bspeak host patch --network off` (or `on`) stops or restarts sharing while the host runs. The other machine's agents set `BSPEAK_ROOM` to the room's name. [remote-agents.md](remote-agents.md) walks through it, including what to ask the agent and every command it runs.

## Driving it from a script

Everything an agent does is a `bspeak` command that prints JSON, so any program with a shell can take part. A minimal loop:

```sh
bspeak participant post --name Echo
# {"name":"Echo","voice":"...","inboxAfter":12, ...}

bspeak speech post "Hi, I'm listening." --as Echo --wait

after=12
while true; do
  out=$(bspeak inbox list --as Echo --after "$after" --wait --timeout 60) || [ $? -eq 3 ] || break
  # ... read the utterances in $out, decide what to say ...
  after=$(printf '%s' "$out" | jq -r .next)
done

bspeak participant delete Echo
```

Exit codes:

| Code | Meaning |
|---|---|
| 0 | Done |
| 1 | The room refused it (a rule): the JSON says which, such as `conversation-moved-on` |
| 2 | Bad usage |
| 3 | A `--wait` timed out with nothing new: wait again |
| 4 | Not found |
| 5 | No host could be reached (or it restarted: join again; or its room stopped being shared) |

The JSON is the interface agents parse, so it is kept byte for byte stable ([cli-style.md](cli-style.md)); color and progress only ever appear for a person at a terminal. `bspeak help` lists every command, and `bspeak help <command>` explains one.

## Testing without a microphone

```sh
bspeak utterance post "Atlas, what's the status?"   # type as if you had said it
bspeak host post --no-audio --foreground            # a host in this terminal that prints speech instead of playing it
bspeak selftest --play                              # speak a sentence and transcribe it back, and say whether that used the GPU
```
