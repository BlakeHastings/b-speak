#!/usr/bin/env bash
# Tests scripts/check-pr-title.sh against titles that must pass and titles that must fail.
set -u
check="$(dirname "$0")/check-pr-title.sh"
fail=0
expect() {
  local want="$1" title="$2" got=0
  bash "$check" "$title" > /dev/null 2>&1 || got=1
  if [ "$want" = "$got" ]; then echo "ok   [$( [ "$want" = 0 ] && echo pass || echo fail )] $title"
  else echo "FAIL [wanted $( [ "$want" = 0 ] && echo pass || echo fail )] $title"; fail=1; fi
}
# Conventional titles pass.
expect 0 "feat: update channels, release-please and safe auto-update"
expect 0 "fix: keep the old build when the checksum fails"
expect 0 "fix(update): keep the old build when the checksum fails"
expect 0 "docs: explain the edge channel"
expect 0 "chore(deps): bump MinVer to 7.0.0"
expect 0 "feat!: rename the updates.check setting"
expect 0 "refactor(host)!: split HostApp"
expect 0 "perf: cache the update check"
expect 0 "revert: feat: let agents join a room over the network"
expect 0 "chore(main): release 0.3.0"
# Plain sentences and near misses fail.
expect 1 "Let agents on other machines join a room over the network"
expect 1 "Count the cut-offs hidden behind a filler Whisper dropped"
expect 1 "feat:missing space"
expect 1 "feat : space before colon"
expect 1 "Feat: capitalised type"
expect 1 "feature: unknown type"
expect 1 "feat(): empty scope"
expect 1 "feat(Update): capital scope"
expect 1 "feat: "
expect 1 "feat:  two spaces"
expect 1 "!feat: bang first"
expect 1 ""
exit $fail
