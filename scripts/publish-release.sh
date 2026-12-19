#!/usr/bin/env bash
# Publishes built archives plus SHA256SUMS as a GitHub release, without ever showing a half-uploaded one.
# Run by .github/workflows/release.yml; needs GH_TOKEN, GITHUB_REPOSITORY and the gh CLI.
#
#   scripts/publish-release.sh stable <vX.Y.Z> <sha> <dist dir>
#     The release release-please created as a draft (or a draft made here, for a tag pushed by hand) gets the
#     assets, then is published and marked latest.
#   scripts/publish-release.sh edge|nightly <tag> <sha> <dist dir> <version>
#     Replaces the rolling prerelease <tag> (normally the channel's name, "edge" or "nightly"). The new build is
#     uploaded to a draft, which only people with push access can see, so no install can find it while assets are
#     still uploading. Then the old release and its tag are deleted and the draft is published under <tag> in one
#     call, as a prerelease that is never "latest". Between the delete and the publish (well under a second) the tag answers 404, which an
#     install treats like being offline: it keeps what it has and asks again later. The release's
#     target_commitish is <sha>; the nightly run compares it with main's HEAD to skip when nothing changed.
set -euo pipefail

mode="$1"; tag="$2"; sha="$3"; dist="$4"; version="${5:-}"
repo="$GITHUB_REPOSITORY"

[ -f "$dist/SHA256SUMS" ] || { echo "$dist has no SHA256SUMS" >&2; exit 1; }

# Uploads every file in $dist to release $1, replacing an asset of the same name.
upload() {
  local id="$1" f name existing
  for f in "$dist"/*; do
    name="$(basename "$f")"
    existing=$(gh api "repos/$repo/releases/$id/assets" --paginate --jq ".[] | select(.name == \"$name\") | .id")
    [ -n "$existing" ] && gh api -X DELETE "repos/$repo/releases/assets/$existing"
    gh api -X POST "https://uploads.github.com/repos/$repo/releases/$id/assets?name=$name" \
      -H "Content-Type: application/octet-stream" --input "$f" --jq .name
  done
}

# The id of the release (draft or published) whose tag is $1, or nothing. Drafts only show up in the list.
release_id() {
  gh api "repos/$repo/releases" --paginate --jq ".[] | select(.tag_name == \"$1\") | .id" | head -n 1
}

case "$mode" in
  stable)
    case "$tag" in v[0-9]*) ;; *) echo "A stable release tag looks like v1.2.3, not '$tag'." >&2; exit 1 ;; esac
    id=$(release_id "$tag")
    if [ -z "$id" ]; then
      # A tag pushed by hand: there is no release-please draft, so make one with GitHub's generated notes.
      id=$(gh api -X POST "repos/$repo/releases" -f tag_name="$tag" -f target_commitish="$sha" \
        -f name="b-speak $tag" -F draft=true -F generate_release_notes=true --jq .id)
    fi
    upload "$id"
    gh api -X PATCH "repos/$repo/releases/$id" -F draft=false -F prerelease=false -f make_latest=true --jq .html_url
    ;;
  edge | nightly)
    case "$tag" in v*) echo "The $mode tag must not start with v: MinVer and release-please would read it as a version." >&2; exit 1 ;; esac
    [ -n "$version" ] || { echo "Pass the build's version." >&2; exit 1; }
    staging="$tag-staging-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-1}"
    # Drafts left by a run that was cancelled half way.
    for old in $(gh api "repos/$repo/releases" --paginate --jq ".[] | select(.draft and (.tag_name | startswith(\"$tag-staging-\"))) | .id"); do
      gh api -X DELETE "repos/$repo/releases/$old"
    done
    if [ "$mode" = edge ]; then when="It is rebuilt on every merge to main."; else when="It is rebuilt every night when main has changed."; fi
    notes="Rolling prerelease built from $sha on main, version $version. $when Installs follow it when \`updates.channel\` is \`$mode\`. What changed: https://github.com/$repo/commits/$sha"
    id=$(gh api -X POST "repos/$repo/releases" -f tag_name="$staging" -f target_commitish="$sha" \
      -f name="b-speak $tag $version" -f body="$notes" -F draft=true -F prerelease=true --jq .id)
    upload "$id"
    previous=$(gh api "repos/$repo/releases/tags/$tag" --jq .id 2> /dev/null || true)
    case "$previous" in "" | *[!0-9]*) previous= ;; esac
    [ -n "$previous" ] && gh api -X DELETE "repos/$repo/releases/$previous"
    gh api -X DELETE "repos/$repo/git/refs/tags/$tag" > /dev/null 2>&1 || true
    gh api -X PATCH "repos/$repo/releases/$id" -f tag_name="$tag" -f target_commitish="$sha" \
      -F draft=false -F prerelease=true -f make_latest=false --jq .html_url
    ;;
  *)
    echo "Usage: publish-release.sh stable <vX.Y.Z> <sha> <dist> | edge|nightly <tag> <sha> <dist> <version>" >&2
    exit 2
    ;;
esac
