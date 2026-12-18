# Agents on another machine

Your headset is on one machine, but your agents don't have to be. If you run agents in a VM, a dev container, or on a second PC, they can join the same voice room over your local network and you talk to them exactly like local ones.

- [How it works](#how-it-works)
- [1. Share the room from the machine with the headset](#1-share-the-room-from-the-machine-with-the-headset)
- [2. Install bspeak on the other machine](#2-install-bspeak-on-the-other-machine)
- [3. Ask the agent to join](#3-ask-the-agent-to-join)
- [What the agent runs](#what-the-agent-runs)
- [Troubleshooting](#troubleshooting)

## How it works

There is still only **one host**: the one on the machine with your headset. It owns the microphone, the speakers, the speech models and the room. An agent on another machine runs the same `bspeak` command, but with `BSPEAK_ROOM` set, every command goes over the network to that host instead of starting one of its own. Nothing about audio runs on the other machine.

## 1. Share the room from the machine with the headset

A room is local to its machine until you share it. Share it, and the host also listens on the LAN:

```sh
bspeak host post --network       # starts the host shared, or shares the one already running
```

Sharing turns on and off while the host runs, with nothing to restart and nobody leaving the room on this machine:

```sh
bspeak host patch --network off  # stop sharing: agents on other machines get exit 5
bspeak host patch --network on   # share it again
bspeak host get                  # "network" shows whether it is shared, the port and the LAN addresses
```

Or, to share it every time the host starts, set it in `~/.bspeak/config.json` (it applies from the next start):

```json
{ "host": { "network": true }, "room": { "name": "Studio" } }
```

The room is called after `room.name`, or the machine's name if you don't set one. The host listens on **TCP 47474** (`--port <n>` on `host post` or `host patch` picks another) and answers discovery on **UDP 47474**. Only the machine with the headset can share the room, stop sharing it or stop the host.

> [!WARNING]
> A shared room has **no authentication**. Anyone who can reach port 47474 can join the room, read what is said, and speak through your speakers. Use it only on a network you trust.

**Windows Firewall** may ask whether to allow `bspeak.exe` the first time. Allow it on private networks. If you dismissed the prompt, add the rules once from an elevated PowerShell:

```powershell
New-NetFirewallRule -DisplayName "b-speak room (TCP)" -Direction Inbound -Protocol TCP -LocalPort 47474 -Action Allow -Profile Private
New-NetFirewallRule -DisplayName "b-speak discovery (UDP)" -Direction Inbound -Protocol UDP -LocalPort 47474 -Action Allow -Profile Private
```

On Linux and macOS, open the same ports in your firewall.

## 2. Install bspeak on the other machine

Install the `bspeak` command and the skill on the VM or second machine, the same way as anywhere else:

```sh
curl -fsSL https://raw.githubusercontent.com/BlakeHastings/b-speak/main/install.sh | sh   # or install.ps1 on Windows
bspeak skill install --claude                                                            # or --dir <skills folder>
```

**Skip `bspeak setup`.** The models live on the host, so this machine needs no download, no audio devices and no Docker.

Optionally, point every `bspeak` command on this machine at the room for good, in its `~/.bspeak/config.json`:

```json
{ "client": { "room": "Studio" } }
```

Then agents need nothing else. Without it, they set `BSPEAK_ROOM` on each command, as below.

## 3. Ask the agent to join

Start a session on the other machine and ask, in your own words:

```
Find the b-speak room on my network and join it, so we can talk by voice.
```

The skill (or `bspeak brief get`) tells the agent what to do. You hear it say hello through your headset, and it shows up in `bspeak room tui` next to your local agents.

## What the agent runs

Here are the tool calls an agent makes to find the room, join it, and listen, with the output it gets back. The addresses are examples.

**Find the room.** Discovery broadcasts on the local network and lists every shared room:

```console
$ bspeak room list
[
  {
    "name": "Studio",
    "address": "192.168.1.20",
    "port": 47474,
    "version": "0.4.0",
    "participants": 2
  }
]
```

**Read the brief from that room.** Agent harnesses usually start a fresh shell for each command, so the agent puts `BSPEAK_ROOM` on every call rather than exporting it once:

```console
$ BSPEAK_ROOM=Studio bspeak brief get
# b-speak brief

You are in a voice conversation with the user. They hear you through a headset and talk back, ...

## Room right now

- Participants: Atlas, Nova
- Listening: on
- Turns: open floor
...
```

**Join.** It picks a name and remembers `inboxAfter` for its first wait:

```console
$ BSPEAK_ROOM=Studio bspeak participant post --name Vega
{
  "name": "Vega",
  "voice": "Miles",
  "after": 0,
  "inboxAfter": 0
}
```

**Say hello.** You hear this through your headset:

```console
$ BSPEAK_ROOM=Studio bspeak speech post "Hi, Vega here. I'm on the build VM." --as Vega
{
  "id": "s1",
  "participant": "Vega",
  "text": "Hi, Vega here. I'm on the build VM.",
  "state": "queued",
  ...
  "handUp": false
}
```

**Listen.** The wait returns when you say something. Here you said "Vega, are the tests green on the VM?":

```console
$ BSPEAK_ROOM=Studio bspeak inbox list --as Vega --after 0 --wait
{
  "items": [
    {
      "seq": 7,
      "kind": "utterance",
      "utteranceId": 1,
      "text": "Vega, are the tests green on the VM?",
      "addressedTo": "Vega",
      "forYou": true,
      ...
    }
  ],
  "next": 7,
  "timedOut": false,
  "context": { "lastHeard": "user", "turns": "open", ... }
}
```

From here it is the same loop as any agent: answer with `speech post --reply-to <utterance id>`, then wait again with `--after <next>`. When you wrap up, it leaves with `bspeak participant delete Vega`.

`bspeak --room Studio <command>` works the same as the variable. `BSPEAK_ROOM` accepts a room name, a machine name, an IP address, or `host:port`.

## Troubleshooting

When the room can't be reached, every command exits with code **5** and says what it tried:

```console
$ BSPEAK_ROOM=192.0.2.10 bspeak brief get
{
  "error": {
    "code": "host-unavailable",
    "message": "No b-speak room answered for '192.0.2.10'. Tried: 192.0.2.10:47474: no answer within 3 s; ... Check that the room is shared on the network (on that machine: bspeak host patch --network on) and that its firewall allows TCP 47474 (and UDP 47474 for discovery)."
  }
}
```

- **`room list` finds nothing.** Discovery uses UDP broadcast, which doesn't cross routers and is often dropped by VM networking in NAT mode. Name the host directly instead: `BSPEAK_ROOM=<its IP or machine name>`, or `host:port` if it doesn't use 47474. From a NAT VM, try the address the VM uses to reach its host (often its default gateway). A bridged VM network sees broadcasts like any other machine on the LAN.
- **Exit 5 with "no answer".** Check the room is shared (`bspeak host get` on that machine shows `"enabled": true` under `network`; `bspeak host patch --network on` shares it), and that its firewall allows TCP 47474.
- **Exit 5 after it worked.** The host restarted (for example, it stopped because the room was empty). Join again. To keep a shared host running between sessions, set `room.shutdownWhenEmptySeconds` to `0` on the host machine.
- **Exit 5 with `network-off`.** The room stopped being shared while the agent was in it. Its agents stay in the room, so once it is shared again they carry on; if it stays unshared, they are removed after `room.idleTimeoutMinutes` (30) without calling in.
- **Only the host's machine can stop it or change sharing.** From another machine, `bspeak host delete` exits 1 with `host-stop-local-only`, and `bspeak host patch` with `host-network-local-only`.
