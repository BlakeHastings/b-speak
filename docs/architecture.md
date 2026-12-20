# Architecture

Status: v1 is built: domain, application core, host, CLI, local and remote speech engines, and headset audio. Install it as the [README](../README.md#quick-start) says, or from a clone as [development.md](development.md) says. The visual version of this document is `docs/model.html`.

## What b-speak is

A deterministic voice tool that lets you talk with coding agents and hear them talk back, so you can keep driving them while your hands and eyes are busy. The tool owns everything about audio: the microphone, voice detection, speech to text, text to speech, playback, and turn-taking. Agents only wait for "the user said X" and call "say Y". A short skill teaches agents how to speak like people instead of reading Markdown aloud.

Several agents can share one machine at once. They behave like a room full of people: each hears what you say, answers when it is addressed, and waits its turn to speak.

## Principles

1. **Deterministic first.** Every rule code can check lives in the tool: turn order, addressing, the listening toggle, and the ban on Markdown in speech. The skill covers judgment calls only, and stays short.
2. **Bring your own harness.** Agents use the CLI from any harness with a shell. An MCP server comes later as a second adapter over the same application layer.
3. **Layers are separate.** The domain knows nothing about audio devices, models, the CLI or MCP.
4. **Local by default, remote by choice.** Local models work out of the box with no endpoint to set up. Any OpenAI-compatible endpoint can replace them through config.

## Process model

Audio is real-time: the mic must stay open, voice detection must run continuously, and models must stay loaded. A CLI command that exits cannot do that, so b-speak runs a **resident host** per machine.

```
   Adapters         bspeak CLI (agents, scripts)        MCP server (later)
                              \                          /
                               v   HTTP (/api): localhost, and the LAN while the room is shared
   Host             bspeak host post: one process per machine
                    Application: command handlers, policies, queries
                    Domain: Room, Speech
                    Infrastructure: audio I/O, VAD, STT, TTS, model store
```

- `bspeak host post` starts the host in the background and prints its status; `--foreground` runs it live in the terminal instead (`bspeak serve` is the old name for that, and still works). Any other command starts it automatically if it is not running, so agents never manage it. `host post` on a running host starts nothing: it prints the status, and with `--network` shares the room. `--no-audio` and `--port` apply only when a host starts, so a running host that cannot honor them refuses with exit 1 (`host-already-running`) rather than ignoring them.
- The host stops on `bspeak host delete`, or by itself once the room empties: when the last participant leaves (or is removed for being idle), and nothing is playing or waiting to play, it waits `room.shutdownWhenEmptySeconds` (10 by default) and stops unless someone joins in the meantime. A host nobody has joined yet never stops this way, since the CLI starts it before the first agent joins and models take a while to load. `RoomService` decides this on its clock tick (`ShouldShutDown`), so the fake clock tests it; the host only watches the flag, logs `[host] room is empty; stopping`, and stops through the same path as `host delete`, which clears host.json. The phonon-server Docker container is left running as usual. `null` or `0` turns it off.
- The host always listens on localhost and writes that port to the profile folder (host.json). The CLI is a thin client over the host's HTTP API, the same split b-learn uses between its CLI and web server.
- A room is local until you share it. While it is shared, the host also takes agents from other machines on the network. See [Network mode](#network-mode).
- The future MCP server is another client of the same API (or an in-process adapter). Nothing in the domain or application layer changes to add it.

## Network mode

The human, the microphone and the speakers are on one machine; coding agents may run on others. Sharing the room lets those agents join it over the local network. **There is no authentication yet**: anyone who can reach the port can join, read everything that is said and speak through the speakers. A room is local until you share it, so a plain install stays localhost only.

**Sharing a room (the host machine).** Sharing can start and stop while the host runs, whichever way the host was started:

- `bspeak host post --network [--port <n>]` starts the host shared, or shares the one already running;
- `bspeak host patch --network on [--port <n>]` shares a running room, and `bspeak host patch --network off` stops sharing it (`PATCH /api/host` with `{"network": true|false, "port": n}`; both print the host's status, as `host get` does);
- `"host": { "network": true }` in config.json shares every host the CLI starts.

`host get` shows the live state in its `network` object: `enabled`, the room's `name`, the `port` (0 while not shared) and the LAN `addresses`. `room tui` reads the same status on every refresh, so it shows "shared as" within a second of a change. While the room is shared, the host:

- listens on every interface (`http://*:<port>`: IPv6 any in dual mode, so IPv4 clients arrive as mapped addresses, or IPv4 any where IPv6 is off) at a **fixed port, 47474**, because remote clients need a port they can know. `--port` (on `host post` or `host patch`) or `port` in config.json overrides it;
- logs a warning that there is no authentication, and the room's name, port and LAN addresses;
- answers discovery queries on UDP 47474 (`host.discoveryPort` overrides it; see Discovery below);
- keeps its localhost listener and host.json as they were, so this machine's commands never notice sharing start or stop.

The room has a name: `room.name`, or the machine name. The empty-room shutdown (`room.shutdownWhenEmptySeconds`, 10 s), the automatic update when the host stops, and `host.discoveryPort` behave the same however sharing was turned on. An operator running the host as a server for remote agents may want `0`, so it keeps running between sessions.

**How sharing works.** The host always runs one HTTP server on 127.0.0.1, which this machine's commands reach through host.json: on a free port, or on `--port` or `port` for a host started local. Sharing starts a second, in-process HTTP server bound to `*:<port>` that maps the same API onto the same `RoomService`, event log and audio runtime (`NetworkSharing` in the host). It exists only while the room is shared, so a host that is never shared never opens a port beyond loopback and never brings up a firewall prompt. Each server sees its callers' real addresses, which the loopback-only checks below depend on. The alternative, forwarding the network port to the localhost server through a byte-level proxy, would make every remote request arrive from 127.0.0.1 and pass those checks. The two servers cannot share a port: a host started local on an explicit port cannot be shared on that same port while it runs (`network-port-taken`, exit 1), so share it on another port or restart it with `host post --network --port <n>`. A host started shared gives its port to the network server and takes a free one for localhost.

**Stopping sharing.** `host patch --network off`, or the host stopping, ends every request waiting on the network server at once with `503` and the code `network-off`, which the CLI reports as exit 5, like any room it cannot reach. New requests get the same answer until the server has closed; then discovery stops answering and the port closes. Agents on other machines are not removed from the room: they stay until they leave (`participant delete`) or go `room.idleTimeoutMinutes` (30) without calling in, like any agent who goes quiet, and while they remain the room is not empty, so the empty-room shutdown waits for them too. If the room is shared again before then, they carry on where they were.

**Windows Firewall.** The first time the host listens on a non-loopback address, Windows may ask whether to allow `bspeak.exe` (or `dotnet.exe` for a source build run through dotnet). Allow it on **private** networks. If the prompt was dismissed or answered "cancel", remote agents get exit 5 with "connection refused" or a timeout. b-speak never changes firewall rules itself; the operator can add them once, from an elevated PowerShell:

```powershell
New-NetFirewallRule -DisplayName "b-speak room (TCP)" -Direction Inbound -Protocol TCP -LocalPort 47474 -Action Allow -Profile Private
New-NetFirewallRule -DisplayName "b-speak discovery (UDP)" -Direction Inbound -Protocol UDP -LocalPort 47474 -Action Allow -Profile Private
```

On Linux and macOS, open the same ports in whatever firewall is in use (ufw, firewalld, the macOS application firewall).

**Joining from another machine.** `BSPEAK_ROOM` (the one agents use), the global `--room` flag, or `"client": { "room": "..." }` in config.json; the flag wins over the variable, which wins over config. `local` or an empty value means this machine's own host, so `--room local` overrides the other two. With a remote room set, every command goes there and the CLI **never starts a local host**, never reads or writes host.json, and an unreachable room is exit 5 with a message naming everything it tried. The value can be:

| Value | Resolved as |
|---|---|
| `host:port`, `[v6]:port`, optionally after `http://` | That host (looked up if it is a name) at that port, every address tried. Nothing else |
| An IP address | That address at 47474; if nothing answers, a discovery query for a room answering from that address on another port |
| A name | A discovery query for a room with that name (case does not matter) wins. Otherwise the name is looked up as a machine or DNS name and tried at 47474. The lookup runs alongside the query (up to 0.8 s), so a slow lookup costs nothing when discovery answers |

Every address a name resolves to (IPv4 and IPv6, including scoped link-local) is probed at once through `/api/health` and the first that answers is used, so a machine name that resolves to an unreachable IPv6 address first still connects. Discovery is a convenience: explicit machine names and `host:port` work where broadcast is blocked.

**Discovery.** `bspeak room list` broadcasts one UDP datagram to port 47474 on every IPv4 interface's subnet broadcast address and on 255.255.255.255, and lists the answers for 2 s (`--timeout`): name, address (where the answer came from), port, version and participant count, plus `otherAddresses` when one host answered on several adapters. Both messages are small JSON objects, `{"bspeak":"discover","v":1}` and `{"bspeak":"room","v":1,"id":...,"name":...,"port":...,"version":...,"participants":...}`; `Discovery` encodes and decodes them and ignores anything malformed or unknown. A host answers only while its room is shared. If UDP 47474 is taken (a second shared host on the same machine), that host logs it and skips discovery; it never takes the port from the host that holds it. mDNS was the alternative; it needs a package or a hand-written DNS message codec for what one broadcast does here, so it can come later if networks that drop broadcast but pass multicast turn out to matter.

**A second discovery port.** `host.discoveryPort` in config.json moves a host's discovery answers to another UDP port, and `client.discoveryPort` (or `room list --discovery-port <n>`) moves a client's queries. Both default to 47474 and must match: a client broadcasts to one port only, so a host on another port is invisible to clients left at the default, and finding it by room name falls back to a machine name lookup. Leave both alone for real use between machines. The setting exists for a second shared host on one machine, which is what `scripts/smoke.sh` runs: its throwaway host and client use a free port, so the smoke test passes beside an operator's own shared room.

**What stays local.** These run on the machine you type them on, whatever room is set: `host post` (and `serve`), `model`, `update` (it updates and stops this machine's host), `skill install`, `setup`, `selftest`, `version`, `device list` and `config get` (this machine's devices and config file), and `room list` (discovery from here). Everything else, including `room tui`, `host get` and `host patch`, goes to the target room.

**Loopback-only endpoints.** `DELETE /api/host` and `PATCH /api/host`: with no authentication, only the host's own machine may stop it, share it or stop sharing it. The check is the connection's remote address, so a client on the same machine that targets the LAN address is refused too; `host delete` then exits 1 with `host-stop-local-only`, and `host patch` with `host-network-local-only`. Joining, speaking, waiting, reading, volume, voices, listening and turns all work remotely, because they are what a remote agent is there to do or what the user may ask any agent to change. The rest of the API (devices, models, events, host status) is read-only and says nothing the transcript does not already expose.

**Long polls over Wi-Fi.** Waits hold a request for up to 50 s and the CLI's HTTP timeout is 65 s, so a slow network has 15 s of margin; nothing assumes loopback latency. A lost connection is exit 5 naming the room's address.

## Layers and projects

| Project | Contents | Depends on |
|---|---|---|
| `BSpeak.Domain` | Aggregates, value objects, domain events, invariants | nothing |
| `BSpeak.Application` | `RoomService` (commands, policies, queries, waits), ports (playback, clock, event log), the in-memory event log | Domain |
| `BSpeak.Infrastructure.Audio` | PortAudio capture and playback, Silero VAD, resampling | Application |
| `BSpeak.Infrastructure.Speech` | Whisper and Kokoro (local), OpenAI-compatible STT and TTS (remote), model download | Application |
| `BSpeak.Host` | HTTP API and host lifetime | Application (+ Infrastructure for wiring) |
| `BSpeak.Cli` | The `bspeak` command, which also runs the host | Host |
| `skills/b-speak` | The agent skill (prose) | n/a |
| `tests/` | Domain tests (no audio) and integration tests (recorded WAV fixtures, fake devices) | |

Target framework: .NET 10.

## The audio pipeline is not the domain

Capture, voice detection and transcription form a streaming pipeline. Forcing it into commands and aggregates would be over-modeling. It sits behind ports in the application layer and emits four things into the domain: "the user started speaking", "that was speech, not a noise" (the sound lasted `audio.minSpeechMs`), "the user finished an utterance, here is the text" (all numbered, so they pair exactly; a noise closes its onset with an empty one), and "an agent may have the floor now" (the capture side heard enough of a pause). The domain models what is actually about decisions: who is in the room, who holds the floor, what is said, and what gets heard.

The capture pipeline also has one observer seam (`ICaptureObserver`: a call per 32 ms window with the endpointer's result, one per transcript, and one per floor release). The host's observer counts commits, barge-ins (and those dropped as noise), probable cut-offs and floor releases (`TurnMetrics`, shown as `turnTaking` in `host get`) and, when `audio.recordSessionsDir` is set, records the endpointer's input and the turn events for offline replay. See [session-recording.md](session-recording.md).

## Domain

### Aggregates

| Aggregate | Domain operations | Invariants it enforces |
|---|---|---|
| **Room** (one per host) | `Join`, `Leave`, `Touch`, `ExpireIdle`, `PauseListening`, `ResumeListening`, `SetMode`, `BeginUserTurn`, `RecordUtterance`, `AgentStartedSpeaking`, `RequestFloor`, `RaisesHand`, `CallOn`, `SetTurnMode`, `ReleaseUserFloor`, `TryGrantFloor`, `ReleaseFloor`, `ReturnFloor` | Names are speakable, unique, not confusable with each other by ear, and use no reserved or control-phrase word; one floor holder at a time; the floor is never granted while you speak or inside the gap after; nothing but the resume phrase gets through while listening is paused |
| **Speech** (one per thing an agent says) | `Queue`, `Start`, `SentencePlayed`, `Finish`, `Interrupt`, `Withdraw`, `Revise` | Plain spoken text only: no code fences, inline code, bullets, headings, tables, bold, links or raw URLs; at most a configured length (600 characters by default); state moves Queued to Playing to Finished or Interrupted, or Queued to Withdrawn, and never back; only its own participant may withdraw or revise it, and only while it waits; a `--reply-to` speech is rejected if the conversation has moved on (see below) |

`Speech` asks the room what it needs through a narrow `IRoomView` (is this participant here, how many utterances exist, which is the newest one meant for this participant), so the two aggregates stay separate.

**Host-only commands.** `BeginUserTurn`, `RecordUtterance`, `AgentStartedSpeaking`, `ReleaseUserFloor`, `TryGrantFloor`, `Start`, `SentencePlayed`, `Finish` and `Interrupt` are issued by the host itself: by the audio pipeline, by playback callbacks, or by policies. They live in the domain so their rules are tested, but no CLI or HTTP resource exposes them.

### Participants and voices

An agent joins the room with a name (`bspeak participant post --name Atlas`). The host assigns each participant a distinct TTS voice from a pool so you can tell them apart by ear. A name that sounds too close to one already in the room (one edit apart, or two for names of six letters or more) is rejected with `name-similar`, because speech to text would confuse them.

A participant that has not called the host within the idle timeout (30 minutes by default) is removed and its queued speech withdrawn. An open `utterance list --wait` counts as present, so an agent that is simply listening never times out.

Commands from an agent carry its identity with `--as <name>` or the `BSPEAK_PARTICIPANT` environment variable.

### Addressing

Every utterance goes to every participant, like sound in a room. The host annotates each one deterministically so agents do not have to guess:

- **`addressedTo`**: set when the utterance starts with a participant's name ("Atlas, run the tests") or with `everyone`. Matching tolerates small transcription errors against the participant list.
- **`focus`**: the participant the conversation is with when nothing is addressed. It is the last participant you addressed or the last one that spoke to you.

Getting the floor also moves focus to that participant: whoever spoke to you last is who an unaddressed reply goes to.

The room numbers utterances 1, 2, 3 and so on. That number is the only one agents use: `utterance list --after <id>` and `speech post --reply-to <id>`. Each utterance an agent receives carries `forYou`: addressed to it, to everyone, or unaddressed while it held focus.

The skill tells agents: answer when addressed; when nothing is addressed, the focus participant answers and the others stay quiet unless what you said clearly concerns them.

### The floor

Only one voice plays at a time.

- `speech post` queues a Speech and requests the floor. Requests are granted in order.
- The floor is never granted while you are speaking, or until the gap after you stop, or until a short gap (`room.userGapMs`, 700 ms by default) after the previous speech ends, so you always get the chance to answer first. You count as speaking from voice onset until that turn's transcript arrives, and until every later onset's transcript has arrived too, so carrying on while the last part is still being transcribed keeps the floor shut. Each onset carries a sequence number from the capture pipeline, and its transcript (or its abandonment as noise) carries the same one, so the room closes exactly the onset it belongs to.
- **Shipping and the floor are two decisions.** Your words ship to the agents when the endpointer ends the turn (`audio.endOfTurnSilenceMs`, 750 ms of silence, or a little sooner: see "Ending a turn early"), so they can start thinking. When an agent may start talking is decided on the capture side, which is the side that hears the silence (`UserFloor`, fed every window after the endpointer): once the silence reaches `turn.floorMinSilenceMs` (1200 ms) it asks Smart Turn about the turn so far (from the onset, with pre-roll, of the first utterance since the floor last opened, to now; the model keeps the last 8 s), and opens the floor if the answer is at least `turn.floorThreshold` (0.7); otherwise it asks again every `turn.floorRecheckMs` (300 ms) and opens it anyway at `turn.floorCapMs` (2500 ms). The cap counts on the clock from where the silence stood when the turn shipped, so a brief noise cannot stretch it. Smart Turn runs off the capture thread (about 45 ms); an answer that comes back after you made a sound again is dropped. The model loads when the host starts. Without it (`turn.smartTurn` false, or missing, or failing at any point) the floor opens `turn.floorFallbackGapMs` (1000 ms) after you stop. `bspeak host get` shows the rule in force (`audio.floor`) and counts releases by reason (`turnTaking.floorReleases`). The rule and its settings were chosen on the AMI meeting corpus ([turn-taking-eval.md](turn-taking-eval.md)), and the live rule is checked against the harness window for window.
- **Transcribing during the pause.** Speech to text does not wait for the turn to end. After `audio.transcribeAfterSilenceMs` (200 ms) of quiet following real speech, Whisper starts on the audio so far (`EarlyTranscription`), so most of its time overlaps the 750 ms of silence and the text is usually ready when the turn commits. It decides nothing: commits are the endpointer's, window for window as without it. Any window with a voice probability at or above the offset threshold after the run started makes it stale: it is cancelled and its text goes nowhere (not to the room, the recording, the metrics or the log), and a new one starts at the next quiet. A turn that commits without a good run is transcribed then, as before; so is one whose run failed. Transcripts still go out in commit order, one worker at a time, and nothing starts early while a committed turn is waiting for that worker. On a CPU where a run takes longer than the rest of the pause, transcribing waits for the turn to end instead: whisper.cpp cannot stop an encoder pass that has started, so a run dropped because you carried on would hold up the next one (measured on `small.en`: 3.7 s became 6.9 s). The run's audio is padded with silence to the length the turn would commit at, so the transcript cleanup sees the same length. Only local Whisper does this; a remote endpoint is sent finished turns only. Measurements are in [turn-taking-eval.md](turn-taking-eval.md).
- **Ending a turn early.** The 750 ms is there to be sure you have finished. When Smart Turn and the transcript already agree, a turn ends sooner (`EarlyEnd`, `turn.earlyEnd`): from 600 ms of silence (`turn.earlyEndMinSilenceMs`), if Smart Turn, asked from 500 ms on and every 100 ms after, hears you finish (at least `turn.earlyEndThreshold`, 0.7), and the text transcribed during the pause is ready and ends a sentence. If either disagrees, or is late, the 750 ms end the turn as before; so they do without Smart Turn, once it has failed, with a remote speech to text, or with early transcription off. The floor does not move: it counts silence from your last speech, not from the ship, and it asks Smart Turn only after the ship, so the two users of the model never ask at once. Recordings and `turnTaking.earlyEnds` mark early commits.
- **Floor hold.** After an utterance from the mic the room holds the floor until the capture side releases it (`RoomService.ReleaseUserFloor(through)`, which covers every mic utterance up to that sequence number), and at most `FloorHoldCeiling` after the transcript arrives (the floor cap plus 500 ms), so a capture side that never answers cannot hold it forever. A release that comes before the transcript (quick Smart Turn, slow speech to text) cannot open the floor early: that turn's onset is still open, so you still count as speaking; when the transcript arrives it adds no further gap. A later utterance waits for its own release; noise and abandoned onsets can only lengthen a hold, and the release ends it. Typed utterances (`bspeak utterance post`) have no audio: the floor opens the user gap after them, as before.
- **Continuation.** People pause mid-thought long enough to end a turn. When you start speaking again within `room.continuationWindowMs` (3000 ms by default) of an utterance being recorded, and no agent speech started playing in between, the next utterance continues it. It gets a new id and `continues: <earlier id>`; its text is the whole thought so far, and its addressing and focus are worked out on that text as if said in one breath, so "Atlas, look at the parser ... and also the tests" stays addressed to Atlas. Whoever the earlier part was meant for gets the new id as their newest, so a `--reply-to` the part is rejected with `conversation-moved-on`. Chains keep merging (a third part continues the second). The check uses what was true at the continuation's onset, not when its transcript arrives seconds later. If an agent had started playing, it is a new thought: barge-in stops the agent as usual and the new utterance stands alone. Noise and abandoned onsets in between neither break the chain nor restart the window. Control phrases, turn phrases ("hands up", "next", "Atlas, go ahead"), and anything discarded (paused, no wake word) never merge, and they end the chain, as do pausing listening and changing the listening mode. In wake-word mode a continuation needs no wake word of its own (one is removed if said). An utterance with no onset is never a continuation. The room view shows the merged thought as one line.
- When you start speaking during playback, the agent stops (barge-in). With a headset the mic does not hear the speaker, so barge-in works in v1 without echo cancellation. The interrupted Speech records the last sentence you fully heard, so the agent knows what got through.
- **A noise does not stop an agent.** The endpointer announces an onset after `audio.onsetMs` (160 ms) of voice, but only a sound that lasts `audio.minSpeechMs` (300 ms, 288 ms in whole windows) is speech; a shorter one (a cough, a click, a breath) is dropped as noise once it is followed by the end-of-turn silence. So the onset is provisional: at the onset the room ducks playback by `audio.bargeInDuckDb` (-12 dB, over a 15 ms ramp) and you count as speaking (the floor stays shut), but nothing is interrupted yet. When the sound reaches `audio.minSpeechMs` the capture side confirms it (`RoomService.SpeechConfirmed(seq)`) and the barge-in runs as above: playback stops, the speech is interrupted or withdrawn, and the agent is told. When the onset is dropped instead (the empty transcript that closes it), playback comes back to full level and the speech plays on: no `SpeechInterrupted` or `SpeechWithdrawn`, so the agent's inbox reports nothing and it hears the speech finish as usual. A real barge-in ducks the agent at the same moment it used to stop it and silences it 128 ms later (both measured on the owner's sessions, see [turn-taking-eval.md](turn-taking-eval.md)); a noise leaves the agent ducked from the onset until the sound has been followed by the 750 ms end-of-turn silence (736 and 768 ms for the two noises in those sessions). `audio.bargeInDuckDb: null` goes back to stopping at the onset. Typed utterances have no audio and still stop playback at once. A speech that had the floor but had not started playing is withdrawn, and once you finish a sentence everything still queued is withdrawn too: nothing resumes on its own, so each agent decides whether what it was going to say still fits.
- **Hands up.** The room has a turn mode: `open` (above) or `hands-up` (said as "hands up" and "open floor", or `turns put`). In hands up, a new speech raises a hand instead of joining the line, unless it is a direct reply (its `--reply-to` is the newest utterance meant for that participant), which skips the line. Hands are never granted by themselves: the user calls on one ("Atlas, go ahead", or "next" for the first one up; `turns call` from the CLI or the room view), which moves it to the front of the line. One hand per participant (`hand-already-up`); `speech patch` revises a waiting speech and keeps its place, so an agent keeps working and keeps its hand current instead of stacking stale messages. Hands survive new utterances; going back to an open floor lowers them into the line in order. "Who has their hand up?" is answered aloud by the room in a voice no agent uses.
- `--reply-to <utterance>` makes the speech conditional: if a newer utterance meant for this participant (addressed to it, to everyone, or unaddressed while it holds focus) arrived after it, the post is rejected with the rule `conversation-moved-on`, so the agent reads the new utterance before answering a stale one.

### Listening modes and the toggle

| Mode | Behavior |
|---|---|
| `always` (v1 default) | Every utterance is transcribed and delivered. |
| `wake-word` | Only utterances that start with the wake word are delivered, with the wake word removed. Built as a transcript match; a dedicated keyword model is not built yet. |

Saying a control phrase toggles listening: "stop listening" (or "pause listening") pauses, "start listening" (or "resume listening") resumes. Only a whole utterance that is just the phrase counts, give or take "okay" or "please", so "tell the server to stop listening on 8080" is delivered normally. Control phrases are matched by the host, never delivered to agents, and never stored. Agents and scripts can toggle too: `bspeak listening put off|on`.

While paused the host still detects speech, so it can catch the resume phrase and so barge-in still stops an agent that starts talking over a phone call. `UserStartedSpeaking` is still recorded (it carries no content), and every transcript except the resume phrase becomes `UtteranceDiscarded` with no text.

The host plays a short earcon (a distinct tone) on pause and resume so you know the state without looking.

### Events

| Event | Fields |
|---|---|
| `ParticipantJoined` | name, voice |
| `ParticipantLeft` | name, reason (left, timed-out) |
| `ListeningPaused`, `ListeningResumed` | by (voice, cli, or cli:name) |
| `ListeningModeChanged` | mode, wakeWord |
| `UserStartedSpeaking` | none |
| `UserSpoke` | utteranceId, text, addressedTo, focus, continues (the utterance this one continues, or null) |
| `UtteranceDiscarded` | reason (empty, paused, no-wake-word, control); never the text |
| `FloorGranted` | speechId, participant |
| `TurnModeChanged` | mode (open, hands-up), by |
| `HandRaised` | speechId, participant |
| `HandCalledOn` | speechId, participant, by |
| `HandsAsked` | none |
| `SpeechRevised` | speechId, participant, text |
| `SpeechQueued` | speechId, participant, text, replyTo |
| `PlaybackStarted` | speechId, participant, voice |
| `PlaybackFinished` | speechId, participant |
| `SpeechInterrupted` | speechId, participant, heardThrough, heardText |
| `SpeechWithdrawn` | speechId, participant, reason (withdrawn, participant-left) |

### Rule codes

| Code | Checked on | Meaning |
|---|---|---|
| `name-format` | join | Not a speakable name (1 to 24 letters) |
| `name-reserved` | join | Uses `everyone`, `all`, `hey` or a control-phrase word |
| `name-duplicate` | join | Already in the room |
| `name-similar` | join | Sounds too close to someone in the room |
| `participant-unknown` | every agent command | Not in the room; rejoin |
| `mode-invalid`, `wake-word-required` | listening patch | Bad mode, or wake-word mode without a wake word |
| `speech-empty`, `speech-markdown`, `speech-too-long` | speech post | Nothing to say, Markdown found (the message names it), or over the limit |
| `reply-to-unknown` | speech post | `--reply-to` names an utterance that does not exist |
| `conversation-moved-on` | speech post | A newer utterance meant for you arrived; read it first |
| `speech-not-yours` | speech delete | Only the speaker may withdraw a speech |
| `state-transition` | speech delete, playback, handoff patch | The speech or handoff is not in a state that allows this |
| `handoff-empty`, `handoff-result-required` | handoff post, handoff patch | No task text; closing a handoff without a spoken result |
| `host-stop-local-only` | host delete | Only the machine running the host may stop it (checked by the HTTP layer, not the domain) |
| `host-network-local-only` | host patch | Only the machine running the host may share the room or stop sharing it (HTTP layer) |
| `network-port-taken`, `network-port-in-use`, `network-already-on`, `discovery-port-invalid` | host patch, host post --network | The port is this host's own localhost port, or another program holds it; the room is already shared on another port; `host.discoveryPort` is not a UDP port (host layer) |
| `host-already-running` | host post | A host is running and cannot honor `--no-audio` or `--port`, which apply only at start (checked by the CLI) |

`speech-unknown` is a not-found (exit 4), not a rule. `network-off` (HTTP 503) answers requests on the network listener while it stops; the CLI reports it as exit 5, like any room it cannot reach.

### Read models

| Read model | Built from | Query |
|---|---|---|
| Utterance feed | `UserSpoke` | `utterance list --after <id> [--for-you] [--wait]` |
| Speech status | the Speech aggregate | `speech get <id>`, `speech list`, `speech post --wait` |
| Room status | the Room aggregate | `host get`, `brief get` |

### Policies

| Whenever | Then |
|---|---|
| `UserStartedSpeaking` while a speech holds the floor (**Barge-in**) | From the mic (provisional): duck playback until the capture side confirms the onset (then as below, and back to full level) or drops it as noise (back to full level, nothing interrupted). Typed, or with `audio.bargeInDuckDb` null: interrupt it if playing; withdraw it (reason `interrupted`) if it had not started; stop playback and drop audio still in flight |
| `UserSpoke` (**Drop stale speech**) | Withdraw every speech still waiting except raised hands (reason `user-spoke`): it was written before what the user just said. A continuation is a `UserSpoke` too, so a reply queued against the part is withdrawn when the rest arrives; speech already withdrawn is not touched again. Agents see each in their inbox (`speech-withdrawn` with its text) and decide whether to say any of it again. Noise and coughs produce no `UserSpoke`, so they leave the queue alone |
| `FloorGranted` (**Play on grant**) | Ask the render side to synthesize and play it |
| `ListeningPaused`, `ListeningResumed` (**Earcon**) | Play the matching tone |
| `HandRaised` (**Chime**) | Play a soft single tone |
| `HandsAsked`, `TurnModeChanged` (**Room speaks**) | Say who has a hand up, or which mode is on, in a voice no agent uses; talking over it stops it |
| `ParticipantLeft` (**Withdraw on leave**) | Withdraw everything it had queued, except that an agent leaving on its own keeps a speech that already holds the floor, so a goodbye said just before leaving still plays. One removed for being idle loses that too |
| `SpeechQueued`, `PlaybackFinished`, `SpeechInterrupted`, `SpeechWithdrawn`, `HandCalledOn`, `TurnModeChanged` (**Next speaker**) | Try to grant the floor to the oldest queued speech |
| Clock tick | Expire idle participants; try to grant the floor (picks up speeches waiting out the gap); notice that the room has been empty long enough for the host to stop (see Process model) |

Control phrases and addressing are not policies: they are part of how `RecordUtterance` decides what an utterance is. All policies run inside `RoomService`, in the same locked step as the command that triggered them. Effects on the devices (play, stop, earcon) run after the lock is released.

## Messaging

The host keeps an **event log** with increasing sequence numbers, in memory for v1. Each reader keeps its own position, so every participant sees everything. Agents read the utterance feed built from it with `utterance list --after <utterance id> --wait`; `event list --after <seq>` reads the raw log. `room tui` is a read model over the same log: it replays it from the start, follows it with long polls, and reconciles against `GET /api/host` every second for presence and who has a wait open. It never starts a host, and it starts over when the host's pid changes. A host restart clears the log and the room; agents rejoin. Persisting transcripts (to SQLite in the profile folder) is a later option, not a v1 requirement.

## Providers

Each capability is a port with swappable implementations, chosen in config.

| Port | Local (default) | Remote |
|---|---|---|
| Speech to text | Whisper (whisper.cpp via Whisper.net) | OpenAI-compatible `/v1/audio/transcriptions` |
| Text to speech | An ordered list, stepping down automatically: Phonon 31M (Gradium, Apache 2.0) through Gradium's streaming `ptts-openai-server` in Docker (b-speak runs the container), then Gradium's `ptts` CLI, then Kokoro (KokoroSharp, in-process, runs anywhere .NET does) | Any OpenAI-compatible `/v1/audio/speech` (for example a LiteLLM gateway), streaming if it supports raw PCM; can sit anywhere in the list |
| Voice activity detection | Silero VAD (ONNX) | n/a |
| End of turn (the floor) | Smart Turn v3.2 (Pipecat, BSD 2-Clause, ONNX int8, 8.7 MB, checksum pinned): hears from intonation whether you finished, and decides when an agent may start talking (see The floor). On by default (`turn.smartTurn`), downloaded on first use. Its thresholds were measured under Microsoft.ML.OnnxRuntime 1.22.0; the int8 model's scores move with the ONNX Runtime version, so re-check them after an upgrade | n/a |
| Audio I/O | PortAudio (WASAPI on Windows) | n/a |

- **Seamless local models.** `bspeak model pull` downloads the default local models into the profile folder, and the host pulls them on first use if missing. No server or endpoint to run.
- **Latency.** TTS synthesizes per sentence and starts playing the first sentence while the rest is generated. A long first sentence is split at its first natural pause, so a short opening clause plays sooner.
- **Step-down.** `tts.providers` is tried in order. A provider that cannot run on this machine (no prebuilt binary for the platform, a CPU without AVX2, a failed download or warm-up) is skipped with the reason shown in `bspeak host get`; if the active one fails mid-conversation the next takes over for good. Room voices come from the first provider and map to the others by position. `phonon-server` reuses the `bspeak-phonon` container if running, starts it if stopped (about 5 s, the model is cached in a volume), or creates it (about 45 s the first time), and streams: first audio in about 170 ms. Without Docker it steps down to Gradium's CLI (about 1.1 s, one process per sentence), then Kokoro. Streaming engines hand over audio as it is generated and playback starts on the first chunk. Whisper steps down on its own across CUDA, Vulkan and CPU, and `audio.sttBackend` in `bspeak host get` says where it landed and why.
- **GPU.** Whisper runs on Vulkan (or CUDA when the toolkit is installed), falling back to the CPU. The Vulkan build is a download into `models/whisper-vulkan-<version>` (`GpuBackend`), not part of a release: the official nupkg, pinned to the managed Whisper.net's version (a test fails when they drift) with a SHA-256 for the package and for each library, checked again before every load. `SttBackend.Plan` decides from `stt.backend`, the devices Vulkan lists and whether the files are good; Whisper.net's loader is pointed at that folder only when they are, so a stray copy never loads. Whisper.net loads one native library per process and whisper.cpp silently uses the CPU when a loaded library finds no device, so after loading, b-speak asks ggml itself which GPU it has. On Apple silicon the standard build carries Metal.
- **Keeping the GPU through an update.** Releases up to 0.3 shipped the Vulkan build next to the executable, and it is the old build's updater that removes it. When the host installs an update as it stops (the automatic path) on Windows, it has those libraries loaded, so it can only rename them to `*.old-<time>`; the new build's first command takes them into the profile by checksum, before it cleans such files up. Where they were really deleted (`bspeak update`, Linux), the next host start downloads the backend, waiting up to 30 seconds before it goes on with the CPU. Either way nobody runs setup again.
- **Kokoro on the CPU.** Kokoro v1.0 cannot run on DirectML (a ConvTranspose op fails), so it stays on the CPU; the engine catches that and falls back rather than crashing.
- **Config** lives in the profile folder (`~/.bspeak/config.json`): provider per port, endpoint and model names, voices, devices, control phrases, mode. `bspeak provider put` and `bspeak device put` edit it.

## CLI and HTTP API

Every command that talks to a room takes the global `--room <target>` (or `BSPEAK_ROOM`) to reach a room on another machine; see [Network mode](#network-mode).

Commands are `bspeak <resource> <verb>` with the HTTP verbs `get`, `list`, `post`, `put`, `patch` and `delete`, mirroring `/api` on the host. All commands print JSON for agents and scripts; at a terminal, the commands a person runs show a readable screen instead (`--json` keeps the JSON). Exit codes: 0 ok, 1 rejected by a rule (the output names the rule), 2 usage, 3 wait timed out, 4 not found, 5 host unavailable. Brief prints Markdown text instead of JSON. Waits are long polls: the HTTP API holds a request open for up to 50 seconds (`?wait=<seconds>`), and the CLI repeats it until its own `--timeout`.

| Resource | CLI verbs | Notes |
|---|---|---|
| brief | `get` | The voice rules, room etiquette, the current participants and listening state. The agent reads this first |
| participant | `post [--name]`, `list`, `delete` | Join (without a name the host picks a distinct one), see who is in the room, leave |
| utterance | `list [--after <id>] [--for-you] [--wait] [--timeout]` | What the user said, with `addressedTo`, `focus`, `forYou` and `continues`. `--for-you` skips utterances meant for others |
| speech | `post <text> [--reply-to] [--wait]`, `get`, `list`, `delete` | Say something; `--wait` returns when it finished or was interrupted; `delete` withdraws a queued speech |
| listening | `get`, `put on\|off`, `patch --mode` | The toggle and the mode |
| event | `list [--after] [--wait]` | The raw event log |
| model | `list`, `pull` | Local model files. Runs in the CLI itself, so you see download progress |
| device, config | `device list`, `config get` | Devices and settings. Edit `~/.bspeak/config.json` to change providers, models, voices and devices, then restart the host |
| host | `post [--network] [--no-audio] [--port <n>] [--foreground]` (start), `get` (status), `patch --network on\|off [--port <n>]` (share or stop sharing), `delete` (stop) | `post` starts the host in the background, or live in the terminal with `--foreground` (`bspeak serve` is the old name for that); on a running host it starts nothing. `post` and `patch` print what `get` prints, which includes `network` (enabled, room name, port, LAN addresses). `patch` and `delete` are refused from anywhere but the host's own machine (`host-network-local-only`, `host-stop-local-only`) |
| room | `tui [--once]`, `list [--timeout <seconds>]` | `tui` is the live room view. `list` finds shared rooms on the local network (UDP, no host needed; CLI only, there is no HTTP resource) |
| utterance | `post "<text>"` | Type as if you had said it: for testing, or without a mic. It counts as an onset too, so a post within the continuation window of the last one, with no agent speech between, continues it |
| selftest | `[--play]` | Speaks a sentence and transcribes it back through the real engines, no mic needed |

| inbox | `list --as <name> [--after <seq>] [--wait]` | The voice agent's wait: utterances, updates on its handoffs, its own interruptions and withdrawn speech. Returns `next` to pass back, and a `context` block (who was heard last and how long ago, when you last spoke, when the user last spoke to you) for judging whether to open with a micro introduction |
| handoff | `post "<task>" --as <name> [--utterance <id>]`, `list [--status] [--wait]`, `get`, `patch --status --note [--by]` | Work passed from the voice agent to the orchestrator; `list --wait` blocks until one is open |

## A fast voice and a deeper worker

In a cycle (you stop talking, the agent thinks, the agent speaks), b-speak's part is small: end of turn 750 ms, speech to text about 200 ms on the GPU, first audio about half a second for a short clause. The model's turn dominates, especially when it runs tools. So the usual setup pairs a quick conversational agent (Sonnet or Haiku, often a background subagent) with a deeper agent (for example Opus) doing the heavy work and orchestrating workers. They keep each other informed however suits the harness: subagent messages, or b-speak's handoffs as a shared queue. The skill and the brief describe this lightly and leave the details to the agents' judgment.

### The Handoff aggregate

An optional queue for passing work between agents. `Post` needs a participant in the room and some text, and may reference an utterance; `Update` moves it Open to Working to Done or Failed, never back, and closing it needs a result note (`handoff-result-required`). Events: `HandoffPosted` and `HandoffUpdated`. The inbox read model is built from `UserSpoke`, updates on the participant's own handoffs, and its own interruptions and failed playback; its cursor is the event sequence. `handoff-unknown` is a not-found (exit 4).

## The skill (prose)

`skills/b-speak/SKILL.md` covers joining, listening, speaking, the usual two-agent setup, and recovering when the room pushes back. The harness-neutral version lives in `bspeak brief get`.

## Volume and voices

- **Volume** is b-speak's own playback level (not the system volume), 0 to 100, applied in the render device to speech and tones. `bspeak volume put <n|up|down>` changes it (steps of 15) and it is saved in `~/.bspeak/preferences.json`.
- **Voices**: `Room.ChangeVoice` gives a participant a different voice, raising `VoiceChanged`. It must be one the speaking engine has (`voice-unknown`; each engine reports its catalog, Phonon's from Gradium's list, Kokoro's English voices) and nobody else may be using it (`voice-taken`). `bspeak participant patch <name> --voice <voice>` exposes it; the choice is remembered per name and offered again on the next join.
- **Keep-alive**: between speeches the render device plays a faint noise floor (`audio.keepAliveDb`, default -80 dBFS) instead of digital silence, because many wireless headsets power down on silence and swallow the start of the next sentence.

## Releases and updates

- **Versions** come from git tags (MinVer, `MinVerTagPrefix` `v`). A tagged commit builds as `X.Y.Z`; anything after it builds as `X.Y.(Z+1)-alpha.0.N`, where N counts commits since the tag, so every build of main has its own ordered version. `bspeak version` prints it.
- **Three channels**, all built by `.github/workflows/release.yml` after the tests pass: stable when a push to main merges the Release PR, edge on every push to main, nightly every night. Each publishes self-contained builds for win-x64, linux-x64 and osx-arm64, each with the skill and a `bspeak.release` marker that holds the version, plus `SHA256SUMS`.
  - **stable**: release-please keeps a Release PR open on main. Merging it tags `vX.Y.Z`, updates CHANGELOG.md and creates a draft release; the same workflow run builds the archives, attaches them and publishes the release as latest. (A tag or release made with GITHUB_TOKEN starts no other workflow, so a separate tag-triggered workflow would never run.) The workflow checks that MinVer reads the same version from the tag. A `v*` tag pushed by hand still publishes too.
  - **edge**: every push to main (every merge) replaces one rolling prerelease, tagged `edge` (no `v`, so neither MinVer nor release-please reads it as a version), never marked latest, with a build of that commit. The push that merges the Release PR publishes the stable release first and then the same archives as edge, so edge always equals or exceeds stable. A `v*` tag pushed by hand publishes stable only.
  - **nightly**: every night at 08:00 UTC (a `schedule` trigger) a build of main's HEAD replaces a second rolling prerelease, tagged `nightly`, never marked latest. It records the commit it was built from as its `target_commitish`; when that is already main's HEAD, the nightly run skips the tests, build and publish, so nightly installs see no empty update. GitHub runs schedules only from the default branch and disables them after 60 days without repository activity.
  - **Publishing a rolling release**: `scripts/publish-release.sh` uploads the new build to a draft first. Drafts are invisible to installs, so nobody can download a half-uploaded build. Then it deletes the old release and publishes the draft under its tag in one call. In the moment between, the tag answers 404, which an install treats as offline. Each rolling release links the commit it was built from. `workflow_dispatch` publishes either one by hand: its `channel` input picks `edge` (always publishes) or `nightly` (skips when unchanged), and its `edge-tag` input overrides the tag, for trying the workflow from a branch under a throwaway name.
  - **Versions on the rolling channels**: MinVer reads the version from the commit, so edge and nightly built from the same commit have the same version, and switching between them offers nothing until a newer build ships.
- **What an archive carries.** A publish for one runtime (`dotnet publish -r <rid>`) keeps only that platform's native files: Whisper's CPU build for that platform alone (the package brings every platform's; the Vulkan build is a download, see GPU above), and KokoroSharp's espeak-ng executable for it (none on linux-arm64, where KokoroSharp runs a system `espeak-ng`). Of espeak-ng's dictionaries it keeps the eight Kokoro's voices use: en, es, fr, hi, it, ja, pt and cmn. Both filters are targets in `src/BSpeak.Cli/BSpeak.Cli.csproj`, so the release workflow needs no flags. A publish without a runtime keeps every platform's native files. A publish for one runtime is also **trimmed** (`PublishTrimmed`, `TrimMode=full`): the .NET runtime, ASP.NET Core and the packages lose the code b-speak never calls, and the trimmed assemblies are compiled ahead again (`PublishReadyToRun`), since trimming drops their precompiled code and every command would otherwise start about 2.5 times slower. Trimming is safe because nothing b-speak reads or writes as JSON uses reflection: every such type has source-generated metadata (`HostJson` in the host, `CliJson` in the CLI, `SessionJson` for session recordings, `SpeechJson` for the OpenAI-compatible speech request), the HTTP endpoints are generated at compile time (the Request Delegate Generator), and reflection-based JSON is turned off in every build and test (`JsonSerializerIsReflectionEnabledByDefault=false` in `Directory.Build.props`), so a type missing its metadata fails a test, not a user. The metadata is generated in metadata mode only, so serialization runs the same converters, in the same order, as reflection did, and the JSON is byte for byte what it was (the machine-output and setup-output fixtures check this, and can run against a published build through `BSPEAK_COMPAT_EXE`). KokoroSharp and NumSharp look things up by reflection and are kept whole (`TrimmerRootAssembly`); the two trim warnings left, both in NumSharp, are suppressed on their own members in `src/BSpeak.Cli/ILLink.Suppressions.xml`. An install updating from an archive that still carried them loses them through the manifest (see the swap below); only their empty folders stay.
- **Commit titles**: PRs are squash-merged with a Conventional Commit title, which release-please turns into the changelog. `.github/workflows/pr-title.yml` fails a PR whose title does not follow the format. See [CONTRIBUTING.md](../CONTRIBUTING.md).
- **Installing**: `install.ps1` and `install.sh` download the latest stable release, verify its checksum, and put `bspeak` on the PATH. `INSTALL.md` walks any agent through install, `bspeak setup` and `bspeak skill install`, so a user only pastes one line.
- **Settings** (`updates` in config.json): `check` (default true), `channel` (`stable`, the default, `edge` or `nightly`) and `auto` (default true).
- **Checking**: the host asks GitHub at most once a day, in the background (or when the channel changes). On stable it reads `releases/latest`; on edge or nightly it also reads the `edge` or `nightly` release and takes whichever is newer (the stable release on a tie), so such an install moves to a stable release that overtakes it. Versions compare by SemVer 2.0, so `0.2.1-alpha.0.10` is newer than `0.2.1-alpha.0.9` and older than `0.2.1`. A release without this platform's archive and a `SHA256SUMS` does not count yet.
- **Never backwards**: moving from edge or nightly back to stable does not install the older stable build. That build stays until a stable release newer than it ships, and `bspeak update check` says so in `note`. Likewise moving from edge to nightly keeps a newer edge build until a newer nightly ships.
- **Updating by hand**: `bspeak update` downloads the build its channel offers, checks it against `SHA256SUMS`, stops the host, and swaps the files in place. At a terminal it shows the versions, what changed (the release body release-please writes, or for an edge or nightly build the commits since the running one, grouped the same way; cached in `release-notes.json`), each step as it happens, and asks first when agents are in the room. `Updates.ApplyAsync` reports its steps through an `IProgress<UpdateProgress>`; the reports change nothing about how it decides or swaps. Piped, or with `--json`, it prints the same JSON as before. The screen runs from the build being replaced, so it draws every ending once before the host stops: with `updates.auto` on, the stopping host may swap the new build in as it exits.
- **Automatic updates** (`updates.auto`, release installs only): when the daily check finds an update, the running host downloads and verifies it in the background into `staging/` in the profile. Nobody waits for that. It is swapped in only when the host stops at a quiet moment: the room stayed empty (`shutdownWhenEmptySeconds`) or someone ran `bspeak host delete`. Never while an agent is in the room, and never on Ctrl+C or a crash. The swap holds `update.lock` in the profile; a command that would start a host meanwhile waits for it (a second or two), so no host starts from a half-swapped folder. It is logged in `host.log` (`[update]` lines), and the next host's brief opens with "b-speak updated itself" with the version and a link to what changed. A download, checksum or swap that fails leaves the old build running, is logged, and the brief says so. With `auto` off, the brief tells the agent to ask the user instead, as before. A machine that only joins rooms on other machines never runs a host, so it does not update itself; `bspeak update` covers it.
- **The swap**: every file it replaces is renamed aside first (renaming works on a file in use, even on Windows: the CLI itself, a running host, an agent's open wait). If a step fails, the renames are undone and the old build is whole again. Afterwards it removes leftovers, since one can break the new build (a self-contained build's `hostfxr.dll` once made a later framework-dependent build start on a stale runtime). It never removes a file b-speak did not put there, because a release archive may have been unzipped into a folder shared with other programs. Every release archive carries a manifest, `bspeak.files`, listing the files it places, and every update rewrites it. A leftover is a file the previous manifest lists and the new build lacks. An install without a manifest (0.2.0 and earlier) loses only known .NET runtime files directly next to the executable (`hostfxr`, `hostpolicy`, `coreclr`, `clrjit`, `System.Private.CoreLib` and the like). Either way it keeps `skill/`, the `*.old-*` files set aside by earlier updates (deleted on a later run, once nothing holds them), anything under the profile, and any path outside the folder. The skill is refreshed wherever `bspeak skill install` put it.
- **Source builds** (no marker) never update themselves; `bspeak update` tells them to use git. `scripts/install-from-source.sh` removes a release install's files before publishing over it, by the same rule: what `bspeak.files` lists, or only the known runtime files when there is no manifest.
- **Mixed versions**: a network room's host may run a different version from its clients. Nothing blocks that, but `bspeak room list` shows each host's version, and the brief shows the host's version and, when it differs, the caller's.

## Not built yet

- `provider put` and `device put`. Edit config.json for now.
- Ending turns sooner than 600 ms. Smart Turn and the transcript together may end a turn from 600 ms of silence; below that they split requests in the owner's sessions ([turn-taking-eval.md](turn-taking-eval.md)).
- A dedicated wake-word model (openWakeWord-style) to save running speech to text on everything. The transcript-match version of `wake-word` mode is built.
- Acoustic echo cancellation for room speakers (v1 assumes a headset). See the WebRTC APM notes in the `dotnet-local-voice` skill.
- MCP server adapter.
- Authentication and TLS for network mode. Today anyone who can reach port 47474 can join, listen and speak.
- Discovery over IPv6 or mDNS. Discovery is an IPv4 broadcast; IPv6 works by address or name only.
- Persisted transcripts.
- A small status page on the host (who is in the room, who holds the floor, listening state).
