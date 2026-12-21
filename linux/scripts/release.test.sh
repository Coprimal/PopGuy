#!/usr/bin/env bash
#
# release.test.sh - Tests linux/scripts/release.sh (--check, --publish), apt-publish.sh and the clean-tree guard of
# sign-feed.sh with stub tools, in a temp dir.
#
# Real: release.sh, apt-publish.sh, apt_index.py and sign-feed.sh (copies in a temp repository, pushing to a temp bare
# one), git, python3, gpg and gpgv, xcrun swift (the feed's Ed25519 check), FeedSigner (built from the temp copy), and
# package files with just the bytes the checks read. Stubs: gh (a release is a folder), cloudflare (the R2 bucket is a
# folder), curl (serves that folder as https://apt.coprimal.dev/ and origin's main as https://popguy.coprimal.dev/, and
# fails on any other URL or a probe of pool/), security (returns the seed of a throwaway feed key made for this run, whose
# public half the temp repository commits as ProductionPublicKey), and sign-apt.sh (signs with a throwaway gpg key whose
# public key the temp repository commits as its keyring, so the real gpgv checks it). The --publish cases use a fake
# sign-feed.sh that signs with the same throwaway seed; the two sign-feed guard cases run the real one. Nothing real is
# touched: no GitHub, no Cloudflare, no Keychain, no SSD. FeedSigner's build needs nuget.org.
#
# The throwaway keys live only in this run's temp folders and are deleted with them.
#
# Usage:
#   linux/scripts/release.test.sh      # prints "<n> passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$(cd "$HERE/../.." && pwd)"
FEED="linux/update-feed.json"
SIG="$FEED.sig"
UPDATE_FEED="linux/src/PopGuy.Linux.Core/Update/UpdateFeed.cs"
CSPROJ="windows/src/PopGuy.App/PopGuy.App.csproj"
POOL=popguy/pool/main/p/popguy
STABLE=popguy/dists/stable
DOTNET="$HOME/.dotnet/dotnet"
[ -x "$DOTNET" ] || { echo "no $DOTNET" >&2; exit 1; }

GPGHOME=""
# On the internal disk, owner-only: it holds the throwaway seed.
TMP="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)release-test.XXXXXX")"
chmod 700 "$TMP"
# The agent of the test keys only: never without GNUPGHOME, which would stop the user's own.
trap '[ -z "$GPGHOME" ] || { GNUPGHOME="$GPGHOME" gpgconf --kill all >/dev/null 2>&1 || true; rm -rf "${GPGHOME:?}"; }
  rm -rf "${TMP:?}"' EXIT
BIN="$TMP/bin"
TEMPLATE="$TMP/template"
mkdir -p "$BIN" "$TEMPLATE"
mkdir -m 700 "$TMP/gpgv"

# --- Stubs -------------------------------------------------------------------------------------------------------
cat >"$BIN/gh" <<'EOF'
#!/usr/bin/env bash
# The published release of a tag is the folder $STUB_STATE/gh/<tag> (none: no release).
set -euo pipefail
echo "gh $*" >>"$STUB_LOG"
case "$1 ${2:-}" in
  "auth status") ;;
  "release view")
    [ -d "$STUB_STATE/gh/$3" ] || { echo "release not found" >&2; exit 1; }
    if [ "$7" = isDraft,publishedAt ]; then echo "false 2026-01-02T03:04:05Z"; exit; fi
    [ "$7" = assets ] || exit 64
    cd "$STUB_STATE/gh/$3"
    for f in *; do
      [ -f "$f" ] || continue
      jq -n --arg name "$f" --arg digest "sha256:$(shasum -a 256 "$f" | cut -d' ' -f1)" --argjson size "$(stat -f %z "$f")" \
        '{$name, $digest, $size}'
    done | jq -s '{assets: .}' ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/security" <<'EOF'
#!/usr/bin/env bash
# The feed key's Keychain item holds the throwaway seed; any other item does not exist (44). Never logs the seed.
set -euo pipefail
echo "security $*" >>"$STUB_LOG"
[ "$*" = "find-generic-password -s popguy-linux-update-key -a popguy -w" ] || exit 44
cat "$TEST_SEED_FILE"
EOF
cat >"$BIN/cloudflare" <<'EOF'
#!/usr/bin/env bash
# The bucket coprimal-apt is the folder $STUB_STATE/r2, the content type of each object in $STUB_STATE/r2-types. A list
# page has at most 3 objects (the real CLI prints no cursor: apt-publish.sh pages with --start-after).
set -euo pipefail
echo "cloudflare $*" >>"$STUB_LOG"
r2="$STUB_STATE/r2"
[ "${1:-} ${2:-}" = "r2 objects" ] || exit 64
cmd="$3"
shift 3
key="" bucket="" file="" type="" prefix="" per="" after="" force=""
while [ $# -gt 0 ]; do
  case "$1" in
    --bucket-name) bucket="$2"; shift ;;
    --file) file="$2"; shift ;;
    --content-type) type="$2"; shift ;;
    --prefix) prefix="$2"; shift ;;
    --per-page) per="$2"; shift ;;
    --start-after) after="$2"; shift ;;
    -f) force=1 ;;
    -*) echo "cloudflare stub: unknown option $1" >&2; exit 64 ;;
    *) [ -z "$key" ] || exit 64; key="$1" ;;
  esac
  shift
done
[ "$bucket" = coprimal-apt ] || { echo "cloudflare stub: bucket '$bucket'" >&2; exit 64; }
case "$cmd" in
  put)
    [ -n "$key" ] && [ -f "$file" ] && [ -n "$type" ] || exit 64
    mkdir -p "$(dirname "$r2/$key")" "$(dirname "$STUB_STATE/r2-types/$key")"
    cp "$file" "$r2/$key"
    echo "$type" >"$STUB_STATE/r2-types/$key" ;;
  list)
    [ -z "$key" ] && [ -n "$per" ] || exit 64
    mkdir -p "$r2"
    python3 -I - "$r2" "$prefix" "$after" "$per" <<'PY'
import hashlib, json, os, sys
root, prefix, after, per = sys.argv[1:]
objects = {}
for folder, _, names in os.walk(root):
    for name in names:
        with open(os.path.join(folder, name), "rb") as file:
            data = file.read()
        objects[os.path.relpath(os.path.join(folder, name), root)] = (len(data), hashlib.md5(data).hexdigest())
keys = sorted(key for key in objects if key.startswith(prefix) and key > after)[:min(int(per), 3)]
json.dump([{"key": key, "size": objects[key][0], "etag": objects[key][1], "last_modified": "2026-12-16T00:00:00.000Z"}
           for key in keys], sys.stdout, indent=2)
PY
    ;;
  delete)
    [ -n "$key" ] && [ -n "$force" ] || exit 64
    if [ -f "$r2/$key" ]; then
      rm -f "${r2:?}/${key:?}"
    else
      echo "✘ APIError [10007] The specified key does not exist." >&2
      exit 1
    fi ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/curl" <<'EOF'
#!/usr/bin/env bash
# https://apt.coprimal.dev/<key> is the file $STUB_STATE/r2/<key>, 404 without one; a probe of pool/ or of a missing
# by-hash file fails. https://popguy.coprimal.dev/linux/update-feed.json[.sig] (any query) is origin's main copy.
# Any other URL fails.
set -euo pipefail
out="" format="" url=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift ;;
    -w) format="$2"; shift ;;
    -H|--max-time|--retry|--proto) shift ;;
    https://*) url="$1" ;;
  esac
  shift
done
echo "curl $url" >>"$STUB_LOG"
[[ -n "$out" && "$format" == '%{http_code}' && "$url" != *..* ]] || { echo "curl stub: unexpected call" >&2; exit 64; }
case "$url" in
  https://apt.coprimal.dev/*)
    key="${url#https://apt.coprimal.dev/}"
    [[ "$key" != */pool/* ]] || { echo "curl stub: probe of $key" >&2; exit 64; }
    if [ -f "$STUB_STATE/r2/$key" ]; then
      cp "$STUB_STATE/r2/$key" "$out"
      printf 200
    else
      [[ "$key" != */by-hash/* ]] || { echo "curl stub: probe of $key" >&2; exit 64; }
      echo "<Error>NoSuchKey</Error>" >"$out"
      printf 404
    fi ;;
  https://popguy.coprimal.dev/linux/update-feed.json\?*|https://popguy.coprimal.dev/linux/update-feed.json.sig\?*)
    path="${url#https://popguy.coprimal.dev/}"
    path="${path%%\?*}"
    if git -C "$STUB_ORIGIN" show "main:$path" >"$out" 2>/dev/null; then printf 200; else printf 404; fi ;;
  *) echo "curl stub: unexpected URL $url" >&2; exit 64 ;;
esac
EOF
cat >"$TMP/sign-apt.sh" <<'EOF'
#!/usr/bin/env bash
# The fake of sign-apt.sh: signs <dir>/Release with the test key. Refuses a checkout with untracked files, as the real
# one does.
set -euo pipefail
echo "sign-apt.sh $*" >>"$STUB_LOG"
[ -z "$(git -C "$(dirname "$0")/../.." status --porcelain --untracked-files=normal)" ] || { echo "dirty checkout" >&2; exit 1; }
export GNUPGHOME="$TEST_GNUPGHOME"
rm -f "$1/InRelease" "$1/Release.gpg"
gpg --batch --yes --quiet --local-user "$TEST_KEY" --digest-algo SHA512 --clearsign --output "$1/InRelease" "$1/Release"
gpg --batch --yes --quiet --local-user "$TEST_KEY" --digest-algo SHA512 --detach-sign --armor --output "$1/Release.gpg" \
  "$1/Release"
EOF
cat >"$TMP/sign-feed.sh" <<'EOF'
#!/usr/bin/env bash
# The fake of sign-feed.sh for the --publish cases: signs the feed with the throwaway seed (from the security stub,
# through a pipe as the real one does), with the FeedSigner this test built.
set -euo pipefail
echo "sign-feed.sh $*" >>"$STUB_LOG"
feed="$(cd "$(dirname "$0")/../.." && pwd)/linux/update-feed.json"
rm -f "$feed.sig"
# shellcheck disable=SC2016 # expanded by the inner bash
security find-generic-password -s popguy-linux-update-key -a popguy -w |
  /bin/bash -c 'IFS= read -r POPGUY_LINUX_UPDATE_KEY && export POPGUY_LINUX_UPDATE_KEY && exec "$@"' \
    bash "$TEST_DOTNET" "$TEST_SIGNER" sign "$feed"
EOF
chmod +x "$BIN"/* "$TMP/sign-apt.sh" "$TMP/sign-feed.sh"

# --- The throwaway keys --------------------------------------------------------------------------------------------
# The apt test key: a short, owner-only home on the internal disk (gpg-agent's socket path must stay under ~104
# characters).
GPGHOME="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)rt.XXXXXX")"
chmod 700 "$GPGHOME"
GNUPGHOME="$GPGHOME" gpg --batch --quiet --pinentry-mode loopback --passphrase '' \
  --quick-gen-key "release test key <t@example.invalid>" ed25519 sign 1d 2>/dev/null
TEST_KEY="$(GNUPGHOME="$GPGHOME" gpg --batch --with-colons --list-secret-keys 2>/dev/null | awk -F: '$1 == "fpr" { print $10; exit }')"
GNUPGHOME="$GPGHOME" gpg --batch --export "$TEST_KEY" >"$TMP/keyring.pgp"
[ -s "$TMP/keyring.pgp" ] || { echo "cannot make the apt test key" >&2; exit 1; }
export TEST_GNUPGHOME="$GPGHOME" TEST_KEY

# The template of the temp repository: the scripts under test, the files sign-feed.sh exports to build FeedSigner (from
# the working tree), the test keyring and a minimal pbxproj.
files=()
while IFS= read -r f; do files+=("$f"); done < <(git -C "$SRC" ls-files | grep -iE \
  '^linux/tools/|^((linux|windows)/)?(Directory\.[^/]*|global\.json|nuget\.config)$|^windows/src/PopGuy\.App/PopGuy\.App\.csproj$')
files+=(linux/scripts/release.sh linux/scripts/apt-publish.sh linux/scripts/apt_index.py linux/scripts/sign-feed.sh
  linux/packaging/deb/popguy.sources "$UPDATE_FEED")
(cd "$SRC" && tar -cf - "${files[@]}") | tar -xf - -C "$TEMPLATE"
cp "$TMP/sign-apt.sh" "$TEMPLATE/linux/scripts/sign-apt.sh" # never the real one, which reads the Keychain
cp "$TMP/keyring.pgp" "$TEMPLATE/linux/packaging/deb/popguy-archive-keyring.pgp"
: >"$TEMPLATE/linux/scripts/buildvm.sh" # release.sh: the tag has the Linux app
mkdir -p "$TEMPLATE/macos/PopGuy.xcodeproj"
printf '\t\t\t\tCURRENT_PROJECT_VERSION = 7;\n\t\t\t\tCURRENT_PROJECT_VERSION = 9;\n' \
  >"$TEMPLATE/macos/PopGuy.xcodeproj/project.pbxproj"

# The throwaway feed key: FeedSigner built from a copy of the template (its build output stays out of the template),
# keygen writes the public half, the seed goes to an owner-only file only the security stub reads.
echo "building FeedSigner (nuget.org)..."
cp -R "$TEMPLATE" "$TMP/build-src"
(cd "$TMP/build-src/linux" && "$DOTNET" publish tools/FeedSigner -c Release -o "$TMP/signer" \
  --artifacts-path "$TMP/artifacts" -nologo -v:quiet >/dev/null) || { echo "FeedSigner did not build" >&2; exit 1; }
export TEST_DOTNET="$DOTNET" TEST_SIGNER="$TMP/signer/FeedSigner.dll" TEST_SEED_FILE="$TMP/seed"
(umask 077 && "$DOTNET" "$TEST_SIGNER" keygen --pub-out "$TMP/pub.txt" >"$TEST_SEED_FILE")
PUB="$(tr -d '\n' <"$TMP/pub.txt")"
[ "${#PUB}" = 44 ] && [ -s "$TEST_SEED_FILE" ] || { echo "keygen failed" >&2; exit 1; }
sed -i '' "s|^\( *public const string ProductionPublicKey = \"\)[A-Za-z0-9+/]\{43\}=\";$|\1$PUB\";|" \
  "$TEMPLATE/$UPDATE_FEED"
grep -qF "public const string ProductionPublicKey = \"$PUB\";" "$TEMPLATE/$UPDATE_FEED" ||
  { echo "cannot set ProductionPublicKey in the temp copy" >&2; exit 1; }

export PATH="$BIN:$PATH" GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL="$TMP/gitconfig" STUB_LOG="$TMP/calls.log"
export POPGUY_FEED_WAIT=30 POPGUY_FEED_POLL=1
unset POPGUY_APT_KEEP
printf '[user]\n  name = t\n  email = t@example.invalid\n' >"$TMP/gitconfig"
for tool in curl cloudflare gh security; do
  [ "$(type -P "$tool")" = "$BIN/$tool" ] || { echo "the stub of $tool is not first on PATH" >&2; exit 1; }
done

# --- Helpers -----------------------------------------------------------------------------------------------------
# packages <dir> <version>: the five files, as small as release.sh --check accepts.
packages() {
  python3 -I - "$1" "$2" <<'PY'
import hashlib, io, os, struct, sys, tarfile
out, version = sys.argv[1:]
os.makedirs(out)
files = {}
for machine, number in (("x86_64", 62), ("aarch64", 183)):
    files[f"PopGuy-linux-{machine}.AppImage"] = \
        b"\x7fELF\x02\x01\x01\x00AI\x02" + bytes(5) + struct.pack("<HH", 2, number) + version.encode()
for arch in ("amd64", "arm64"):
    control = f"Package: popguy\nVersion: {version}\nArchitecture: {arch}\n".encode()
    tar = io.BytesIO()
    with tarfile.open(fileobj=tar, mode="w") as archive:
        info = tarfile.TarInfo("./control")
        info.size = len(control)
        archive.addfile(info, io.BytesIO(control))
    data = tar.getvalue()
    member = f"{'control.tar':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n".encode()
    files[f"PopGuy-linux-{arch}.deb"] = b"!<arch>\n" + member + data
files["SHA256SUMS-linux.txt"] = "".join(
    f"{hashlib.sha256(data).hexdigest()}  {name}\n" for name, data in files.items()).encode()
for name, data in files.items():
    with open(os.path.join(out, name), "wb") as file:
        file.write(data)
PY
}

# release <tag> [no-assets]: a release commit with its tag, on main and origin, the five files in $OUT/release/<tag>,
# and the published GitHub release with them (as publish-release.sh --linux leaves it).
release() {
  sed -i '' "s|<Version>[^<]*</Version>|<Version>${1#v}</Version>|" "$ROOT/$CSPROJ"
  git -C "$ROOT" add -A
  git -C "$ROOT" commit -qm "chore(release): $1"
  git -C "$ROOT" tag -a "$1" -m "$1"
  git -C "$ROOT" push -q origin main "$1"
  packages "$POPGUY_LINUX_OUT/release/$1" "${1#v}"
  mkdir -p "$STUB_STATE/gh/$1"
  [ "${2:-}" = no-assets ] || cp "$POPGUY_LINUX_OUT/release/$1"/* "$STUB_STATE/gh/$1/"
}

# reset_case [real-sign-feed]: a new temp repository from the template, with the fake sign-feed.sh unless asked.
reset_case() {
  local dir="$TMP/${FUNCNAME[1]}"
  mkdir "$dir"
  ROOT="$dir/root"
  export STUB_STATE="$dir/state" POPGUY_LINUX_OUT="$dir/ssd" STUB_ORIGIN="$dir/origin.git"
  mkdir -p "$STUB_STATE/gh" "$STUB_STATE/r2"
  git init -q --bare "$STUB_ORIGIN"
  cp -R "$TEMPLATE" "$ROOT"
  [ "${1:-}" = real-sign-feed ] || cp "$TMP/sign-feed.sh" "$ROOT/linux/scripts/sign-feed.sh"
  git -C "$ROOT" init -q -b main
  git -C "$ROOT" remote add origin https://github.com/Coprimal/PopGuy.git
  git -C "$ROOT" config "url.$STUB_ORIGIN.insteadOf" https://github.com/Coprimal/PopGuy.git
  # Pushes go to the local bare repo even if the rewrite above were lost; never reach the real origin.
  git -C "$ROOT" config remote.origin.pushurl "$STUB_ORIGIN"
  case "$(git -C "$ROOT" remote get-url --push origin)" in
    "$STUB_ORIGIN") ;;
    *) echo "release.test.sh: the test origin is not local" >&2; exit 1 ;;
  esac
  git -C "$ROOT" add -A
  git -C "$ROOT" commit -qm init
  git -C "$ROOT" push -q origin main
}

# Each case runs in a subshell, where set -e does not hold (an if condition): fail exits it.
fail() { echo "  $*" >&2; exit 1; }

# run <expected exit code> <script> <argument>...: a script of the temp repository, from its root; sets OUTPUT.
run() {
  local want="$1" script="$2" rc=0
  shift 2
  : >"$STUB_LOG"
  OUTPUT="$(cd "$ROOT" && "linux/scripts/$script" "$@" 2>&1)" || rc=$?
  [ "$rc" = "$want" ] || fail "$script $* exited $rc, not $want: $OUTPUT"
}

head_of() { git -C "$ROOT" rev-parse "$1"; }
has() { grep -qF -- "$1" <<<"$OUTPUT" || fail "no '$1' in: $OUTPUT"; }
called() { grep -qF -- "$1" "$STUB_LOG"; }
r2() { echo "$STUB_STATE/r2/$1"; }
# The versions the live Packages of <arch> lists, in order.
versions() { sed -n 's/^Version: //p' "$(r2 "$STABLE/main/binary-$1/Packages")" | tr '\n' ' '; }
# The .debs in the pool, sorted.
pool() { (cd "$STUB_STATE/r2" && find popguy/pool -type f | sort | tr '\n' ' '); }
# The live InRelease verifies with the test key, and its signed text is the live Release.
live_ok() {
  GNUPGHOME="$TMP/gpgv" gpgv --quiet --keyring "$TMP/keyring.pgp" --output - "$(r2 "$STABLE/InRelease")" 2>/dev/null |
    cmp -s - "$(r2 "$STABLE/Release")" || fail "the live InRelease does not verify, or is not the live Release"
}
# verify_sig <feed> <sig>: Ed25519 with the throwaway public key (CryptoKit, as sign-feed.sh).
verify_sig() {
  xcrun swift - "$PUB" "$1" "$2" <<'SWIFT' 2>/dev/null
import CryptoKit
import Foundation

let args = CommandLine.arguments
let key = try Curve25519.Signing.PublicKey(rawRepresentation: Data(base64Encoded: args[1]) ?? Data())
let feed = try Data(contentsOf: URL(fileURLWithPath: args[2]))
let text = try String(contentsOfFile: args[3], encoding: .utf8).trimmingCharacters(in: .newlines)
exit(key.isValidSignature(Data(base64Encoded: text) ?? Data(), for: feed) ? 0 : 1)
SWIFT
}
# The checkout is as committed, and nothing was committed since <commit>.
unchanged() {
  [ "$(head_of HEAD)" = "$1" ] || fail "a commit was made: $(git -C "$ROOT" log -1 --format=%s)"
  [ -z "$(git -C "$ROOT" status --porcelain)" ] || fail "the checkout changed: $(git -C "$ROOT" status --porcelain)"
}
sign_feed_folders() { find "$(getconf DARWIN_USER_TEMP_DIR)" -maxdepth 1 -name 'sign-feed.*' 2>/dev/null | sort; }

# --- Cases -------------------------------------------------------------------------------------------------------
case_check() {
  local dir
  reset_case
  dir="$TMP/case_check/files"
  packages "$dir" 1.2.3
  run 0 release.sh --check v1.2.3 --dir "$dir"
  has "OK: v1.2.3 checked"
  run 1 release.sh --check v1.2.4 --dir "$dir"
  has "has the version '1.2.3', not 1.2.4"
  # An x86_64 AppImage under the aarch64 name, with checksums that match it.
  cp "$dir/PopGuy-linux-x86_64.AppImage" "$dir/PopGuy-linux-aarch64.AppImage"
  (cd "$dir" && shasum -a 256 PopGuy-linux-* >SHA256SUMS-linux.txt)
  run 1 release.sh --check v1.2.3 --dir "$dir"
  has "PopGuy-linux-aarch64.AppImage is built for x86_64, not aarch64"
  echo x >>"$dir/PopGuy-linux-arm64.deb"
  rm "$dir/SHA256SUMS-linux.txt"
  run 1 release.sh --check v1.2.3 --dir "$dir"
  has "SHA256SUMS-linux.txt is missing"
}

case_publish_seed() {
  local before name
  reset_case
  release v0.0.1
  before="$(head_of HEAD)"
  run 0 release.sh --publish v0.0.1
  has "Seed mode: the bucket holds no popguy/ key"
  ! grep -q '^curl https://apt.coprimal.dev/popguy/dists/stable/InRelease' <(sed '/^cloudflare r2 objects put/q' "$STUB_LOG") ||
    fail "the live InRelease was fetched before the first upload in seed mode"
  live_ok
  grep -qx "Label: PopGuy" "$(r2 "$STABLE/Release")" || fail "the Release has no 'Label: PopGuy'"
  [ "$(pool)" = "$POOL/popguy_0.0.1_amd64.deb $POOL/popguy_0.0.1_arm64.deb " ] || fail "the pool is $(pool)"
  cmp -s "$(r2 "$POOL/popguy_0.0.1_arm64.deb")" "$POPGUY_LINUX_OUT/release/v0.0.1/PopGuy-linux-arm64.deb" ||
    fail "the pool .deb is not the release's"
  for name in popguy-archive-keyring.pgp popguy.sources; do
    cmp -s "$(r2 "popguy/$name")" "$ROOT/linux/packaging/deb/$name" || fail "popguy/$name is not HEAD's"
  done
  [ "$(git -C "$ROOT" log -1 --format=%s)" = "chore(release): linux feed v0.0.1" ] || fail "no feed commit"
  [ "$(git -C "$ROOT" diff --name-only "$before" HEAD)" = "$FEED"$'\n'"$SIG" ] || fail "other files were committed"
  [ "$(head_of HEAD^)" = "$before" ] || fail "more than one commit"
  [ "$(git -C "$STUB_ORIGIN" rev-parse main)" = "$(head_of HEAD)" ] || fail "the feed commit is not pushed"
  grep -qF '"url": "https://github.com/Coprimal/PopGuy/releases/download/v0.0.1/PopGuy-linux-aarch64.AppImage"' \
    "$ROOT/$FEED" || fail "the feed has no aarch64 asset URL on the release: $(cat "$ROOT/$FEED")"
  grep -qF '"build": 9,' "$ROOT/$FEED" || fail "the feed's build is not the pbxproj's highest"
  verify_sig "$ROOT/$FEED" "$ROOT/$SIG" || fail "the committed .sig does not verify"
  has "serves 0.0.1, and its .sig verifies with ProductionPublicKey"
  # Again: nothing to do.
  before="$(head_of HEAD)"
  run 0 release.sh --publish v0.0.1
  unchanged "$before"
  has "The live index already lists 0.0.1: nothing to upload"
  ! called "cloudflare r2 objects put" || fail "the second run uploaded to apt"
  ! called "sign-feed.sh" || fail "the second run signed"
}

case_keep() {
  reset_case
  local tag
  for tag in v0.0.1 v0.0.2 v0.0.3; do
    release "$tag"
    run 0 release.sh --publish "$tag"
  done
  [ "$(versions amd64)" = "0.0.3 0.0.2 " ] || fail "amd64 lists $(versions amd64)"
  [ "$(versions arm64)" = "0.0.3 0.0.2 " ] || fail "arm64 lists $(versions arm64)"
  [ "$(pool)" = "$POOL/popguy_0.0.2_amd64.deb $POOL/popguy_0.0.2_arm64.deb $POOL/popguy_0.0.3_amd64.deb $POOL/popguy_0.0.3_arm64.deb " ] ||
    fail "the pool is $(pool)"
  release v0.0.4
  POPGUY_APT_KEEP=3 run 2 apt-publish.sh v0.0.4 "$POPGUY_LINUX_OUT/release/v0.0.4"
  POPGUY_APT_KEEP=1 run 0 release.sh --publish v0.0.4
  [ "$(versions amd64)" = "0.0.4 " ] || fail "amd64 lists $(versions amd64) with POPGUY_APT_KEEP=1"
  [ "$(pool)" = "$POOL/popguy_0.0.4_amd64.deb $POOL/popguy_0.0.4_arm64.deb " ] || fail "the pool is $(pool)"
  live_ok
}

case_dry_run() {
  local snapshot
  reset_case
  release v0.0.1
  run 0 apt-publish.sh --dry-run v0.0.1 "$POPGUY_LINUX_OUT/release/v0.0.1"
  has "Seed mode: the bucket holds no popguy/ key"
  has "$POOL/popguy_0.0.1_amd64.deb"
  [ -z "$(find "$STUB_STATE/r2" -type f)" ] || fail "the dry run wrote to the bucket"
  run 0 release.sh --publish v0.0.1
  release v0.0.2
  snapshot="$(cd "$STUB_STATE/r2" && find . -type f -exec shasum {} + | sort)"
  POPGUY_APT_KEEP=1 run 0 apt-publish.sh --dry-run v0.0.2 "$POPGUY_LINUX_OUT/release/v0.0.2"
  has "would delete $POOL/popguy_0.0.1_amd64.deb"
  has "Dry run done: nothing was signed, uploaded or deleted."
  if called "cloudflare r2 objects put" || called "cloudflare r2 objects delete"; then
    fail "the dry run wrote: $(cat "$STUB_LOG")"
  fi
  ! called "sign-apt.sh" || fail "the dry run signed"
  [ "$(cd "$STUB_STATE/r2" && find . -type f -exec shasum {} + | sort)" = "$snapshot" ] || fail "the bucket changed"
}

case_refused() {
  local before
  reset_case
  release v0.0.1 no-assets
  before="$(head_of HEAD)"
  run 1 release.sh --publish v0.0.1
  has "the release lacks PopGuy-linux-x86_64.AppImage"
  ! called "cloudflare r2 objects put" || fail "something was uploaded to apt"
  ! called "sign-feed.sh" || fail "the feed was signed"
  unchanged "$before"
}

# 20.3 (a): the real sign-feed.sh signs a rendered, uncommitted feed (with an old .sig) in a checkout whose
# ProductionPublicKey is the throwaway public key; the .sig verifies against it.
case_sign_feed_signed() {
  reset_case real-sign-feed
  printf '{"version": "0.0.1"}\n' >"$ROOT/$FEED"
  echo "old signature" >"$ROOT/$SIG"
  run 0 sign-feed.sh
  [ -s "$ROOT/$SIG" ] || fail "no .sig"
  ! grep -qx "old signature" "$ROOT/$SIG" || fail "the old .sig is still there"
  verify_sig "$ROOT/$FEED" "$ROOT/$SIG" || fail "the .sig does not verify against the throwaway public key"
  called "security find-generic-password -s popguy-linux-update-key -a popguy -w" || fail "the key was not read"
}

# 20.3 (b): any other dirty file makes the real sign-feed.sh exit 1 before any work (no key read, no build folder).
case_sign_feed_dirty() {
  local folders
  reset_case real-sign-feed
  printf '{"version": "0.0.1"}\n' >"$ROOT/$FEED"
  echo other >"$ROOT/other.txt"
  folders="$(sign_feed_folders)"
  run 1 sign-feed.sh
  has "the checkout has uncommitted or untracked files"
  has "other.txt"
  ! called "security" || fail "the Keychain was read"
  [ "$(sign_feed_folders)" = "$folders" ] || fail "sign-feed.sh made a work folder"
  [ ! -e "$ROOT/$SIG" ] || fail "a .sig was written"
}

passed=0
failed=0
for case in case_check case_publish_seed case_keep case_dry_run case_refused case_sign_feed_signed case_sign_feed_dirty; do
  if ("$case"); then
    echo "ok   $case"
    passed=$((passed + 1))
  else
    echo "FAIL $case"
    failed=$((failed + 1))
  fi
done
echo "$passed passed, $failed failed"
[ "$failed" = 0 ]
