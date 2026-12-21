#!/usr/bin/env bash
#
# clean-local.sh — After a release, delete this Mac's orphan builds so old versions don't pile up.
#
# Refuses until vX.Y.Z (MARKETING_VERSION in the pbxproj) is fully out: the GitHub release is
# published, https://popguy.coprimal.dev/appcast.xml lists /vX.Y.Z/, the tap's cask is X.Y.Z and the
# release has the 5 Linux assets (not checked when vX.Y.Z predates Linux, or when ship.sh --no-linux
# wrote OUT/release/vX.Y.Z.no-linux).
# Then it deletes:
#   - build/windows-release/<v> of every version but X.Y.Z (fetch-release.sh downloads one per release)
#   - build/appcast-archives/ (publish-appcast.sh rebuilds it from scratch on every run)
#   - build/export/dmg-stage, build/export/PopGuy.app and build/ship-*.log
#   - DerivedData/PopGuy-* folders whose WorkspacePath no longer exists (or with no info.plist)
#   - OUT/release/v<older> (and their .no-linux markers), every OUT/release/test-* and OUT/publish
#     (OUT = the Linux build outputs on the SSD, /Volumes/Thi2TB/vmpal-build/PopGuy)
#   - the build output of both Linux build VMs (buildvm.sh <arm64|amd64> clean), only when the
#     Linux lock is free; the lock is taken as session clean-vX.Y.Z and released on exit
# It keeps build/PopGuy.xcarchive (the shipped version's dSYMs), the X.Y.Z zip, DMG and notes in
# build/export/ (a re-run of publish-appcast.sh needs the zip), the main checkout's DerivedData
# (Xcode's Run and generate_appcast use it), OUT/release/vX.Y.Z (a re-run of
# linux/scripts/release.sh --publish needs it) and everything outside build/ and OUT.
#
# Usage:
#   scripts/clean-local.sh
#
# POPGUY_LINUX_OUT overrides OUT (same as linux/scripts/release.sh). It does not reach buildvm.sh or
# vmlock.sh: the VM step always uses the real Linux lock and build VMs.
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

VERSION="$(grep -Eo 'MARKETING_VERSION = [^;]+;' macos/PopGuy.xcodeproj/project.pbxproj \
  | sed -E 's/MARKETING_VERSION = (.+);/\1/' | sort -u)"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "error: no single MARKETING_VERSION in the pbxproj" >&2; exit 1; }
TAG="v$VERSION"
OUT="${POPGUY_LINUX_OUT:-/Volumes/Thi2TB/vmpal-build/PopGuy}" # keep equal to linux/scripts/buildvm.sh
LINUX_ASSETS=(PopGuy-linux-x86_64.AppImage PopGuy-linux-aarch64.AppImage
  PopGuy-linux-amd64.deb PopGuy-linux-arm64.deb SHA256SUMS-linux.txt)

# --- Gates: the release, the feed and the cask are all out -----------------
[[ "$(gh release view "$TAG" --repo Coprimal/PopGuy --json isDraft -q .isDraft 2>/dev/null)" == false ]] \
  || { echo "error: $TAG is not published on GitHub yet: its builds may still be needed" >&2; exit 1; }
# Capture before grep: with pipefail, grep -q closing the pipe early fails the writer.
FEED="$(curl -fsSL --max-time 20 https://popguy.coprimal.dev/appcast.xml)" && grep -qF "/$TAG/" <<<"$FEED" \
  || { echo "error: https://popguy.coprimal.dev/appcast.xml does not list $TAG yet" >&2; exit 1; }
CASK="$(gh api repos/Coprimal/homebrew-tap/contents/Casks/popguy.rb --jq .content | base64 -D)" \
  && grep -qF "version \"$VERSION\"" <<<"$CASK" \
  || { echo "error: the Homebrew cask is not at $VERSION yet" >&2; exit 1; }
# Linux: a tag predates Linux when its tree has no linux/scripts/release.sh (the release leg came
# with it). An unknown tag is an error, so the gate never passes by accident.
git rev-parse -q --verify "refs/tags/$TAG" >/dev/null \
  || { echo "error: no tag $TAG on this Mac (git fetch --tags first)" >&2; exit 1; }
if ! git cat-file -e "$TAG:linux/scripts/release.sh" 2>/dev/null; then
  echo "linux: $TAG predates Linux, no Linux assets expected"
elif [[ -e "$OUT/release/$TAG.no-linux" ]]; then
  echo "linux: $TAG shipped with --no-linux ($OUT/release/$TAG.no-linux), no Linux assets expected"
else
  ASSETS="$(gh release view "$TAG" --repo Coprimal/PopGuy --json assets -q '.assets[].name')" \
    || { echo "error: gh release view $TAG failed" >&2; exit 1; }
  for asset in "${LINUX_ASSETS[@]}"; do
    grep -qFx "$asset" <<<"$ASSETS" \
      || { echo "error: $TAG has no $asset yet: its Linux builds may still be needed" >&2; exit 1; }
  done
fi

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

# --- Linux outputs on the SSD ------------------------------------------------
# older <x.y.z>: true when x.y.z is lower than VERSION.
older() {
  local a b i
  IFS=. read -r -a a <<<"$1"
  IFS=. read -r -a b <<<"$VERSION"
  for i in 0 1 2; do
    if ((a[i] != b[i])); then ((a[i] < b[i])); return; fi
  done
  return 1
}

if [[ -d "$OUT" ]]; then
  before="$(du -sk "$OUT" 2>/dev/null | cut -f1)"
  shopt -s nullglob
  for entry in "$OUT"/release/v* "$OUT"/release/test-* "$OUT/publish"; do
    [[ -e "$entry" ]] || continue
    name="${entry##*/}"
    if [[ "$name" == v* ]]; then
      version="${name#v}"
      version="${version%.no-linux}"
      [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || continue
      older "$version" || continue
    fi
    echo "delete $entry ($(du -sh "$entry" | cut -f1))"
    rm -rf "$entry"
  done
  shopt -u nullglob
  after="$(du -sk "$OUT" 2>/dev/null | cut -f1)"
  echo "$OUT: $((${before:-0} / 1024)) MB → $((${after:-0} / 1024)) MB (kept release/$TAG)"
else
  echo "linux: $OUT is not there (SSD not mounted?), Linux outputs and build VMs not cleaned"
  exit 0
fi

# --- Linux build VMs ---------------------------------------------------------
# One lock for both arches: buildvm.sh reuses it (same session), and vmlock.sh switch stops the
# arm64 VM before it starts the amd64 one. Exit 75 (lock held) or 76 (a Linux VM runs outside any
# lock) skips the VMs; that is not a failure.
export POPGUY_SESSION="clean-$TAG"
vm_failed=0
rc=0
linux/scripts/vmlock.sh acquire "clean-local.sh $TAG" || rc=$?
if ((rc == 75)); then
  echo "linux: the Linux lock is held, build VMs not cleaned (re-run scripts/clean-local.sh later)"
elif ((rc != 0)); then
  echo "warning: linux/scripts/vmlock.sh acquire exited $rc, build VMs not cleaned" >&2
  vm_failed=1
else
  trap 'linux/scripts/vmlock.sh release || true' EXIT
  for arch in arm64 amd64; do
    rc=0
    linux/scripts/buildvm.sh "$arch" clean || rc=$?
    if ((rc == 75 || rc == 76)); then
      echo "linux: buildvm.sh $arch clean exited $rc (the Linux VMs are busy), build VMs not cleaned"
      break
    elif ((rc != 0)); then
      echo "warning: buildvm.sh $arch clean exited $rc" >&2
      vm_failed=1
    fi
  done
fi
exit "$vm_failed"
