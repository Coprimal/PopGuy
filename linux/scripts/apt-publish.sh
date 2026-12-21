#!/usr/bin/env bash
# Publishes the PopGuy .debs of a release to the signed apt repository https://apt.coprimal.dev/popguy (the R2 bucket
# coprimal-apt shared by the Coprimal apps, prefix popguy/), on the release Mac. linux/scripts/release.sh --publish runs
# it; by hand it dry-runs a release folder and pulls a release from the repository.
#
#   apt-publish.sh [--dry-run] <vX.Y.Z> <dir>     publish PopGuy-linux-{amd64,arm64}.deb of <dir> (checked against its
#                                                 SHA256SUMS-linux.txt) as pool/main/p/popguy/popguy_X.Y.Z_<arch>.deb;
#                                                 the index keeps the newest POPGUY_APT_KEEP versions per arch, and the
#                                                 pool .debs it no longer lists are deleted
#   apt-publish.sh [--dry-run] --withdraw <vX.Y.Z>
#                                                 drop vX.Y.Z from the index and delete its .debs (apt never downgrades
#                                                 the copies already installed)
#   apt-publish.sh --check-live                   exit 0 only when the live InRelease answers 200 and verifies with
#                                                 HEAD's keyring, and popguy/popguy-archive-keyring.pgp and
#                                                 popguy/popguy.sources (the install commands of README.md) are HEAD's
#                                                 linux/packaging/deb/ files
#
# --dry-run reads (the bucket listing, the live index) and builds the index in a temp folder, then prints what it would
# upload and delete: it never signs (no Keychain), uploads or deletes.
#
# POPGUY_APT_KEEP: 1 or 2 versions kept per arch (default 2: the bucket's 1 GB cap is shared with the other apps).
#
# Seed mode (automatic, never a flag): when the bucket holds no popguy/ key, or the live dists/stable/InRelease answers
# 404, there is no live index to check: the index is built from scratch with this release only. A bucket that holds
# popguy/dists/stable/InRelease while the public one answers 404 is refused (the edge serves another bucket?).
#
# A publish:
#   0. hashes the two .debs in <dir> against its SHA256SUMS-linux.txt;
#   1. lists the bucket (cloudflare r2 objects list, never HTTP probes of pool/ or by-hash/ URLs, whose 404 the edge
#      could cache). Unless in seed mode, fetches the live dists/stable/InRelease: it must be one clearsigned block and
#      nothing else, and verify with gpgv against HEAD's linux/packaging/deb/popguy-archive-keyring.pgp (exported with
#      git show); only the signed text is used. The live Packages of each arch is fetched by-hash;
#   2. asks apt_index.py decide: "published" only prunes, "newer-live" skips, "differs" refuses;
#   3. a pool .deb already in the bucket must have the etag (MD5) of the local file, or nothing is uploaded;
#   4. builds the index with apt_index.py, outside the checkout, signs it with sign-apt.sh, refuses when the bucket would
#      hold more than 1 GB, then uploads: the new .debs (their etags checked after), the by-hash files, Packages and
#      Packages.gz, the install files (HEAD's keyring and sources file, when the bucket lacks them or has others),
#      Release, Release.gpg and InRelease last, so apt sees the new index only once all it names is there;
#   5. fetches the public InRelease again: it must be the one uploaded (dists/ is never cached at the edge);
#   6. prunes: deletes the pool .debs under popguy/pool/ that the index does not keep (never a by-hash file). A key
#      that is gone already ([10007]) counts as deleted.
# Idempotent: re-run it after any failure. Until InRelease is uploaded, apt still sees the previous index, whose files
# are all still there.
#
# Tools: curl and cloudflare (on PATH), gpgv, /usr/bin/python3, and linux/scripts/{apt_index.py,sign-apt.sh} next to
# this script. The test (linux/scripts/release.test.sh) puts stubs of curl and cloudflare first on PATH, and a fake
# sign-apt.sh in its temp repository: no variable of this script changes a tool.
#
# Exit codes: 0 published, already published, skipped (a newer version is live) or dry run; 1 refused or failed (the
# reason is on stderr); 2 usage.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(dirname "$(dirname "$SCRIPT_DIR")")"
BUCKET=coprimal-apt
PREFIX=popguy # the repository root in the bucket: a fixed contract
BASE_URL="https://apt.coprimal.dev/$PREFIX"
KEYRING=linux/packaging/deb/popguy-archive-keyring.pgp
INSTALL_FILES=(popguy-archive-keyring.pgp popguy.sources) # linux/packaging/deb/<name> -> popguy/<name>
PYTHON=/usr/bin/python3
CAP=1000000000 # bytes in the whole bucket after the upload
PAGE=1000      # objects per list call
ARCHES=(amd64 arm64)
DEB_RE='^pool/main/p/popguy/popguy_(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}_(amd64|arm64)\.deb$'
KEEP_VERSIONS="${POPGUY_APT_KEEP:-2}"

USAGE="usage: linux/scripts/apt-publish.sh [--dry-run] vX.Y.Z DIR
       linux/scripts/apt-publish.sh [--dry-run] --withdraw vX.Y.Z
       linux/scripts/apt-publish.sh --check-live
  vX.Y.Z DIR    publish PopGuy-linux-{amd64,arm64}.deb of DIR (checked against its SHA256SUMS-linux.txt) to $BASE_URL
  --withdraw    drop vX.Y.Z from the index and delete its .debs
  --check-live  exit 0 only when the live InRelease answers 200 and verifies with HEAD's keyring, and the served
                keyring and sources file are HEAD's
  --dry-run     read and build only: print what would be uploaded and deleted (no signing, no upload, no delete)
  POPGUY_APT_KEEP=1|2  versions kept per arch (default 2)
exit codes: 0 done, skipped or dry run, 1 refused or failed, 2 usage"

usage() { echo "$USAGE" >&2; exit 2; }

fail() {
  echo "apt-publish: error: $*" >&2
  echo "apt-publish: fix the cause, then re-run the command that ran this (it is idempotent)" >&2
  exit 1
}

# --- arguments -------------------------------------------------------------------------------------

MODE=""
TAG=""
DIR=""
DRY_RUN=false
if [[ ${1:-} == --dry-run ]]; then
  DRY_RUN=true
  shift
fi
case "${1:-}" in
  --check-live) [[ $# -eq 1 && $DRY_RUN == false ]] || usage; MODE=check-live ;;
  --withdraw) [[ $# -eq 2 ]] || usage; MODE=withdraw; TAG="$2" ;;
  -h|--help) echo "$USAGE"; exit 0 ;;
  -*|"") usage ;;
  *) [[ $# -eq 2 && -n $2 ]] || usage; MODE=publish; TAG="$1"; DIR="$2" ;;
esac
if [[ $MODE != check-live ]]; then
  [[ $TAG =~ ^v(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "error: '$TAG' is not a release tag vX.Y.Z" >&2; exit 2; }
fi
[[ $KEEP_VERSIONS == 1 || $KEEP_VERSIONS == 2 ]] || { echo "error: POPGUY_APT_KEEP is '$KEEP_VERSIONS', not 1 or 2" >&2; exit 2; }
VERSION="${TAG#v}"
[[ -z $DIR || $DIR == /* ]] || DIR="$PWD/$DIR"
[[ $DIR == / ]] || DIR="${DIR%/}" # apt_index.py joins it with the .deb names

for tool in curl cloudflare gpgv git; do
  command -v "$tool" >/dev/null 2>&1 || fail "$tool not found"
done

# --- helpers ---------------------------------------------------------------------------------------

# Owner-only, on the internal disk, outside the checkout (sign-apt.sh refuses a checkout with untracked files).
# Short: gpgv's home is in there.
WORK=""
cleanup() { [[ -z $WORK ]] || rm -rf "${WORK:?}" || echo "warning: could not delete $WORK" >&2; }
make_work() {
  local temp
  temp="$(getconf DARWIN_USER_TEMP_DIR)" || fail "no temporary folder on the internal disk"
  WORK="$(mktemp -d "${temp%/}/ap.XXXXXX")" || fail "cannot make a folder in $temp"
  trap cleanup EXIT
  # A signal ends the script through the EXIT trap, once the running command is done.
  trap 'exit 1' HUP INT TERM
  chmod 700 "$WORK"
  mkdir -m 700 "$WORK/gnupg" "$WORK/live"
  # HEAD's keyring, never the working tree's: a changed or untracked keyring is never trusted.
  git -C "$REPO_ROOT" show "HEAD:$KEYRING" >"$WORK/keyring.pgp" 2>/dev/null && [[ -s $WORK/keyring.pgp ]] ||
    fail "no $KEYRING at HEAD"
}

# fetch <url> <file>: sets HTTP_CODE to 200 or 404; fails on any other answer (a timeout, 403, 5xx, ...), so that an
# unreachable repository is never taken for an empty one.
HTTP_CODE=""
fetch() {
  HTTP_CODE="$(curl -sS --proto '=https' --tlsv1.2 --max-time 120 --retry 2 -o "$2" -w '%{http_code}' "$1")" ||
    fail "cannot fetch $1 (curl failed)"
  [[ $HTTP_CODE == 200 || $HTTP_CODE == 404 ]] || fail "$1 answered HTTP $HTTP_CODE"
}

# The raw InRelease must be exactly one clearsigned block: gpgv ignores text outside it, which apt then may read.
check_framing() {
  local file="$1"
  [[ $(head -n 1 "$file") == "-----BEGIN PGP SIGNED MESSAGE-----" &&
    $(tail -n 1 "$file") == "-----END PGP SIGNATURE-----" &&
    $(tail -c 1 "$file" | od -An -tx1 | tr -d ' ') == 0a &&
    $(grep -c -- '-----BEGIN PGP' "$file") == 2 &&
    $(grep -c -- '-----BEGIN PGP SIGNED MESSAGE-----' "$file") == 1 &&
    $(grep -c -- '-----BEGIN PGP SIGNATURE-----' "$file") == 1 &&
    $(grep -c -- '-----END PGP' "$file") == 1 ]] ||
    fail "the live InRelease is not exactly one clearsigned block (text outside the signature, or more than one block): refused"
}

# Fetches and verifies the live InRelease: sets LIVE to "missing" (404) or "ok"; then WORK/live/Release is its signed
# text, never the raw file.
LIVE=""
verify_inrelease() {
  local raw="$WORK/live/InRelease"
  fetch "$BASE_URL/dists/stable/InRelease" "$raw"
  if [[ $HTTP_CODE == 404 ]]; then
    LIVE=missing
    return
  fi
  check_framing "$raw"
  # An empty home of its own: never the user's trustedkeys.
  GNUPGHOME="$WORK/gnupg" gpgv --quiet --keyring "$WORK/keyring.pgp" --output "$WORK/live/Release" "$raw" \
    2>"$WORK/gpgv.log" || {
    cat "$WORK/gpgv.log" >&2
    rm -f "$WORK/live/Release"
    fail "the live InRelease does not verify with $KEYRING of HEAD: refused"
  }
  LIVE=ok
}

# Fetches the live Packages of each arch by-hash (the hash comes from the verified text, so the URL exists) into
# WORK/live/Packages-<arch>; apt_index.py checks it against that text too. Sets LIVE_ARGS for apt_index.py.
LIVE_ARGS=()
fetch_packages() {
  local arch lines hash size file
  LIVE_ARGS=(--release "$WORK/live/Release")
  for arch in "${ARCHES[@]}"; do
    lines="$(awk -v name="main/binary-$arch/Packages" '$3 == name { print $1, $2 }' "$WORK/live/Release")"
    read -r hash size <<<"$lines"
    [[ $lines != *$'\n'* && $hash =~ ^[0-9a-f]{64}$ && $size =~ ^[0-9]+$ ]] ||
      fail "the live Release has no single SHA256 line for main/binary-$arch/Packages: refused"
    file="$WORK/live/Packages-$arch"
    fetch "$BASE_URL/dists/stable/main/binary-$arch/by-hash/SHA256/$hash" "$file"
    [[ $HTTP_CODE == 200 ]] || fail "the live Packages of $arch (by-hash $hash) answered $HTTP_CODE"
    [[ $(shasum -a 256 <"$file" | cut -d' ' -f1) == "$hash" ]] ||
      fail "the live Packages of $arch is not the one the live Release lists: refused"
    LIVE_ARGS+=(--live-packages "$arch=$file")
  done
}

# A page of cloudflare r2 objects list (stdin, a JSON array) after the key argv[2]: prints "key<TAB>size<TAB>etag"
# lines, the etag lowercase without quotes. Fails on any other shape, or a key outside the prefix argv[1].
read -r -d '' LIST_PY <<'PY' || true
import json
import re
import sys

prefix, after = sys.argv[1:]
try:
    page = json.load(sys.stdin)
except ValueError as error:
    sys.exit(f"error: the object list is not JSON: {error}")
if not isinstance(page, list):
    sys.exit("error: the object list is not a JSON array")
for item in page:
    key, size, etag = (item.get(name) if isinstance(item, dict) else None for name in ("key", "size", "etag"))
    if not isinstance(key, str) or not re.fullmatch(r"[!-~]+", key) or not key.startswith(prefix) or key <= after:
        sys.exit(f"error: unexpected key in the object list: {key!r}")
    if not isinstance(size, int) or isinstance(size, bool) or size < 0:
        sys.exit(f"error: unexpected size of {key} in the object list: {size!r}")
    etag = etag.strip('"').lower() if isinstance(etag, str) else ""
    print(f"{key}\t{size}\t{etag or '-'}")
PY

# list_objects <prefix, may be empty> <file>: writes every object of the bucket under the prefix to <file>, as
# "key<TAB>size<TAB>etag" lines. Pages with --start-after until a page is empty: the CLI prints no cursor.
list_objects() {
  local after="" page args
  : >"$2"
  while :; do
    args=(r2 objects list --bucket-name "$BUCKET" --per-page "$PAGE")
    [[ -z $1 ]] || args+=(--prefix "$1")
    [[ -z $after ]] || args+=(--start-after "$after")
    page="$(cloudflare "${args[@]}" </dev/null)" ||
      fail "cloudflare r2 objects list failed (logged out? cloudflare auth whoami; ! cloudflare auth login)"
    page="$("$PYTHON" -I -c "$LIST_PY" "$1" "$after" <<<"$page")" ||
      fail "unexpected answer of cloudflare r2 objects list (see above)"
    [[ -n $page ]] || break
    printf '%s\n' "$page" >>"$2"
    after="$(tail -n 1 <<<"$page" | cut -f 1)"
  done
}

# etag_of <key relative to popguy/> <listing file>: prints its etag, or nothing when the listing lacks it.
etag_of() { awk -F '\t' -v key="$PREFIX/$1" '$1 == key { print $3 }' "$2"; }

# put <file> <key relative to popguy/> <content type>
put() {
  echo "    $PREFIX/$2"
  cloudflare r2 objects put "$PREFIX/$2" --bucket-name "$BUCKET" --file "$1" --content-type "$3" </dev/null >/dev/null ||
    fail "the upload of $PREFIX/$2 failed; apt still sees the previous index until InRelease is uploaded"
}

# delete <key relative to popguy/>: a key that is gone already ([10007]) counts as deleted.
delete() {
  local out rc=0
  out="$(cloudflare r2 objects delete "$PREFIX/$1" --bucket-name "$BUCKET" -f </dev/null 2>&1)" || rc=$?
  ((rc == 0)) || grep -qF '[10007]' <<<"$out" || { printf '%s\n' "$out" >&2; fail "cannot delete $PREFIX/$1"; }
}

# Deletes the pool .debs of the bucket that are not in KEEP (keys relative to popguy/, one per line). Only once the
# index that no longer lists them is live. A dry run prints them only.
KEEP=""
prune() {
  local key rel
  [[ -n $KEEP ]] || fail "the index keeps no .deb: not pruning"
  list_objects "$PREFIX/pool/" "$WORK/pool.tsv"
  while IFS=$'\t' read -r key _; do
    rel="${key#"$PREFIX"/}"
    if [[ ! $rel =~ $DEB_RE ]]; then
      echo "warning: $key is not a pool .deb of PopGuy: left as it is" >&2
    elif ! grep -qxF -- "$rel" <<<"$KEEP"; then
      if [[ $DRY_RUN == true ]]; then
        echo "    would delete $key"
      else
        echo "==> Pruning $key"
        delete "$rel"
      fi
    fi
  done <"$WORK/pool.tsv"
}

# Checks OUT/upload-list.txt of apt_index.py: known kinds and keys, files in OUT or DIR. Prints the total size.
check_upload_list() {
  local kind path key total=0
  while IFS=$'\t' read -r kind path key; do
    case "$kind" in
      deb) [[ -n $DIR && $key =~ $DEB_RE && $path == "$DIR/PopGuy-linux-${BASH_REMATCH[4]}.deb" ]] ;;
      by-hash) [[ $path == "$WORK/out/$key" && $key =~ ^dists/stable/main/binary-(amd64|arm64)/by-hash/SHA256/[0-9a-f]{64}$ ]] ;;
      index) [[ $path == "$WORK/out/$key" && $key =~ ^dists/stable/main/binary-(amd64|arm64)/Packages(\.gz)?$ ]] ;;
      *) false ;;
    esac || fail "unexpected line in the upload list of apt_index.py: $kind $path $key"
    [[ -f $path && ! -L $path ]] || fail "$path is not a file"
    total=$((total + $(stat -f %z "$path")))
  done <"$WORK/out/upload-list.txt"
  echo "$total"
}

# The install files that differ from HEAD's (or are missing) in the listing WORK/all.tsv: sets INSTALL_PUTS to their
# names, with HEAD's copies in WORK/install/<name>. A missing file at HEAD is an error: the .deb ships both.
INSTALL_PUTS=()
plan_install_files() {
  local name md5
  mkdir -p "$WORK/install"
  for name in "${INSTALL_FILES[@]}"; do
    git -C "$REPO_ROOT" show "HEAD:linux/packaging/deb/$name" >"$WORK/install/$name" 2>/dev/null &&
      [[ -s $WORK/install/$name ]] || fail "no linux/packaging/deb/$name at HEAD"
    md5="$(md5 -q "$WORK/install/$name")"
    [[ $(etag_of "$name" "$WORK/all.tsv") == "$md5" ]] || INSTALL_PUTS+=("$name")
  done
}

# Checks the upload list and the 1 GB cap against the listing WORK/all.tsv. Prints the total.
check_cap() {
  local stable="$WORK/out/dists/stable" total name
  total="$(check_upload_list)" || exit 1
  total=$((total + $(awk -F '\t' '{ sum += $2 } END { printf "%d", sum }' "$WORK/all.tsv")))
  for name in Release Release.gpg InRelease; do
    [[ ! -f $stable/$name ]] || total=$((total + $(stat -f %z "$stable/$name")))
  done
  for name in ${INSTALL_PUTS[@]+"${INSTALL_PUTS[@]}"}; do
    total=$((total + $(stat -f %z "$WORK/install/$name")))
  done
  ((total <= CAP)) || fail "the bucket $BUCKET would hold $((total / 1000000)) MB, above the cap of $((CAP / 1000000)) MB: nothing was uploaded"
  echo "$total"
}

# Signs OUT/dists/stable, then checks the upload list and the cap. Nothing is uploaded yet.
sign_and_check() {
  local stable="$WORK/out/dists/stable" name
  "$SCRIPT_DIR/sign-apt.sh" "$stable" || fail "sign-apt.sh did not sign the index (see above): nothing was uploaded"
  for name in Release Release.gpg InRelease; do
    [[ -s $stable/$name ]] || fail "no $stable/$name after signing: nothing was uploaded"
  done
  check_cap >/dev/null
}

# A dry run: prints the upload plan and the bucket total, then the prune plan. Nothing is signed or written.
dry_run_report() {
  local kind path key total
  total="$(check_cap)"
  echo "==> Dry run: would upload to $BUCKET/$PREFIX"
  while IFS=$'\t' read -r kind path key; do
    if [[ $kind == deb ]] && grep -qxF -- "$key" <<<"$SKIP_DEBS"; then
      echo "    $PREFIX/$key (already there)"
    else
      echo "    $PREFIX/$key ($(stat -f %z "$path") bytes)"
    fi
  done <"$WORK/out/upload-list.txt"
  for key in ${INSTALL_PUTS[@]+"${INSTALL_PUTS[@]}"}; do
    echo "    $PREFIX/$key"
  done
  echo "    $PREFIX/dists/stable/Release, Release.gpg, InRelease (signed by sign-apt.sh)"
  echo "==> Dry run: the bucket would hold at most $((total / 1000000)) MB (cap $((CAP / 1000000)) MB)"
  echo "==> Dry run: pool .debs that would be deleted (POPGUY_APT_KEEP=$KEEP_VERSIONS)"
  prune
}

# Uploads in the fixed order: .debs (those of SKIP_DEBS aside), by-hash files, Packages and Packages.gz, the install
# files of INSTALL_PUTS, Release, Release.gpg, InRelease last. The .debs' etags must be their MD5 before any index file
# goes up.
SKIP_DEBS=""
upload() {
  local stable="$WORK/out/dists/stable" kind path key i name
  echo "==> Uploading to $BUCKET/$PREFIX"
  while IFS=$'\t' read -r kind path key; do
    [[ $kind == deb ]] || continue
    if grep -qxF -- "$key" <<<"$SKIP_DEBS"; then
      echo "    $PREFIX/$key (already there)"
    else
      put "$path" "$key" application/vnd.debian.binary-package
    fi
  done <"$WORK/out/upload-list.txt"
  if ((${#DEB_KEYS[@]} > 0)); then
    list_objects "$PREFIX/pool/" "$WORK/pool.tsv"
    for i in "${!DEB_KEYS[@]}"; do
      [[ $(etag_of "${DEB_KEYS[i]}" "$WORK/pool.tsv") == "${DEB_MD5S[i]}" ]] ||
        fail "$PREFIX/${DEB_KEYS[i]} in the bucket is not the local file (its etag is not the MD5): the index was not uploaded"
    done
  fi
  while IFS=$'\t' read -r kind path key; do
    if [[ $kind == by-hash ]]; then
      put "$path" "$key" application/octet-stream
    fi
  done <"$WORK/out/upload-list.txt"
  while IFS=$'\t' read -r kind path key; do
    if [[ $kind == index && $key == *.gz ]]; then
      put "$path" "$key" application/gzip
    elif [[ $kind == index ]]; then
      put "$path" "$key" text/plain
    fi
  done <"$WORK/out/upload-list.txt"
  for name in ${INSTALL_PUTS[@]+"${INSTALL_PUTS[@]}"}; do
    if [[ $name == *.pgp ]]; then
      put "$WORK/install/$name" "$name" application/pgp-keys
    else
      put "$WORK/install/$name" "$name" text/plain
    fi
  done
  put "$stable/Release" dists/stable/Release text/plain
  put "$stable/Release.gpg" dists/stable/Release.gpg application/pgp-signature
  put "$stable/InRelease" dists/stable/InRelease text/plain

  # dists/ is never cached at the edge: the public InRelease is the uploaded one at once.
  fetch "$BASE_URL/dists/stable/InRelease" "$WORK/public-InRelease"
  if [[ $HTTP_CODE != 200 ]] || ! cmp -s "$WORK/public-InRelease" "$stable/InRelease"; then
    fail "the public $BASE_URL/dists/stable/InRelease is not the one just uploaded"
  fi
}

# Reads the verdict of apt_index.py (stdout argv) into VERDICT and KEEP.
VERDICT=""
read_verdict() {
  VERDICT="$(head -n 1 <<<"$1")"
  KEEP="$(sed -n 's/^keep //p' <<<"$1")"
}

# Lists the whole bucket into WORK/all.tsv, then reads the live index unless in seed mode: no popguy/ key in the
# bucket, or the live InRelease answers 404. Sets LIVE (ok or missing) and LIVE_ARGS.
read_live() {
  echo "==> Listing $BUCKET"
  list_objects "" "$WORK/all.tsv"
  if ! awk -F '\t' -v p="$PREFIX/" 'index($1, p) == 1 { found = 1 } END { exit !found }' "$WORK/all.tsv"; then
    echo "==> Seed mode: the bucket holds no $PREFIX/ key, so there is no live index to check"
    LIVE=missing
    return
  fi
  echo "==> Reading the live index $BASE_URL/dists/stable"
  verify_inrelease
  if [[ $LIVE == ok ]]; then
    fetch_packages
    return
  fi
  [[ -z $(awk -F '\t' -v key="$PREFIX/dists/stable/InRelease" '$1 == key' "$WORK/all.tsv") ]] ||
    fail "the bucket holds $PREFIX/dists/stable/InRelease, but $BASE_URL/dists/stable/InRelease answers 404: refused, nothing was uploaded"
  echo "==> Seed mode: $BASE_URL/dists/stable/InRelease answers 404, so there is no live index to check"
}

# --- the modes -------------------------------------------------------------------------------------

# Step 0 of a publish: the two .debs in DIR against its SHA256SUMS-linux.txt, read once each: prints
# "<arch> <pool key> <md5>" lines, so that the MD5 compared with etags is of bytes that match the checksums.
read -r -d '' DEBS_PY <<'PY' || true
import hashlib
import os
import re
import stat
import sys

version, folder = sys.argv[1:]
sums_name = "SHA256SUMS-linux.txt"
try:
    with open(os.open(os.path.join(folder, sums_name), os.O_RDONLY | os.O_NOFOLLOW), encoding="utf-8") as file:
        lines = file.read().splitlines()
except (OSError, UnicodeDecodeError) as error:
    sys.exit(f"error: cannot read {sums_name} in {folder}: {error}")
sums = {}
for line in lines:
    match = re.fullmatch(r"([0-9a-f]{64}) [ *](\S+)", line)
    if not match or match[2] in sums:
        sys.exit(f"error: {sums_name}: unexpected line {line!r}")
    sums[match[2]] = match[1]
for arch in ("amd64", "arm64"):
    name = f"PopGuy-linux-{arch}.deb"
    sha256, md5 = hashlib.sha256(), hashlib.md5()
    try:
        with open(os.open(os.path.join(folder, name), os.O_RDONLY | os.O_NOFOLLOW), "rb") as file:
            if not stat.S_ISREG(os.fstat(file.fileno()).st_mode):
                sys.exit(f"error: {name} is not a regular file")
            for chunk in iter(lambda: file.read(1 << 20), b""):
                sha256.update(chunk)
                md5.update(chunk)
    except OSError as error:
        sys.exit(f"error: cannot read {name}: {error}")
    if sums.get(name) != sha256.hexdigest():
        sys.exit(f"error: {name}: its sha256 is {sha256.hexdigest()}, {sums_name} says {sums.get(name)}")
    print(arch, f"pool/main/p/popguy/popguy_{version}_{arch}.deb", md5.hexdigest())
PY

DEB_KEYS=()
DEB_MD5S=()
publish() {
  local lines arch key md5 decision etag i
  echo "==> Checking PopGuy-linux-{amd64,arm64}.deb in $DIR against its SHA256SUMS-linux.txt"
  lines="$("$PYTHON" -I -c "$DEBS_PY" "$VERSION" "$DIR")" ||
    fail "the .debs in $DIR do not match their checksums (see above): nothing was uploaded"
  while read -r arch key md5; do
    DEB_KEYS+=("$key")
    DEB_MD5S+=("$md5")
  done <<<"$lines"
  ((${#DEB_KEYS[@]} == 2)) || fail "cannot read the hashes of the two .debs"

  read_live
  decision="$("$PYTHON" -I "$SCRIPT_DIR/apt_index.py" decide --tag "$TAG" --debs "$DIR" --keep "$KEEP_VERSIONS" \
    ${LIVE_ARGS[@]+"${LIVE_ARGS[@]}"})" || fail "apt_index.py decide refused (see above): nothing was uploaded"
  read_verdict "$decision"
  case "$VERDICT" in
    differs) fail "the live index lists $VERSION with other bytes than these .debs: refused, nothing was uploaded" ;;
    newer-live)
      echo "==> The live index lists a version newer than $VERSION: not publishing $TAG to apt"
      return ;;
    published)
      echo "==> The live index already lists $VERSION: nothing to upload"
      prune
      return ;;
    first|publish) ;;
    *) fail "unexpected verdict of apt_index.py decide: '$VERDICT'" ;;
  esac

  for i in "${!DEB_KEYS[@]}"; do
    etag="$(etag_of "${DEB_KEYS[i]}" "$WORK/all.tsv")"
    [[ -n $etag ]] || continue
    [[ $etag == "${DEB_MD5S[i]}" ]] ||
      fail "$PREFIX/${DEB_KEYS[i]} is already in the bucket with other bytes (etag $etag, the local MD5 is ${DEB_MD5S[i]}): refused, nothing was uploaded"
    SKIP_DEBS+="${DEB_KEYS[i]}"$'\n'
  done

  echo "==> Building the index ($VERDICT, POPGUY_APT_KEEP=$KEEP_VERSIONS)"
  "$PYTHON" -I "$SCRIPT_DIR/apt_index.py" build --tag "$TAG" --debs "$DIR" --keep "$KEEP_VERSIONS" --out "$WORK/out" \
    ${LIVE_ARGS[@]+"${LIVE_ARGS[@]}"} || fail "apt_index.py build refused (see above): nothing was uploaded"
  plan_install_files
  if [[ $DRY_RUN == true ]]; then
    dry_run_report
    echo "Dry run done: nothing was signed, uploaded or deleted."
    return
  fi
  sign_and_check
  upload
  prune
  echo "Done. $TAG is in the apt repository $BASE_URL"
}

withdraw() {
  local result
  echo "==> Reading the live index $BASE_URL/dists/stable"
  verify_inrelease
  [[ $LIVE == ok ]] || fail "there is no live index: nothing to withdraw"
  fetch_packages
  if ! grep -qxF "Version: $VERSION" "$WORK/live/Packages-amd64" "$WORK/live/Packages-arm64"; then
    # An earlier run uploaded the index without it, and its prune did not finish.
    echo "==> The live index does not list $VERSION: pruning only"
    KEEP="$(sed -n 's/^Filename: //p' "$WORK/live/Packages-amd64" "$WORK/live/Packages-arm64")"
    prune
    return
  fi
  result="$("$PYTHON" -I "$SCRIPT_DIR/apt_index.py" withdraw --tag "$TAG" --out "$WORK/out" "${LIVE_ARGS[@]}")" ||
    fail "apt_index.py withdraw refused (see above): nothing was uploaded"
  read_verdict "$result"
  [[ $VERDICT == withdrawn ]] || fail "unexpected answer of apt_index.py withdraw: '$VERDICT'"
  ! grep -q '^deb' "$WORK/out/upload-list.txt" || fail "the upload list of a withdrawal names a .deb"
  list_objects "" "$WORK/all.tsv"
  if [[ $DRY_RUN == true ]]; then
    dry_run_report
    echo "Dry run done: nothing was signed, uploaded or deleted."
    return
  fi
  sign_and_check
  upload
  prune
  echo "Done. $TAG is withdrawn from the apt repository $BASE_URL"
}

# The files the install commands fetch (README.md) must be byte for byte HEAD's, or dpkg asks about the conffile when a
# .deb that ships them is installed over them.
check_install_files() {
  local name head
  for name in "${INSTALL_FILES[@]}"; do
    head="$WORK/head-$name"
    git -C "$REPO_ROOT" show "HEAD:linux/packaging/deb/$name" >"$head" 2>/dev/null || fail "no linux/packaging/deb/$name at HEAD"
    fetch "$BASE_URL/$name" "$WORK/live/$name"
    [[ $HTTP_CODE == 200 ]] || fail "$BASE_URL/$name is missing (HTTP 404): the next publish uploads it"
    cmp -s "$head" "$WORK/live/$name" ||
      fail "$BASE_URL/$name is not linux/packaging/deb/$name of HEAD: the next publish uploads it"
  done
}

check_live() {
  verify_inrelease
  [[ $LIVE == ok ]] || fail "there is no live apt repository at $BASE_URL (InRelease: 404): the first publish seeds it"
  check_install_files
  echo "live OK: $BASE_URL/dists/stable/InRelease verifies with $KEYRING of HEAD, and the install files are HEAD's"
}

cd "$REPO_ROOT"
make_work
case "$MODE" in
  publish) publish ;;
  withdraw) withdraw ;;
  check-live) check_live ;;
esac
