#!/usr/bin/env bash
#
# ship.sh — End-to-end local release of macOS + Windows + Linux as ONE version and ONE
# GitHub Release: tag → Windows build on CI ∥ Linux build in the Linux build VMs ∥ macOS
# build → sign → notarize → release → appcast → apt + Linux feed → Homebrew cask.
#
# Run this AFTER the version-bump commit (scripts/bump-version.sh X.Y.Z writes both
# apps' versions) and the `## [X.Y.Z]` sections of macos/CHANGELOG.md,
# windows/CHANGELOG.md and linux/CHANGELOG.md are pushed to main. No interactive prompts:
#   1. Checks: clean tree, pbxproj MARKETING_VERSION == App csproj <Version>, the three
#      changelog sections, branch main, tag vX.Y.Z not on this Mac or origin, then the
#      Linux leg's checks and lock (scripts/linux-leg.sh preflight, lock).
#   2. Creates the annotated tag vX.Y.Z at HEAD and pushes it, which starts
#      .github/workflows/windows-release.yml (Windows builds only on GitHub Actions), then
#      starts the Linux build in the background (linux-leg.sh start).
#   3. Builds, signs and notarizes the macOS zip + DMG (build-and-notarize.sh).
#   4. Waits for the Windows run and downloads its packages (windows/scripts/fetch-release.sh),
#      then waits for the Linux build and checks it (linux-leg.sh finish), and frees the Linux
#      lock at once (linux-leg.sh release: the build VMs stop).
#   5. Publishes one release, Latest, with every platform's assets and notes
#      (publish-release.sh --windows --linux), then the Sparkle appcast (publish-appcast.sh).
#   6. Publishes the .debs to apt and the Linux update feed (linux/scripts/release.sh --publish).
#   7. Writes the Homebrew cask to the tap Coprimal/homebrew-tap (publish-cask.sh).
# Any failure after step 2 prints how to undo the tag (and the release, once made), except
# steps 6 and 7, which run on a finished release and print only their re-run commands.
# A failure also ends the Linux leg: before the tag it is aborted; after the tag the build is
# waited for (its outputs are kept, nothing is published) and the Linux lock is released.
#
# --no-linux skips every Linux step (no Linux assets, apt or feed in this release) and writes
# OUT/release/vX.Y.Z.no-linux for clean-local.sh. linux-leg.sh exit 75 (Linux lock held, or
# another Linux VM runs) stops before the tag: wait (about 20 min) and re-run, or pass --no-linux.
#
# Prereqs (one-time):
#   - "Developer ID Application" cert in the login Keychain
#   - notarytool credential profile (default "apple-notary")
#   - Xcode 26+ selected (required for Icon Composer .icon)
#   - Metal Toolchain installed (Xcode → Settings → Components)
#   - gh CLI authenticated, with push rights on the Homebrew tap Coprimal/homebrew-tap (TAP_REPO)
#   - Linux: what scripts/linux-leg.sh preflight checks (SSD, build VMs, feed and apt keys, cloudflare)
#
# Usage:
#   scripts/ship.sh [--no-linux]
#
# Env: POPGUY_LINUX_OUT (OUT, default /Volumes/Thi2TB/vmpal-build/PopGuy; keep equal to linux-leg.sh).
#
set -euo pipefail

LINUX=true
case "$#:${1:-}" in
  0:) ;;
  1:--no-linux) LINUX=false ;;
  *) echo "usage: scripts/ship.sh [--no-linux]" >&2; exit 2 ;;
esac

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

# Everything that goes into either app or its release.
RELEASE_PATHS=(macos windows linux scripts appcast.xml LICENSE .github/workflows/windows-release.yml)

if [[ -n "$(git status --porcelain -- "${RELEASE_PATHS[@]}")" ]]; then
  echo "error: commit or remove working-tree changes before building a release" >&2
  exit 1
fi
release_sha="$(git rev-parse HEAD)"

# Derive version from the committed pbxproj
PBXPROJ="macos/PopGuy.xcodeproj/project.pbxproj"
VERSION="$(grep -Eo 'MARKETING_VERSION = [^;]+;' "$PBXPROJ" \
  | sed -E 's/MARKETING_VERSION = (.+);/\1/' | sort -u)"
[[ -n "$VERSION" ]] || { echo "error: no MARKETING_VERSION found in pbxproj" >&2; exit 1; }

# One product version: the Windows App csproj must carry the same one (bump-version.sh writes both).
CSPROJ="windows/src/PopGuy.App/PopGuy.App.csproj"
CSPROJ_VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$CSPROJ" | head -1)"
if [[ "$CSPROJ_VERSION" != "$VERSION" ]]; then
  echo "error: $CSPROJ <Version> is '$CSPROJ_VERSION', pbxproj MARKETING_VERSION is '$VERSION'." >&2
  echo "       run scripts/bump-version.sh $VERSION (or the new version) and commit." >&2
  exit 1
fi

# The three changelogs need the version's section (publish-release.sh composes the notes from them).
for changelog in macos/CHANGELOG.md windows/CHANGELOG.md linux/CHANGELOG.md; do
  if ! awk -v h="## [$VERSION]" 'index($0, h) == 1 { found = 1; exit } END { exit !found }' "$changelog"; then
    echo "error: $changelog has no '## [$VERSION]' section." >&2
    exit 1
  fi
done

BRANCH="$(git rev-parse --abbrev-ref HEAD)"
if [[ "$BRANCH" != "main" ]]; then
  echo "error: releases ship from 'main' (you are on '$BRANCH')." >&2
  exit 1
fi

TAG="v$VERSION"
if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null \
  || git ls-remote --exit-code --tags origin "$TAG" >/dev/null 2>&1; then
  echo "error: tag $TAG already exists. Bump the version." >&2
  exit 1
fi

gh auth status >/dev/null 2>&1 || { echo "error: gh is not authenticated — run 'gh auth login'." >&2; exit 1; }

# Step 6 (publish-cask.sh) commits to the Homebrew tap: check push rights now, before the tag push.
TAP_REPO="${TAP_REPO:-Coprimal/homebrew-tap}"
export TAP_REPO
[[ "$(gh api "repos/$TAP_REPO" --jq .permissions.push 2>/dev/null)" == "true" ]] \
  || { echo "error: gh has no push rights on the Homebrew tap $TAP_REPO (set TAP_REPO, or use an account that can push)." >&2; exit 1; }

ZIP="build/export/PopGuy-$VERSION.zip"
WINDOWS_DIR="build/windows-release/$VERSION"
LINUX_OUT="${POPGUY_LINUX_OUT:-/Volumes/Thi2TB/vmpal-build/PopGuy}"
LINUX_DIR="$LINUX_OUT/release/$TAG"
LINUX_LOG="$LINUX_OUT/logs/$TAG.linux-leg.log"
# One session for every linux-leg.sh call of this run: the Linux lock is held under it.
export POPGUY_SESSION="ship-$TAG"

echo "========================================"
if [[ "$LINUX" == true ]]; then
  echo "  Shipping PopGuy v$VERSION (macOS + Windows + Linux)"
else
  echo "  Shipping PopGuy v$VERSION (macOS + Windows, --no-linux)"
fi
echo "========================================"
echo

# After the tag push, any failure prints the undo. stage: tagged → published (the GitHub release
# exists) → appcast (only the Linux step is left).
# linux: locked (lock held, no build) → started (build running) → "" (lock released, or no Linux leg).
# On a failure the Linux leg ends here: a running build is waited for (outputs kept, nothing published;
# not on Ctrl-C), then abort kills what is left and releases the lock.
stage=""
linux=""
on_exit() {
  local status=$?
  if [[ "$status" != 0 && "$linux" == started && "$status" -le 128 ]]; then
    echo >&2
    echo "==> Waiting for the Linux build of $TAG to end, to keep its outputs (log $LINUX_LOG)" >&2
    if scripts/linux-leg.sh finish "$TAG" >&2 && scripts/linux-leg.sh release >&2; then
      linux=""
    fi
  fi
  if [[ "$status" != 0 && -n "$linux" ]]; then
    scripts/linux-leg.sh abort "$TAG" >&2 \
      || echo "error: the Linux leg was not ended; run: POPGUY_SESSION=$POPGUY_SESSION scripts/linux-leg.sh abort $TAG" >&2
  fi
  [[ "$status" != 0 && -n "$stage" ]] || return 0
  echo >&2
  if [[ "$stage" == appcast ]]; then
    echo "error: $TAG is released and the appcast is out, but the Linux step did not finish (apt" >&2
    echo "       publish, feed signing, feed commit/push, Pages deploy or feed check). Fix the cause," >&2
    echo "       then re-run it (safe to re-run), then the Homebrew cask:" >&2
    echo "         linux/scripts/release.sh --publish $TAG" >&2
    echo "         GH_REPO=Coprimal/PopGuy scripts/publish-cask.sh $VERSION" >&2
  elif [[ "$stage" == published ]]; then
    echo "error: $TAG is published, but the appcast step did not finish (appcast commit/push," >&2
    echo "       old-feed mirror sync, Pages deploy or feed check). Fix the issue, then re-run" >&2
    echo "       (safe to re-run):" >&2
    echo "         scripts/publish-appcast.sh $ZIP" >&2
    if [[ "$LINUX" == true ]]; then
      echo "       then the Linux step and the Homebrew cask, which did not run:" >&2
      echo "         linux/scripts/release.sh --publish $TAG" >&2
    else
      echo "       then the Homebrew cask, which did not run:" >&2
    fi
    echo "         GH_REPO=Coprimal/PopGuy scripts/publish-cask.sh $VERSION" >&2
    echo "       or undo the whole release:" >&2
    echo "         gh release delete $TAG --yes && git push origin :refs/tags/$TAG && git tag -d $TAG" >&2
  else
    echo "error: release of $TAG failed after the tag was pushed. Undo the tag:" >&2
    echo "         git push origin :refs/tags/$TAG && git tag -d $TAG" >&2
    echo "       (first 'gh release delete $TAG --yes' if publish-release.sh had created the release)" >&2
    if [[ "$LINUX" == true ]]; then
      echo "       Linux: nothing published; log $LINUX_LOG, outputs kept in $LINUX_DIR." >&2
    fi
  fi
}
trap on_exit EXIT

# Linux leg, before the tag: checks, then the Linux lock. Exit 75 = busy (wait and re-run), not a failure.
if [[ "$LINUX" == true ]]; then
  rm -f "$LINUX_OUT/release/$TAG.no-linux" # a stale marker of an earlier --no-linux try
  rc=0
  scripts/linux-leg.sh preflight || rc=$?
  if [[ "$rc" == 0 ]]; then
    scripts/linux-leg.sh lock "$TAG" || rc=$?
    [[ "$rc" != 0 ]] || linux=locked
  fi
  if [[ "$rc" == 75 ]]; then
    echo "error: the Linux build VMs are busy (Linux lock held, or another Linux VM runs). Nothing was" >&2
    echo "       tagged: wait and re-run, or pass --no-linux." >&2
    exit 75
  fi
  [[ "$rc" == 0 ]] || { echo "error: the Linux leg's checks failed (see above). Nothing was tagged." >&2; exit 1; }
else
  [[ -d "${LINUX_OUT%/*}" ]] \
    || { echo "error: ${LINUX_OUT%/*} not found: mount the SSD or set POPGUY_LINUX_OUT. Nothing was tagged." >&2; exit 1; }
  mkdir -p "$LINUX_OUT/release"
  : >"$LINUX_OUT/release/$TAG.no-linux"
  echo "==> --no-linux: every Linux step is skipped (marker $LINUX_OUT/release/$TAG.no-linux)"
fi

# Step 1 — Tag HEAD and push the tag: windows-release.yml builds Windows while this Mac builds macOS
git tag -a "$TAG" -m "PopGuy $VERSION"
if ! git push origin "$TAG"; then
  git tag -d "$TAG" >/dev/null
  echo "error: could not push $TAG; the local tag was deleted." >&2
  exit 1
fi
stage=tagged

# Linux leg: buildvm.sh all package of the tagged commit, in the background (start returns at once)
if [[ "$LINUX" == true ]]; then
  scripts/linux-leg.sh start "$TAG" "$release_sha"
  linux=started
fi

# Step 2 — Build, sign, notarize, DMG (~15-25 min; Keychain prompt → Always Allow)
scripts/build-and-notarize.sh

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain -- "${RELEASE_PATHS[@]}")" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 3 — Wait for the Windows run and download its packages
windows/scripts/fetch-release.sh "$TAG" "$WINDOWS_DIR"

# Then wait for the Linux build, check its 5 files, and free the Linux lock at once
if [[ "$LINUX" == true ]]; then
  linux=locked # a failed finish is not waited for again: on_exit aborts (kills what is left, frees the lock)
  scripts/linux-leg.sh finish "$TAG"
  linux=""
  # The packages are checked: a build VM that does not stop must not abort the release (the lock is freed anyway).
  scripts/linux-leg.sh release \
    || echo "warning: linux-leg.sh release failed (see above): check ~/.vmpal-locks/linux.lock and the build VMs" >&2
fi

# Step 4 — GitHub Release on the pushed tag (zip + DMG + Windows and Linux packages, every platform's notes)
if [[ "$LINUX" == true ]]; then
  scripts/publish-release.sh --yes --windows "$WINDOWS_DIR" --linux "$LINUX_DIR" "$ZIP"
else
  scripts/publish-release.sh --yes --windows "$WINDOWS_DIR" "$ZIP"
fi
stage=published

# Step 5 — Generate + commit + push appcast (leaves main clean and pushed for step 6)
scripts/publish-appcast.sh "$ZIP"
stage=appcast

# Step 6 — apt + Linux update feed, before the cask: a cask failure never leaves the Linux assets
# without apt or a feed
if [[ "$LINUX" == true ]]; then
  linux/scripts/release.sh --publish "$TAG"
fi
stage=""

# Step 7 — Homebrew cask in the tap. The release is complete by now, so a failure here never undoes it.
GH_REPO=Coprimal/PopGuy scripts/publish-cask.sh "$VERSION" \
  || { echo "error: $TAG is released and the appcast is out, but the Homebrew cask was not updated." >&2
       echo "       fix the cause, then run: GH_REPO=Coprimal/PopGuy scripts/publish-cask.sh $VERSION" >&2; exit 1; }

echo
echo "========================================"
echo "  PopGuy v$VERSION shipped!"
echo "  GitHub : https://github.com/Coprimal/PopGuy/releases/tag/v$VERSION"
echo "  Appcast: https://popguy.coprimal.dev/appcast.xml (old builds read it through the feed mirror)"
echo "  Brew   : brew install --cask coprimal/tap/popguy"
if [[ "$LINUX" == true ]]; then
  echo "  Linux: published (AppImage + .deb, x64 + arm64, apt)"
else
  echo "  Linux: skipped (--no-linux)"
fi
echo "========================================"
