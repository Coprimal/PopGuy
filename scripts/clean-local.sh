#!/usr/bin/env bash
#
# clean-local.sh — After a release, delete this Mac's orphan builds so old versions don't pile up.
#
# Refuses until vX.Y.Z (MARKETING_VERSION in the pbxproj) is fully out: the GitHub release is
# published, https://popguy.coprimal.dev/appcast.xml lists /vX.Y.Z/ and the tap's cask is X.Y.Z.
# Then it deletes:
#   - build/windows-release/<v> of every version but X.Y.Z (fetch-release.sh downloads one per release)
#   - build/appcast-archives/ (publish-appcast.sh rebuilds it from scratch on every run)
#   - build/export/dmg-stage, build/export/PopGuy.app and build/ship-*.log
#   - DerivedData/PopGuy-* folders whose WorkspacePath no longer exists (or with no info.plist)
# It keeps build/PopGuy.xcarchive (the shipped version's dSYMs), the X.Y.Z zip, DMG and notes in
# build/export/ (a re-run of publish-appcast.sh needs the zip), the main checkout's DerivedData
# (Xcode's Run and generate_appcast use it) and everything outside build/.
#
# Usage:
#   scripts/clean-local.sh
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

VERSION="$(grep -Eo 'MARKETING_VERSION = [^;]+;' macos/PopGuy.xcodeproj/project.pbxproj \
  | sed -E 's/MARKETING_VERSION = (.+);/\1/' | sort -u)"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "error: no single MARKETING_VERSION in the pbxproj" >&2; exit 1; }
TAG="v$VERSION"

# --- Gates: the release, the feed and the cask are all out -----------------
[[ "$(gh release view "$TAG" --repo Coprimal/PopGuy --json isDraft -q .isDraft 2>/dev/null)" == false ]] \
  || { echo "error: $TAG is not published on GitHub yet: its builds may still be needed" >&2; exit 1; }
# Capture before grep: with pipefail, grep -q closing the pipe early fails the writer.
FEED="$(curl -fsSL --max-time 20 https://popguy.coprimal.dev/appcast.xml)" && grep -qF "/$TAG/" <<<"$FEED" \
  || { echo "error: https://popguy.coprimal.dev/appcast.xml does not list $TAG yet" >&2; exit 1; }
CASK="$(gh api repos/Coprimal/homebrew-tap/contents/Casks/popguy.rb --jq .content | base64 -D)" \
  && grep -qF "version \"$VERSION\"" <<<"$CASK" \
  || { echo "error: the Homebrew cask is not at $VERSION yet" >&2; exit 1; }

# --- Delete ------------------------------------------------------------------
before="$(du -sk build 2>/dev/null | cut -f1)"
before="${before:-0}"

shopt -s nullglob
for entry in build/windows-release/* build/appcast-archives build/export/dmg-stage \
  build/export/PopGuy.app build/ship-*.log; do
  [[ "$entry" == "build/windows-release/$VERSION" || ! -e "$entry" ]] && continue
  echo "delete $entry ($(du -sh "$entry" | cut -f1))"
  rm -rf "$entry"
done

for dir in ~/Library/Developer/Xcode/DerivedData/PopGuy-*; do
  workspace="$(/usr/libexec/PlistBuddy -c "Print :WorkspacePath" "$dir/info.plist" 2>/dev/null || true)"
  [[ -n "$workspace" && -e "$workspace" ]] && continue
  echo "delete $dir (stale DerivedData of ${workspace:-an unknown workspace}, $(du -sh "$dir" | cut -f1))"
  rm -rf "$dir"
done
shopt -u nullglob

after="$(du -sk build 2>/dev/null | cut -f1)"
echo "build/: $((before / 1024)) MB → $((${after:-0} / 1024)) MB (kept build/windows-release/$VERSION, build/export, build/PopGuy.xcarchive)"
