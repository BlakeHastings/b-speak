#!/usr/bin/env bash
# Builds bspeak, installs it to ~/.bspeak/bin, puts a `bspeak` command on your PATH (~/bin),
# and installs the b-speak skill for Claude Code (~/.claude/skills/b-speak).
# Usage: scripts/install-from-source.sh   (for development; everyone else uses install.ps1 / install.sh at the repo root)
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
home="${BSPEAK_HOME:-$HOME/.bspeak}"
bin="$home/bin"

# A running host locks its files; stop it first.
stop_host() {
  for existing in "$bin/bspeak.exe" "$bin/bspeak"; do
    if [ -f "$existing" ]; then "$existing" host delete > /dev/null 2>&1 || true; break; fi
  done
  # The host takes a moment to exit and release its files.
  for _ in $(seq 1 50); do
    if command -v powershell > /dev/null 2>&1; then
      powershell -NoProfile -Command "if (Get-Process bspeak -ErrorAction SilentlyContinue | Where-Object { \$_.Path -like '*\\.bspeak\\bin\\*' }) { exit 1 }" && break
    else
      pgrep -f "$bin/bspeak" > /dev/null || break
    fi
    sleep 0.2
  done
}

# A release install leaves a self-contained runtime (hostfxr.dll, coreclr.dll and the rest) that this
# framework-dependent build would try to start on, and fail. Remove the release's files first: the ones its
# manifest (bspeak.files) lists, or, for an install too old to have one, only the known .NET runtime files.
# Nothing else in the folder is touched, and the skill folder stays.
if [ -f "$bin/bspeak.release" ]; then
  echo "Removing the release install's files from $bin first ..."
  stop_host
  if [ -f "$bin/bspeak.files" ]; then
    while IFS= read -r f || [ -n "$f" ]; do
      f="${f%$'\r'}"
      case "$f" in "" | skill/* | /* | *..*) continue ;; esac
      rm -f "$bin/$f" || { echo "Could not remove $bin/$f; something keeps bspeak running." >&2; exit 1; }
    done < "$bin/bspeak.files"
    rm -f "$bin/bspeak.files"
  else
    for f in "$bin"/*; do
      case "$(basename "$f")" in
        *hostfxr.dll | *hostfxr.so | *hostfxr.dylib | *hostpolicy.* | *coreclr.* | *clrjit.* | *clrgc*.* | *mscordbi.* | *mscordaccore*.* | *mscorrc.* | \
        *System.*Native*.dll | *System.*Native*.so | *System.*Native*.dylib | System.Private.CoreLib.dll | createdump | createdump.exe)
          rm -f "$f" || { echo "Could not remove $f; something keeps bspeak running." >&2; exit 1; } ;;
      esac
    done
  fi
fi

echo "Publishing to $bin ..."
# Retry: an agent's wait loop can restart the host between stopping it and copying files.
for attempt in 1 2 3; do
  stop_host
  if dotnet publish "$repo/src/BSpeak.Cli" -c Release -o "$bin" --nologo -v quiet; then break; fi
  [ "$attempt" = 3 ] && { echo "Could not replace files in $bin; something keeps bspeak running." >&2; exit 1; }
  echo "Files were in use; retrying ..."
done

mkdir -p "$HOME/bin"
exe="$bin/bspeak"; [ -f "$bin/bspeak.exe" ] && exe="$bin/bspeak.exe"
cat > "$HOME/bin/bspeak" <<EOF
#!/usr/bin/env bash
exec "$exe" "\$@"
EOF
chmod +x "$HOME/bin/bspeak"
if [ -f "$bin/bspeak.exe" ]; then
  # For cmd and PowerShell.
  winexe="$(cygpath -w "$bin/bspeak.exe" 2>/dev/null || echo "$bin/bspeak.exe")"
  printf '@echo off\r\n"%s" %%*\r\n' "$winexe" > "$HOME/bin/bspeak.cmd"
fi

mkdir -p "$bin/skill" && cp -r "$repo/skills/b-speak" "$bin/skill/"
rm -f "$bin/bspeak.release"   # marks this copy as a source build: updates come from git, not releases
"$exe" skill install --claude > /dev/null

for asset in voices espeak runtimes; do
  [ -d "$bin/$asset" ] || { echo "Publish is missing $asset/; text to speech will not work." >&2; exit 1; }
done

echo "Installed. 'bspeak help' lists the commands; the Claude Code skill is b-speak."
case ":$PATH:" in *":$HOME/bin:"*) ;; *) echo "Add $HOME/bin to your PATH to use 'bspeak' directly." ;; esac
