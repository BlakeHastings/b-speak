# Contributing to b-speak

Thanks for helping. Build, test and run from a clone as [docs/development.md](docs/development.md) describes (`dotnet test`, `scripts/smoke.sh`, `scripts/install-from-source.sh`). This page is about how a change gets merged and becomes a release.

## How to contribute

1. **For anything bigger than a small fix, open an issue first** so we can agree on the approach before you spend time on it. Security problems go through [SECURITY.md](SECURITY.md), never a public issue.
2. **Fork, branch, change.** Keep one change per pull request. Add or update tests, and update the docs and the skill (`skills/b-speak`) if behavior changes.
3. **Check locally:** `dotnet test`, and `scripts/smoke.sh` for host or CLI changes. Anything a person sees in the terminal follows [docs/cli-style.md](docs/cli-style.md), and JSON output must not change.
4. **Open a pull request** with a Conventional Commit title (below). The PR template has a short checklist.

`main` is protected: nobody pushes to it directly. A pull request merges only when CI and the `pr-title` check pass and a maintainer has approved it, and only by squash merge. Workflows on a first-time contributor's pull request wait for a maintainer to approve the run.

## Pull request titles: Conventional Commits

Pull requests are squash-merged. The PR title becomes the commit title on main, and release-please turns those titles into [CHANGELOG.md](CHANGELOG.md), the release notes and the next version number. So every PR title must be a [Conventional Commit](https://www.conventionalcommits.org/en/v1.0.0/):

```
<type>[(scope)][!]: <description>
```

- **type** is one of the following. The `pr-title` check accepts no others.

  | Type | Use it for | In the changelog |
  |---|---|---|
  | `feat` | Something new a user can do or notice | Features |
  | `fix` | A bug fix | Bug Fixes |
  | `perf` | Faster or lighter, same behavior | Performance |
  | `revert` | Undoing an earlier change | Reverts |
  | `docs` | Documentation only | Documentation |
  | `refactor` | Code changes that change no behavior | hidden |
  | `test` | Tests only | hidden |
  | `build` | Build, packaging, dependencies | hidden |
  | `ci` | Workflows | hidden |
  | `chore` | Anything else that users won't notice | hidden |
  | `style` | Formatting | hidden |

- **scope** is optional, lowercase, in parentheses: `fix(update): ...`.
- **description** is lowercase-first, imperative, and says what changes for the user: `feat: let agents on other machines join a room over the network`.
- **Breaking changes**: put `!` after the type or scope (`feat!: rename updates.check`), or add a footer to the commit body that starts with `BREAKING CHANGE: ` and says what breaks and what to do about it.

The `pr-title` workflow (`.github/workflows/pr-title.yml`, running `scripts/check-pr-title.sh`) fails any PR whose title does not match. Without it, a plain title would silently drop out of the changelog. Fix the title and the check reruns.

## Semantic Versioning

Versions follow [Semantic Versioning](https://semver.org/). release-please picks the next version from the commit types since the last release:

- `fix` (and `perf`) bump the **patch**: 1.4.2 to 1.4.3.
- `feat` bumps the **minor**: 1.4.2 to 1.5.0.
- A breaking change bumps the **major**: 1.4.2 to 2.0.0.
- `docs`, `chore`, `refactor`, `test`, `build`, `ci` and `style` alone make no release.

**Before 1.0** (where b-speak is now), the config sets `bump-minor-pre-major: true` and `bump-patch-for-minor-pre-major: false`:

- A breaking change bumps the **minor**, not the major: 0.3.1 to 0.4.0. Version 1.0.0 is a deliberate choice, never an accident.
- A `feat` still bumps the **minor**: 0.3.1 to 0.4.0.
- A `fix` bumps the **patch**: 0.3.1 to 0.3.2.

The tag is the version. release-please tags `vX.Y.Z` (no component in the tag) and MinVer reads the same tag when the release is built; the release workflow fails if they disagree. Builds between releases are `X.Y.(Z+1)-alpha.0.N` and go out on the edge and nightly channels.

## Everything you write may end up public

PR titles, PR descriptions and commit messages can all end up in the public CHANGELOG.md and the GitHub release notes. That includes squash commit bodies, `BREAKING CHANGE:` footers, and `BEGIN_COMMIT_OVERRIDE` blocks in PR descriptions. Write them for the people who use b-speak. Never put secrets, tokens, personal data, or anything from a user's recordings or transcripts in them.

**Correcting a changelog entry.** Edit the merged PR's description and add a block like this; release-please uses it instead of the commit message the next time it updates the Release PR:

```
BEGIN_COMMIT_OVERRIDE
feat: let agents on other machines join a room over the network
fix: forget granted voices once a speech ends
END_COMMIT_OVERRIDE
```

Each line becomes its own changelog entry. The same block in a PR description before merging sets the entries up front, which is useful when one PR holds several changes.

Write the two marker words (`BEGIN_COMMIT_OVERRIDE` and `END_COMMIT_OVERRIDE`) only as the block's own first and last lines, and nowhere else in the PR description, not even in backticks. release-please takes everything from the first begin marker to the first end marker anywhere in the description, so a marker named in the prose turns that prose into one long commit message it can't parse, and every entry from the PR is dropped. In the prose, call it "a commit override block". This file can name the markers because release-please reads only PR descriptions; the PR template must not, since it is copied into every PR description.

## Merging and releasing

- **Merge method: squash merge, with the PR title as the commit title.** The repository allows squash merging only, uses the PR title as the default squash commit message, and deletes the branch after merge. The `main` ruleset requires a pull request, an approving review from a code owner ([.github/CODEOWNERS](.github/CODEOWNERS)), and passing `test` and `title` checks; it blocks force pushes and deleting the branch. Repository admins can bypass the review and checks on a pull request (needed for release-please's Release PR, whose checks GitHub does not run), but cannot push to `main` directly.
- b-speak has three channels, all published by `.github/workflows/release.yml` after the tests pass:
  - **edge**: every push to main (every merge) runs the tests, then release-please, then replaces the rolling `edge` prerelease with a build of that commit. Installs with `updates.channel` set to `edge` pick it up.
  - **nightly**: every night at 08:00 UTC the same workflow replaces the rolling `nightly` prerelease with a build of main. When the nightly release already points at main's HEAD it does nothing. Installs with `updates.channel` set to `nightly` pick it up.
  - **stable**: release-please keeps a Release PR (`chore(main): release X.Y.Z`) open, with the version and changelog it would publish. Merge it when you want a stable release; nothing merges it automatically. That tags `vX.Y.Z`, commits CHANGELOG.md, and the same run publishes the stable release with archives for every platform and `SHA256SUMS`, then publishes the same archives as `edge`, so edge is never behind stable.
  - Edge and nightly built from the same commit have the same version, so switching between them offers no update until a newer build ships.
  - To publish a rolling channel by hand, run the workflow (workflow_dispatch) on main and pick `edge` or `nightly` as its channel. To try the workflow from a branch, also give it a throwaway `edge-tag` (any name not starting with `v`), and delete that release and tag afterwards.
- Don't push `v*` tags or create releases by hand. release-please owns them.
