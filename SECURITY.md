# Security policy

## Supported versions

Fixes go into the next release. Only the latest stable release (and the rolling `edge` and `nightly` builds) gets them, so update with `bspeak update` or by rerunning the install line.

## Reporting a vulnerability

Please do not open a public issue. Report it privately through GitHub: [open a security advisory](https://github.com/BlakeHastings/b-speak/security/advisories/new) (the **Security** tab, then **Report a vulnerability**).

Say what an attacker can do, and how to reproduce it. Leave out anything from your own recordings or transcripts. You should hear back within a week. Once a fix is released, the advisory is published with credit to you, unless you would rather not be named.

## What is in scope

- The host's HTTP API. By default it listens on `127.0.0.1` only. With `bspeak serve --network` it listens on every interface, and anyone on the network can join the room: treat that mode as trusted-network only.
- The installers (`install.sh`, `install.ps1`) and the self-update, which download releases from GitHub and check them against `SHA256SUMS`.
- Anything that sends audio, transcripts or recordings somewhere the user did not configure. b-speak sends nothing off the machine unless you set a remote `stt` or `tts` endpoint.

Models and tools that b-speak downloads (Whisper, Kokoro, Phonon, Silero, Smart Turn) belong to their own projects: report problems in them upstream.
