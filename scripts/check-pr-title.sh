#!/usr/bin/env bash
# Checks a pull request title against the Conventional Commit format in CONTRIBUTING.md.
# The title becomes the squash commit and a CHANGELOG line, so a title that does not parse silently drops out.
#   scripts/check-pr-title.sh "feat: let agents join a room over the network"
set -u
title="${1-}"
types='feat|fix|perf|refactor|docs|test|build|ci|chore|revert|style'
# type, optional (scope), optional ! for a breaking change, then ": " and a description that does not start with a space.
pattern="^($types)(\([a-z0-9._/-]+\))?!?: [^ ].*$"
if printf '%s' "$title" | grep -Eq "$pattern"; then
  echo "ok: $title"
  exit 0
fi
cat >&2 <<MSG
PR title does not follow the Conventional Commit format: "$title"

Use <type>[(scope)][!]: <description>, for example:
  feat: let agents join a room over the network
  fix(update): keep the old build when the checksum fails
  feat!: rename the updates.check setting

Types: ${types//|/, }. Add ! after the type (or a BREAKING CHANGE: footer) for a breaking change.
The title becomes the squash commit and a line in the public CHANGELOG.
See CONTRIBUTING.md: https://github.com/BlakeHastings/b-speak/blob/main/CONTRIBUTING.md
MSG
exit 1
