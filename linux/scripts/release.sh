#!/usr/bin/env bash
# Checks and publishes the Linux packages of a release, on the release Mac.
#
#   release.sh --check <vX.Y.Z> [--dir <dir>]   read-only, offline check of the five files in <dir> (default
#                                               $OUT/release/<vX.Y.Z>; a relative <dir> is the caller's)
#   release.sh --publish <vX.Y.Z> [--republish] the Linux step of scripts/ship.sh, once the release is published with
#                                               the five Linux assets (publish-release.sh --linux): check the files
#                                               against the release, publish the two .debs to the apt repository
#                                               (apt-publish.sh), then render, sign and commit the update feed on main,
#                                               push it, and wait until the website serves it
#
# The five files are those of "buildvm.sh all package": PopGuy-linux-{x86_64,aarch64}.AppImage,
# PopGuy-linux-{amd64,arm64}.deb and SHA256SUMS-linux.txt. The check wants exactly them, the four hashes in
# SHA256SUMS-linux.txt, each AppImage's ELF machine, and each .deb's Package, Architecture and Version. It reads the
# files as data and never runs them.
#
# --publish never uploads a release asset. It copies the five files into a private folder on the internal disk (the SSD
# is mounted without ownership, so any account could swap them there), and the copies must be what the published
# release has: every asset there, with the copy's sha256 as its digest. apt and the feed are made from these copies.
# The feed is committed only signed by sign-feed.sh, never over a newer one, and the two feed files go back to their
# committed state when signing fails. Idempotent: re-run it to finish, also after a failed push or a slow website.
#
# --publish refuses, before anything is written, a version whose feed was on main before and is not any more: it was
# pulled, or a newer release replaced it. --republish publishes it all the same.
#
# The apt step runs before the feed, so the feed is committed only once apt has the version too; when it fails, the
# feed is untouched and a re-run finishes. Its seed mode (the first Linux release) is apt-publish.sh's own.
#
# POPGUY_LINUX_OUT overrides $OUT, POPGUY_FEED_WAIT the seconds to wait for the website (default 1200) and
# POPGUY_FEED_POLL the seconds between two looks (default 20).
#
# Exit codes: 1 a check or a step failed (the reason is on stderr), 2 usage.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
GH_REPO="Coprimal/PopGuy"
OUT="${POPGUY_LINUX_OUT:-/Volumes/Thi2TB/vmpal-build/PopGuy}" # keep equal to buildvm.sh
FEED="linux/update-feed.json"
SIG="$FEED.sig"
FEED_URI="https://popguy.coprimal.dev/$FEED"
UPDATE_FEED="linux/src/PopGuy.Linux.Core/Update/UpdateFeed.cs"
CSPROJ="windows/src/PopGuy.App/PopGuy.App.csproj"
PBXPROJ="macos/PopGuy.xcodeproj/project.pbxproj"
SUMS="SHA256SUMS-linux.txt"
FEED_WAIT="${POPGUY_FEED_WAIT:-1200}"
FEED_POLL="${POPGUY_FEED_POLL:-20}"
PYTHON=/usr/bin/python3
TAR=/usr/bin/tar # bsdtar: reads a .deb (ar) and its control.tar.*

USAGE="usage: linux/scripts/release.sh --check vX.Y.Z [--dir DIR]
       linux/scripts/release.sh --publish vX.Y.Z [--republish]
  --check      read-only check of the five Linux files of vX.Y.Z in DIR (default $OUT/release/vX.Y.Z)
  --publish    check them against the published release vX.Y.Z, publish the .debs to the apt repository
               (linux/scripts/apt-publish.sh), then sign, commit and push $FEED on main and wait for $FEED_URI
  --republish  publish a version whose feed was pulled from main (or replaced by a newer one)
exit codes: 1 a check or a step failed, 2 usage"

usage() { echo "$USAGE" >&2; exit 2; }
die() { echo "error: $*" >&2; exit 1; }

# --- arguments -------------------------------------------------------------------------------------

MODE=""
TAG=""
DIR=""
REPUBLISH=false
while (( $# > 0 )); do
  case "$1" in
    --check|--publish) [[ -z "$MODE" && $# -gt 1 ]] || usage; MODE="${1#--}"; TAG="$2"; shift ;;
    --dir) [[ $# -gt 1 && -n "$2" ]] || usage; DIR="$2"; shift ;;
    --republish) REPUBLISH=true ;;
    -h|--help) echo "$USAGE"; exit 0 ;;
    *) usage ;;
  esac
  shift
done
[[ -n "$MODE" ]] || usage
[[ -z "$DIR" || "$MODE" == check ]] || usage # --publish takes the files of buildvm.sh only
[[ "$REPUBLISH" == false || "$MODE" == publish ]] || usage
[[ "$TAG" =~ ^v(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "error: '$TAG' is not a release tag vX.Y.Z" >&2; exit 2; }
[[ "$FEED_WAIT" =~ ^[0-9]+$ && "$FEED_POLL" =~ ^[0-9]+$ ]] || { echo "error: POPGUY_FEED_WAIT and POPGUY_FEED_POLL are seconds" >&2; exit 2; }
VERSION="${TAG#v}"
DIR="${DIR:-$OUT/release/$TAG}"
[[ "$DIR" == /* ]] || DIR="$PWD/$DIR"
FILES=(PopGuy-linux-x86_64.AppImage PopGuy-linux-aarch64.AppImage PopGuy-linux-amd64.deb PopGuy-linux-arm64.deb "$SUMS")
REBUILD="scripts/linux-leg.sh start $TAG <sha> && scripts/linux-leg.sh finish $TAG"

cd "$REPO_ROOT"

# --- the check of the files ------------------------------------------------------------------------

# Arguments: the folder, the two AppImages (x86_64, aarch64), the two .debs, the checksum file. Prints every problem;
# when there is none, prints "name sha256 size" of the five files.
read -r -d '' CHECK_PY <<'PY' || true
import hashlib
import os
import re
import struct
import sys

out, x64, arm64, deb_x64, deb_arm64, sums_name = sys.argv[1:]
packages = [x64, arm64, deb_x64, deb_arm64]
problems = []

present = set(os.listdir(out)) - {".DS_Store"}
expected = {*packages, sums_name}
problems += [f"{name} is missing" for name in sorted(expected - present)]
problems += [f"{name} is not a release file" for name in sorted(present - expected)]
for name in sorted(expected & present):
    path = os.path.join(out, name)
    if os.path.islink(path) or not os.path.isfile(path):
        problems.append(f"{name} is not a regular file")
if problems:
    sys.exit("\n".join(f"error: {problem}" for problem in problems))

sums = {}
with open(os.path.join(out, sums_name), "rb") as file:
    data = file.read()
digests = {sums_name: (hashlib.sha256(data).hexdigest(), len(data))}
for line in data.decode("utf-8", "replace").splitlines():
    match = re.fullmatch(r"([0-9a-f]{64}) [ *](\S+)", line)
    if not match or match[2] in sums or match[2] not in packages:
        problems.append(f"{sums_name}: unexpected line {line!r}")
    else:
        sums[match[2]] = match[1]
for name in packages:
    digest, size = hashlib.sha256(), 0
    with open(os.path.join(out, name), "rb") as file:
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
            size += len(chunk)
    digests[name] = (digest.hexdigest(), size)
    if name not in sums:
        problems.append(f"{sums_name} has no line for {name}")
    elif sums[name] != digest.hexdigest():
        problems.append(f"{name}: its sha256 is {digest.hexdigest()}, {sums_name} says {sums[name]}")

machines = {62: "x86_64", 183: "aarch64"}
for name, machine in ((x64, "x86_64"), (arm64, "aarch64")):
    with open(os.path.join(out, name), "rb") as file:
        header = file.read(20)
    # 64-bit little-endian ELF, then the AppImage type 2 mark.
    if len(header) < 20 or header[:6] != b"\x7fELF\x02\x01" or header[8:11] != b"AI\x02":
        problems.append(f"{name} is not a 64-bit AppImage")
        continue
    number = struct.unpack_from("<H", header, 18)[0]
    if machines.get(number) != machine:
        problems.append(f"{name} is built for {machines.get(number, f'ELF machine {number}')}, not {machine}")

if problems:
    sys.exit("\n".join(f"error: {problem}" for problem in problems))
for name in [*packages, sums_name]:
    print(name, *digests[name])
PY

# check_files <dir>: prints every problem; fails unless <dir> holds exactly the five right files. Sets HASHES
# (name=sha256) and SIZES, in the order of FILES.
HASHES=()
SIZES=()
check_files() {
  local rc=0 deb arch control found listing name sha size
  [[ -d "$1" ]] || { echo "error: $1 is not a folder" >&2; return 1; }
  listing="$("$PYTHON" -I -c "$CHECK_PY" "$1" "${FILES[@]}")" || return 1
  HASHES=()
  SIZES=()
  while read -r name sha size; do
    HASHES+=("$name=$sha")
    SIZES+=("$size")
  done <<<"$listing"
  for arch in amd64 arm64; do
    deb="PopGuy-linux-$arch.deb"
    control="$("$TAR" -xOf "$1/$deb" 'control.tar*' | "$TAR" -xOf - ./control)" \
      || { echo "error: $deb: cannot read its control file" >&2; rc=1; continue; }
    found="$(sed -n 's/^Package: *//p' <<<"$control")"
    [[ "$found" == popguy ]] || { echo "error: $deb is the package '$found', not popguy" >&2; rc=1; }
    found="$(sed -n 's/^Architecture: *//p' <<<"$control")"
    [[ "$found" == "$arch" ]] || { echo "error: $deb is built for '$found', not $arch" >&2; rc=1; }
    found="$(sed -n 's/^Version: *//p' <<<"$control")"
    [[ "$found" == "$VERSION" ]] || { echo "error: $deb has the version '$found', not $VERSION" >&2; rc=1; }
  done
  return "$rc"
}

# --- --publish: the published release and the feed -------------------------------------------------

# The release's assets (stdin: gh release view --json assets) against name=sha256 arguments: fails unless the release
# has each of them with that digest ("sha256:<hex>").
read -r -d '' ASSETS_PY <<'PY' || true
import json
import sys

assets = {a.get("name"): a for a in json.load(sys.stdin).get("assets") or []}
missing, bad = [], []
for arg in sys.argv[1:]:
    name, digest = arg.split("=", 1)
    if name not in assets:
        missing.append(name)
    elif assets[name].get("digest") != f"sha256:{digest}":
        bad.append(name)
problems = []
if missing:
    problems.append(f"the release lacks {', '.join(missing)} (publish-release.sh --linux uploads them)")
if bad:
    problems.append(f"the release's {', '.join(bad)} differ from the local files (or have no digest yet)")
if problems:
    sys.exit("\n".join(f"error: {problem}" for problem in problems))
PY

# Writes the feed (schema v1, UpdateFeed.cs) to stdout. Arguments: the version, build, pub_date, the repository, then
# name=sha256 and the size of the two AppImages. The same release always gives the same bytes.
read -r -d '' RENDER_PY <<'PY' || true
import json
import re
import sys

version, build, pub_date, repo, x64, x64_size, arm64, arm64_size = sys.argv[1:]
if not re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", pub_date):
    sys.exit(f"error: the release's publishedAt {pub_date!r} is not a UTC time")

def asset(entry, size):
    name, digest = entry.split("=", 1)
    return {"url": f"https://github.com/{repo}/releases/download/v{version}/{name}", "sha256": digest, "size": int(size)}

feed = {"version": version, "build": int(build), "pub_date": pub_date,
        "notes_url": f"https://github.com/{repo}/releases/tag/v{version}",
        "assets": {"x86_64": asset(x64, x64_size), "aarch64": asset(arm64, arm64_size)}}
sys.stdout.buffer.write((json.dumps(feed, indent=2) + "\n").encode("utf-8"))
PY

# The committed feed (stdin; empty when there is none) against the version argv[1]: prints "none", or "older", "same"
# or "newer" and the feed's version. Fails when it cannot be read.
read -r -d '' FEED_PY <<'PY' || true
import json
import re
import sys

data = sys.stdin.buffer.read()
if not data.strip():
    print("none -")
    sys.exit(0)
try:
    current = json.loads(data)["version"]
    if not re.fullmatch(r"\d+\.\d+\.\d+", current):
        raise ValueError(f"version {current!r}")
except (ValueError, KeyError, TypeError) as error:
    sys.exit(f"error: the committed feed cannot be read: {error}")
mine, theirs = ([int(part) for part in version.split(".")] for version in (sys.argv[1], current))
print("older" if theirs < mine else "same" if theirs == mine else "newer", current)
PY

# Reads origin's URL from the config (not "git remote get-url", which applies url.*.insteadOf rewrites).
check_origin() {
  local url
  url="$(git config --get remote.origin.url 2>/dev/null || true)"
  [[ "$url" =~ ^(https://github\.com/|git@github\.com:|ssh://git@github\.com/)Coprimal/PopGuy(\.git)?/?$ ]] \
    || die "origin is '${url:-unset}', expected github.com/$GH_REPO."
}

# Fetches main; fails unless HEAD is origin/main, or origin/main plus this release's feed commit (an earlier push failed).
check_main() {
  local head main
  git fetch -q origin main || die "git fetch origin main failed"
  head="$(git rev-parse HEAD)"
  main="$(git rev-parse origin/main)"
  [[ "$head" != "$main" ]] || return 0
  if [[ "$(git log -1 --format='%P %s' HEAD)" == "$main $COMMIT_SUBJECT" \
    && "$(git diff --name-only "$main" "$head")" == "$FEED"$'\n'"$SIG" ]]; then
    return 0
  fi
  die "HEAD ${head:0:7} is not origin/main ${main:0:7}: pull (git pull --rebase origin main) or push first, then re-run $RERUN"
}

# Sets SHA to the commit of the tag TAG on origin (the peeled line of an annotated tag, else the tag's own line).
SHA=""
resolve_tag_sha() {
  local refs
  refs="$(git ls-remote --tags origin "refs/tags/$TAG" "refs/tags/$TAG^{}")" || die "git ls-remote origin failed"
  [[ -n "$refs" ]] || die "tag $TAG is not on origin."
  SHA="$(awk -v ref="refs/tags/$TAG^{}" '$2 == ref { print $1 }' <<<"$refs")"
  [[ -n "$SHA" ]] || SHA="$(awk -v ref="refs/tags/$TAG" '$2 == ref { print $1 }' <<<"$refs")"
}

# Compares main's feed with VERSION: sets FEED_STATE (none, older, same or newer) and FEED_VERSION. Without --republish,
# fails when main had this release's feed and has it no more: publishing it again would offer a pulled update again.
# HEAD, not origin/main: an unpushed feed commit of this release is no pull.
FEED_STATE=""
FEED_VERSION=""
check_feed() {
  local state subjects
  state="$({ git show "HEAD:$FEED" 2>/dev/null || true; } | "$PYTHON" -I -c "$FEED_PY" "$VERSION")" \
    || die "cannot read the version of main's $FEED (see above): fix it, then re-run $RERUN"
  read -r FEED_STATE FEED_VERSION <<<"$state"
  [[ "$FEED_STATE" != same && "$REPUBLISH" == false ]] || return 0
  subjects="$(git log --full-history --format=%s origin/main -- "$FEED")" || die "git log of $FEED failed"
  if grep -qxF -- "$COMMIT_SUBJECT" <<<"$subjects"; then
    die "the Linux update $TAG was published before, and main's $FEED is not $VERSION any more ($FEED_STATE: $FEED_VERSION):
       it was pulled, or a newer release replaced it. It was not signed again.
       Ship a fixed, higher version; to publish $TAG again on purpose, add --republish"
  fi
}

# Fails with "<what> (see above)..." unless the release has every copied file with its sha256.
check_release() {
  local what="$1" assets
  assets="$(gh release view "$TAG" --repo "$GH_REPO" --json assets)" || die "gh release view $TAG failed; re-run $RERUN"
  "$PYTHON" -I -c "$ASSETS_PY" "${HASHES[@]}" <<<"$assets" \
    || die "$what (see above): check the assets of the release, then re-run $RERUN"
}

# Puts the two feed files back to HEAD's state (deletes them when HEAD has none).
restore_feed() {
  local file
  for file in "$FEED" "$SIG"; do
    if git cat-file -e "HEAD:$file" 2>/dev/null; then
      git checkout -q HEAD -- "$file"
    else
      git rm -q --cached --ignore-unmatch -- "$file"
      rm -f "$file"
    fi
  done
}

# copy_files: copies the five files of DIR into COPY, a new owner-only folder on the internal disk (not the caller's
# TMPDIR, which could be on another disk), then checks the copies: HASHES and SIZES are theirs from then on.
COPY=""
copy_files() {
  local temp name need=0 size free
  temp="$(getconf DARWIN_USER_TEMP_DIR)" || die "no temporary folder on the internal disk"
  for size in "${SIZES[@]}"; do need=$((need + size)); done
  free="$(df -kP "$temp" | awk 'NR == 2 { print $4 }')"
  [[ "$free" =~ ^[0-9]+$ ]] || die "cannot read the free space of $temp"
  # 100 MB more, so that the copy does not fill the disk.
  (( free * 1024 >= need + 100000000 )) \
    || die "not enough room in $temp for a copy of the files: $((need / 1000000 + 100)) MB needed, $((free * 1024 / 1000000)) MB free. Nothing was published"
  COPY="$(mktemp -d "${temp%/}/linux-release.XXXXXX")" || die "cannot make a folder in $temp"
  chmod 700 "$COPY"
  for name in "${FILES[@]}"; do
    cp "$DIR/$name" "$COPY/$name" || die "cannot copy $DIR/$name: nothing was published"
  done
  check_files "$COPY" || die "the copies of the files in $DIR are not the release files of $TAG (see above): nothing was published"
}

# verify_sig <feed> <sig> <base64 public key>: CryptoKit, because macOS's own openssl (LibreSSL) has no Ed25519.
verify_sig() {
  xcrun swift - "$3" "$1" "$2" <<'SWIFT' 2>/dev/null
import CryptoKit
import Foundation

let args = CommandLine.arguments
let key = try Curve25519.Signing.PublicKey(rawRepresentation: Data(base64Encoded: args[1]) ?? Data())
let feed = try Data(contentsOf: URL(fileURLWithPath: args[2]))
let text = try String(contentsOfFile: args[3], encoding: .utf8).trimmingCharacters(in: .newlines)
exit(key.isValidSignature(Data(base64Encoded: text) ?? Data(), for: feed) ? 0 : 1)
SWIFT
}

# fetch_url <url> <file>: prints the HTTP status (000 when curl failed).
fetch_url() {
  curl -sS --proto '=https' --tlsv1.2 --max-time 60 -H 'Cache-Control: no-cache' -o "$2" -w '%{http_code}' "$1" 2>/dev/null \
    || echo 000
}

# Waits until FEED_URI serves version VERSION with a .sig that verifies with HEAD's ProductionPublicKey.
wait_live() {
  local key deadline now code live
  key="$(git show "HEAD:$UPDATE_FEED" | sed -n 's/.* ProductionPublicKey = "\([A-Za-z0-9+/]\{43\}=\)";$/\1/p')"
  [[ ${#key} -eq 44 ]] || die "no ProductionPublicKey in $UPDATE_FEED of HEAD"
  live="$(mktemp -d "${TMPDIR:-/tmp}/linux-feed.XXXXXX")"
  LIVE_DIR="$live"
  deadline=$(( $(date +%s) + FEED_WAIT ))
  echo "==> Waiting for $FEED_URI to serve $VERSION (up to ${FEED_WAIT}s)"
  while :; do
    # A new query string each time: the website's cache serves a feed for some minutes.
    now="$(date +%s)"
    code="$(fetch_url "$FEED_URI?t=$now" "$live/feed.json")"
    if [[ $code == 200 ]] && "$PYTHON" -I -c 'import json, sys; sys.exit(json.load(open(sys.argv[1]))["version"] != sys.argv[2])' \
      "$live/feed.json" "$VERSION" 2>/dev/null; then
      code="$(fetch_url "$FEED_URI.sig?t=$now" "$live/feed.json.sig")"
      if [[ $code == 200 ]] && verify_sig "$live/feed.json" "$live/feed.json.sig" "$key"; then
        echo "==> $FEED_URI serves $VERSION, and its .sig verifies with ProductionPublicKey"
        return 0
      fi
    fi
    (( $(date +%s) + FEED_POLL <= deadline )) \
      || die "$FEED_URI does not serve $VERSION with a verifying .sig after ${FEED_WAIT}s: the feed is committed and pushed;
       check the Pages deploy of main, then re-run $RERUN"
    sleep "$FEED_POLL"
  done
}

LIVE_DIR=""
RENDERED=""
RESTORE=false
cleanup() {
  # A failed removal must not end the trap (set -e) before the feed is restored.
  [[ -z "$COPY" ]] || rm -rf "${COPY:?}" || echo "warning: could not delete $COPY" >&2
  [[ -z "$LIVE_DIR" ]] || rm -rf "${LIVE_DIR:?}" || true
  [[ -z "$RENDERED" ]] || rm -f "$RENDERED" || true
  [[ "$RESTORE" == false ]] || restore_feed || echo "warning: $FEED and $SIG are not as committed: git status" >&2
}

publish() {
  local dirty state published build name
  RERUN="linux/scripts/release.sh --publish $TAG"
  [[ "$REPUBLISH" == false ]] || RERUN="$RERUN --republish"
  COMMIT_SUBJECT="chore(release): linux feed $TAG"
  for name in gh git curl; do
    command -v "$name" >/dev/null 2>&1 || die "$name not found"
  done

  # Guards. Nothing but fetches happens before the apt step.
  [[ "$(git rev-parse --abbrev-ref HEAD)" == main ]] \
    || die "--publish runs on 'main' (you are on '$(git rev-parse --abbrev-ref HEAD)'): it commits the feed there."
  # The same check as sign-feed.sh, before anything is published.
  dirty="$(git status --porcelain --untracked-files=normal -- ":!$FEED" ":!$SIG")" || die "git status failed"
  if [[ -n "$dirty" ]]; then
    echo "error: the checkout has uncommitted or untracked files (sign-feed.sh refuses them; commit, stash or remove them):" >&2
    printf '%s\n' "$dirty" | sed 's/^/  /' >&2
    exit 1
  fi
  gh auth status >/dev/null 2>&1 || die "gh is not authenticated - run 'gh auth login'."
  check_origin
  check_main
  check_feed
  resolve_tag_sha
  state="$(gh release view "$TAG" --repo "$GH_REPO" --json isDraft,publishedAt -q '"\(.isDraft) \(.publishedAt)"' 2>/dev/null || true)"
  published="${state#false }"
  [[ "$state" == "false "* ]] \
    || die "the GitHub release $TAG does not exist or is not published yet (publish-release.sh creates it)."
  git cat-file -e "$SHA^{commit}" 2>/dev/null || git fetch -q origin "refs/tags/$TAG" \
    || die "cannot fetch the commit of $TAG"
  git merge-base --is-ancestor "$SHA" origin/main || die "the commit $SHA of $TAG is not on origin/main."
  git cat-file -e "$SHA:linux/scripts/buildvm.sh" 2>/dev/null || die "$TAG has no Linux app: nothing to publish."
  [[ "$(git show "$SHA:$CSPROJ" | sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' | head -n 1)" == "$VERSION" ]] \
    || die "$CSPROJ of $TAG does not have the version $VERSION."
  build="$(git show "$SHA:$PBXPROJ" | sed -n 's/.*CURRENT_PROJECT_VERSION = \([0-9][0-9]*\);.*/\1/p' | sort -n | tail -n 1)"
  [[ "$build" =~ ^[1-9][0-9]{0,8}$ ]] || die "$PBXPROJ of $TAG has the build '$build', not a positive number."

  trap cleanup EXIT
  # A signal ends the script through the EXIT trap, once the running command is done.
  trap 'exit 1' HUP INT TERM
  echo "==> Checking the Linux files in $DIR"
  check_files "$DIR" || die "the files in $DIR are not the release files of $TAG (see above): nothing was published.
       Build them again: $REBUILD"
  copy_files
  check_release "the published release $TAG does not have these Linux files"

  # The apt repository, before the feed: a failure leaves the feed as it is.
  echo "==> Publishing the .debs of $TAG to the apt repository"
  linux/scripts/apt-publish.sh "$TAG" "$COPY" \
    || die "the .debs are not published to the apt repository (see above); the feed is untouched: fix the cause, then re-run $RERUN"

  # The feed on main (the Pages deploy serves it at $FEED_URI).
  check_main
  check_feed
  RENDERED="$(mktemp "${TMPDIR:-/tmp}/update-feed.XXXXXX")"
  "$PYTHON" -I -c "$RENDER_PY" "$VERSION" "$build" "$published" "$GH_REPO" "${HASHES[0]}" "${SIZES[0]}" "${HASHES[1]}" \
    "${SIZES[1]}" >"$RENDERED" || die "cannot render $FEED (see above): fix it, then re-run $RERUN"
  # Never roll the feed back: publishing an older tag after a newer one leaves main's feed as it is.
  if [[ "$FEED_STATE" == newer ]]; then
    echo "==> main's $FEED already has $FEED_VERSION (newer than $VERSION): not committing the feed"
    echo "Done. $TAG is in the apt repository; the feed stays at $FEED_VERSION"
    return 0
  elif [[ "$FEED_STATE" == same ]] && git show "HEAD:$FEED" | cmp -s - "$RENDERED" && git cat-file -e "HEAD:$SIG" 2>/dev/null; then
    echo "==> main's $FEED already has $VERSION: not committing the feed"
  else
    # The last look before the key: the signed hashes must be those of the bytes on GitHub.
    check_release "$FEED is not signed"
    echo "==> Signing $FEED ($VERSION)"
    RESTORE=true
    cat "$RENDERED" >"$FEED"
    linux/scripts/sign-feed.sh && [[ -s "$SIG" ]] \
      || die "$FEED is not signed, so it was not committed; apt has $TAG: fix the cause, then re-run $RERUN"
    echo "==> Committing $FEED and its signature on main"
    git add -- "$FEED" "$SIG"
    git commit -q -m "$COMMIT_SUBJECT" -- "$FEED" "$SIG" || die "git commit failed; re-run $RERUN"
    RESTORE=false
  fi
  if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
    git push origin main || die "git push origin main failed; the feed commit is on your local main: re-run $RERUN
       (when main moved on GitHub: git pull --rebase origin main first)"
  fi
  wait_live

  echo
  echo "Done. Linux $TAG is published -> https://github.com/$GH_REPO/releases/tag/$TAG"
  echo "  apt   : https://apt.coprimal.dev/popguy"
  echo "  feed  : $FEED_URI"
}

case "$MODE" in
  check)
    echo "==> Checking the Linux files of $TAG in $DIR (read-only)"
    check_files "$DIR" || die "the files in $DIR are not the release files of $TAG (see above)"
    echo "OK: $TAG checked in $DIR"
    ;;
  publish) publish ;;
esac
