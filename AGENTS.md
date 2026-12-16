# Notes for coding agents

Repo conventions for agents working on b-speak. The full standard is in [CONTRIBUTING.md](CONTRIBUTING.md); architecture is in [docs/architecture.md](docs/architecture.md).

1. **PR titles are Conventional Commits**: `<type>[(scope)][!]: <description>`, with type one of `feat`, `fix`, `perf`, `refactor`, `docs`, `test`, `build`, `ci`, `chore`, `revert`, `style`. PRs are squash-merged, so the title becomes the commit on main. The `pr-title` check fails any other title.
2. **The type sets the version** (Semantic Versioning, through release-please): `fix` bumps the patch, `feat` the minor, a breaking change (`!` after the type, or a `BREAKING CHANGE:` footer) the major. Before 1.0, a breaking change bumps the minor instead.
3. **Everything you write is public changelog material**: PR titles, PR descriptions and commit messages, including squash commit bodies, `BREAKING CHANGE:` footers and `BEGIN_COMMIT_OVERRIDE` blocks, can all appear in CHANGELOG.md and the release notes. Write them for users. Never include secrets, personal data, or anything from a user's recordings or transcripts.
4. **Anything a person sees in the terminal** (help, the welcome, `room tui`, progress) follows [docs/cli-style.md](docs/cli-style.md); JSON and `bspeak brief get` never change.

Don't push `v*` tags or create releases; release-please and `.github/workflows/release.yml` do that.
