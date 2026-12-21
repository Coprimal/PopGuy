#!/usr/bin/env bash
#
# linux-leg.test.sh - Tests scripts/linux-leg.sh (the Linux leg of scripts/ship.sh) with stub tools, in a temp dir.
#
# Real: linux-leg.sh and linux/scripts/vmlock.sh (copies in a temp tree), jq, perl. Stubs on PATH: vmpal (the Linux
# VMs are $STATE/vms.json), gh, security (only the two items by name, never -w or -g), cloudflare (auth whoami, and
# r2 objects list answering $STATE/r2-list) and curl (answers $STATE/curl-code). Fakes in the temp tree, logging their
# argv: linux/scripts/buildvm.sh (FAKE_BUILD=ok writes the five files, hang sleeps with a child), release.sh,
# apt-publish.sh, sign-feed.sh, sign-apt.sh. HOME, the lock folder, OUT and the registry are in the temp dir: nothing
# real is touched (no ~/.vmpal-locks, no VM, no R2, no GitHub, no Keychain).
#
# Usage:
#   scripts/linux-leg.test.sh      # prints "<n> passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$(cd "$HERE/.." && pwd)"

TMP="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/linux-leg-test.XXXXXX")" && pwd)"
# A failed case may leave the fake build running: end it (its argv names TMP) and its sleep.
cleanup() {
  pkill -TERM -f "$TMP/" 2>/dev/null || true
  # shellcheck disable=SC2046 # two pids
  [ ! -s "$TMP/state/hang.pids" ] || kill $(cat "$TMP/state/hang.pids") 2>/dev/null || true
  rm -rf "${TMP:?}"
}
trap cleanup EXIT
BIN="$TMP/bin"
TREE="$TMP/tree"
STATE="$TMP/state"
LEG="$TREE/scripts/linux-leg.sh"
mkdir -p "$BIN" "$TREE/scripts" "$TREE/linux/scripts" "$STATE" "$TMP/home" "$TMP/out"
cp "$SRC/scripts/linux-leg.sh" "$TREE/scripts/"
cp "$SRC/linux/scripts/vmlock.sh" "$TREE/linux/scripts/"

# Made-up VM ids, never real ones.
printf 'build-arm64=vm-arm\nbuild-amd64=vm-amd\ntest=vm-test\ntest-x11=vm-x11\n' >"$TMP/linux-vms.conf"

# --- Stubs on PATH --------------------------------------------------------------------------------------------------
cat >"$BIN/vmpal" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "vmpal $*" >>"$STUB_LOG"
case "$1" in
  list) cat "$STUB_STATE/vms.json" ;;
  info) echo '{}' ;;
  stop) ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/gh" <<'EOF'
#!/usr/bin/env bash
echo "gh $*" >>"$STUB_LOG"
exit 64
EOF
cat >"$BIN/security" <<'EOF'
#!/usr/bin/env bash
# Items by name only: any -w or -g (the secret) fails the test.
echo "security $*" >>"$STUB_LOG"
for a in "$@"; do
  case "$a" in -w|-g) echo "SECRET READ" >>"$STUB_LOG"; exit 64 ;; esac
done
case "$*" in
  "find-generic-password -s popguy-linux-update-key -a popguy") echo "attributes" ;;
  "find-generic-password -s coprimal-apt-signing-key -a echodiar") echo "attributes" ;;
  *) exit 44 ;;
esac
EOF
cat >"$BIN/cloudflare" <<'EOF'
#!/usr/bin/env bash
# Read-only: auth whoami and r2 objects list; anything else fails the test.
set -euo pipefail
echo "cloudflare $*" >>"$STUB_LOG"
case "$1 ${2:-} ${3:-}" in
  "auth whoami "*) echo "logged in" ;;
  "r2 objects list")
    case "$*" in *"--bucket-name coprimal-apt"*"--prefix popguy/"*) ;; *) exit 64 ;; esac
    cat "$STUB_STATE/r2-list" ;;
  *) echo "WRITE" >>"$STUB_LOG"; exit 64 ;;
esac
EOF
cat >"$BIN/curl" <<'EOF'
#!/usr/bin/env bash
echo "curl $*" >>"$STUB_LOG"
cat "$STUB_STATE/curl-code"
EOF

# --- Fakes in the tree -----------------------------------------------------------------------------------------------
# The fakes' bodies are expanded when they run, not here.
# shellcheck disable=SC2016
fake() { # fake <name> <body>
  printf '#!/usr/bin/env bash\nset -euo pipefail\necho "%s $* session=${POPGUY_SESSION:-}" >>"$STUB_LOG"\n%s\n' \
    "$1" "$2" >"$TREE/linux/scripts/$1"
  chmod +x "$TREE/linux/scripts/$1"
}
fake sign-feed.sh 'echo "preflight OK"'
fake sign-apt.sh 'echo "preflight OK"'
fake apt-publish.sh 'echo "live OK"'
# shellcheck disable=SC2016 # expanded by the fake
fake release.sh '[ "$1" = --check ] && [ "$3" = --dir ] && [ -f "$4/SHA256SUMS-linux.txt" ]'
# shellcheck disable=SC2016 # expanded by the fake
fake buildvm.sh 'case "${FAKE_BUILD:-}" in
  ok)
    d="$POPGUY_LINUX_OUT/release/$FAKE_TAG"
    mkdir -p "$d"
    for f in PopGuy-linux-x86_64.AppImage PopGuy-linux-aarch64.AppImage PopGuy-linux-amd64.deb PopGuy-linux-arm64.deb \
      SHA256SUMS-linux.txt; do echo x >"$d/$f"; done ;;
  hang)
    sleep 300 &
    echo "$$ $!" >"$STUB_STATE/hang.pids"
    wait ;;
  *) exit 1 ;;
esac'
chmod +x "$BIN"/* "$LEG"

export PATH="$BIN:$PATH" HOME="$TMP/home" STUB_LOG="$STATE/log" STUB_STATE="$STATE"
export POPGUY_LINUX_OUT="$TMP/out" POPGUY_LINUX_VMS_CONF="$TMP/linux-vms.conf"
export POPGUY_SESSION=ship-test POPGUY_LEG_POLL=1
LOCK="$HOME/.vmpal-locks/linux.lock"
TAG=v9.8.7
SHA=0123456789abcdef0123456789abcdef01234567

PASSED=0
fail() { echo "FAIL: $*" >&2; [ ! -f "$STUB_LOG" ] || sed 's/^/  log: /' "$STUB_LOG" >&2; exit 1; }
ok() { PASSED=$((PASSED + 1)); echo "ok - $1"; }
reset() {
  rm -rf "${HOME:?}/.vmpal-locks" "${POPGUY_LINUX_OUT:?}"/*
  : >"$STUB_LOG"
  echo '{"vms":[{"id":"vm-arm","guest":"linux","state":"stopped"},{"id":"vm-mac","guest":"macos","state":"running"}]}' \
    >"$STATE/vms.json"
  echo '[]' >"$STATE/r2-list"
  echo 200 >"$STATE/curl-code"
}
# run <expected exit> <cmd...>: output in $OUTPUT
run() {
  local want="$1" rc=0
  shift
  OUTPUT="$("$@" 2>&1)" || rc=$?
  [ "$rc" -eq "$want" ] || fail "$* exited $rc, want $want; output: $OUTPUT"
}
no_secret_or_write() {
  ! grep -q 'SECRET READ\|^WRITE\|^gh ' "$STUB_LOG" || fail "a secret read, an R2 write or a gh call"
}

# 1. Seed mode: an empty popguy/ prefix -> exit 0, prints seed, never --check-live (nor curl).
reset
run 0 "$LEG" preflight
grep -qi seed <<<"$OUTPUT" || fail "seed: no 'seed' line: $OUTPUT"
! grep -q 'apt-publish.sh --check-live' "$STUB_LOG" || fail "seed: --check-live was called"
! grep -q '^curl ' "$STUB_LOG" || fail "seed: curl was called"
grep -q 'sign-feed.sh --preflight' "$STUB_LOG" || fail "seed: sign-feed.sh --preflight did not run"
grep -q 'sign-apt.sh --preflight' "$STUB_LOG" || fail "seed: sign-apt.sh --preflight did not run"
for item in "-s popguy-linux-update-key -a popguy" "-s coprimal-apt-signing-key -a echodiar"; do
  grep -qx -- "security find-generic-password $item" "$STUB_LOG" || fail "seed: Keychain item $item not checked"
done
no_secret_or_write
[ ! -e "$LOCK" ] || fail "seed: preflight left a lock"
ok "preflight in seed mode"

# 2. Live repository: popguy/ keys and InRelease 200 -> --check-live, no seed line.
reset
echo '[{"key":"popguy/dists/stable/InRelease","size":1,"etag":"x"}]' >"$STATE/r2-list"
run 0 "$LEG" preflight
grep -q 'apt-publish.sh --check-live' "$STUB_LOG" || fail "live: --check-live was not called"
! grep -qi seed <<<"$OUTPUT" || fail "live: said seed: $OUTPUT"
# Keys but InRelease 404: seed, no --check-live.
: >"$STUB_LOG"
echo 404 >"$STATE/curl-code"
run 0 "$LEG" preflight
grep -qi seed <<<"$OUTPUT" || fail "404: no 'seed' line: $OUTPUT"
! grep -q 'apt-publish.sh --check-live' "$STUB_LOG" || fail "404: --check-live was called"
# A failed probe is never seed.
echo 503 >"$STATE/curl-code"
run 1 "$LEG" preflight
no_secret_or_write
ok "preflight with a live repository; 404 is seed; a 503 fails closed"

# 3. Held lock or a foreign running Linux VM: preflight and lock -> 75, the foreign lock unchanged.
reset
mkdir -p "$HOME/.vmpal-locks"
printf 'project=Other\nsession=other\nstarted=2026-12-21T00:00:00Z\npurpose=x\nvm=\n' >"$LOCK"
cp "$LOCK" "$TMP/lock.before"
run 75 "$LEG" preflight
run 75 "$LEG" lock "$TAG"
cmp -s "$LOCK" "$TMP/lock.before" || fail "held lock: the foreign lock changed"
rm -f "$LOCK"
echo '{"vms":[{"id":"vm-amd","guest":"linux","state":"running"}]}' >"$STATE/vms.json"
run 75 "$LEG" preflight
run 75 "$LEG" lock "$TAG"
[ ! -e "$LOCK" ] || fail "foreign VM: lock was taken"
ok "held lock and foreign VM -> 75"

# 4. start + abort: the build's whole process group dies, the lock is released.
reset
run 0 "$LEG" lock "$TAG"
grep -qx 'session=ship-test' "$LOCK" || fail "abort: lock not ours"
FAKE_BUILD=hang run 0 "$LEG" start "$TAG" "$SHA"
for _ in $(seq 50); do [ -s "$STATE/hang.pids" ] && break; sleep 0.1; done
[ -s "$STATE/hang.pids" ] || fail "abort: the fake build did not start"
read -r BPID CPID <"$STATE/hang.pids"
# A stale pid file of an older tag, pointing at an unrelated live process: abort leaves that process alone.
sleep 300 &
OTHER=$!
echo "$OTHER" >"$POPGUY_LINUX_OUT/logs/v0.0.1.linux-leg.pid"
run 0 "$LEG" abort
kill -0 "$OTHER" 2>/dev/null || fail "abort: killed an unrelated process"
{ kill "$OTHER" && wait "$OTHER"; } 2>/dev/null || true
for p in $BPID $CPID; do ! kill -0 "$p" 2>/dev/null || fail "abort: process $p still runs"; done
[ ! -e "$LOCK" ] || fail "abort: lock not released"
ok "start + abort"

# 5. start + finish: buildvm.sh all package --ref <sha> under the lock's session, then release.sh --check.
reset
run 0 "$LEG" lock "$TAG"
FAKE_BUILD=ok FAKE_TAG="$TAG" run 0 "$LEG" start "$TAG" "$SHA"
run 0 "$LEG" finish "$TAG"
grep -q "^buildvm.sh all package --ref $SHA session=ship-test$" "$STUB_LOG" || fail "finish: buildvm.sh arguments"
grep -q "^release.sh --check $TAG --dir $POPGUY_LINUX_OUT/release/$TAG session=" "$STUB_LOG" ||
  fail "finish: release.sh --check arguments"
[ -f "$POPGUY_LINUX_OUT/logs/$TAG.linux-leg.log" ] || fail "finish: no log in OUT/logs"
[ -e "$LOCK" ] || fail "finish: the lock is the caller's to release"
run 0 "$LEG" release
[ ! -e "$LOCK" ] || fail "release: lock still there"
# A failed build fails finish, and release.sh is not run.
run 0 "$LEG" lock "$TAG"
: >"$STUB_LOG"
FAKE_BUILD=fail run 0 "$LEG" start "$TAG" "$SHA"
run 1 "$LEG" finish "$TAG"
! grep -q '^release.sh' "$STUB_LOG" || fail "finish: release.sh ran after a failed build"
run 0 "$LEG" release
ok "start + finish"

echo "$PASSED passed"
