#!/usr/bin/env bash
# Records docs/media/room-tui-demo.gif, the README's demo of `bspeak room tui --demo`.
# Needs the .NET 10 SDK and Docker. The demo is scripted and runs with no host and no audio, so the
# recording is the same every time.
#
#   scripts/record-demo.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

dotnet publish "$root/src/BSpeak.Cli" -c Release -r linux-x64 --self-contained -o "$out/bspeak" >/dev/null

# Docker needs host paths it understands: on Git Bash (Windows) that is C:/..., which pwd -W prints.
hostpath() { (cd "$1" && pwd -W 2>/dev/null || pwd); }

# MSYS_NO_PATHCONV keeps Git Bash from rewriting the container paths.
MSYS_NO_PATHCONV=1 docker run --rm \
  -v "$(hostpath "$root"):/vhs" -v "$(hostpath "$out/bspeak"):/opt/bspeak:ro" \
  -e COLORTERM=truecolor -e LANG=C.UTF-8 -e LC_ALL=C.UTF-8 -e TZ=UTC \
  -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
  ghcr.io/charmbracelet/vhs docs/media/room-tui-demo.tape
