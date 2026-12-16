<!--
Title: a Conventional Commit, <type>[(scope)][!]: <description>
  Types: feat, fix, perf, refactor, docs, test, build, ci, chore, revert, style
  Example: fix(update): keep the old build when the checksum fails
The title becomes the squash commit on main and a line in the public CHANGELOG.
Breaking change: add ! after the type (feat!: ...) or a "BREAKING CHANGE: <what breaks>" footer.
This description is public too and can end up in the release notes. See CONTRIBUTING.md.
-->

## What and why

Closes #



## Checklist

- [ ] The title follows the format above and reads well as a changelog line
- [ ] `dotnet test` passes, and `scripts/smoke.sh` for host or CLI changes
- [ ] Docs and the skill are updated if behavior changed
- [ ] Nothing here (title, description, commits) contains secrets, personal data, or recording or transcript content
