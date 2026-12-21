#!/usr/bin/env bash
#
# linux-leg.sh - The Linux leg of scripts/ship.sh: checks, the Linux lock, and the background package build in the
# Linux build VMs (linux/scripts/buildvm.sh all package), on the release Mac.
#
#   linux-leg.sh preflight        before the tag: the SSD, the registry roles, the two Keychain items (by name only),
#                                 sign-feed.sh --preflight, sign-apt.sh --preflight, cloudflare auth, the live apt
#                                 repository (apt-publish.sh --check-live, skipped in seed mode), the lock and the Linux
#                                 VMs. Writes nothing.
#   linux-leg.sh lock <tag>       take the Linux lock (vmlock.sh acquire) for this session
#   linux-leg.sh start <tag> <sha>
#                                 under the lock: buildvm.sh all package --ref <sha> in the background, in its own process
#                                 group; log OUT/logs/<tag>.linux-leg.log, pid OUT/logs/<tag>.linux-leg.pid, its exit
#                                 code OUT/logs/<tag>.linux-leg.rc once done
#   linux-leg.sh finish <tag>     wait for that build, then release.sh --check <tag> --dir OUT/release/<tag>. The lock
#                                 stays: run "release" right after
#   linux-leg.sh abort [<tag>]    kill the running build's process group (every recorded one without a tag), wait for it
#                                 to end, then release the lock when it is this session's
#   linux-leg.sh release          release the lock (vmlock.sh release: stops the Linux VMs this session started)
#
# Apt seed mode (automatic, never a flag): a read-only `cloudflare r2 objects list` of the popguy/ prefix of the shared
# bucket coprimal-apt shows no key, or https://apt.coprimal.dev/popguy/dists/stable/InRelease answers 404. Preflight then
# skips apt-publish.sh --check-live and prints a line with "seed": the first publish builds the index from scratch. A
# failed listing or any other answer fails the preflight (never taken for seed).
#
# The lock is vmlock.sh's (~/.vmpal-locks/linux.lock). Every subcommand uses one session, POPGUY_SESSION (default
# ship-linux-leg): buildvm.sh then reuses the lock and never releases it. A lock held by someone else, or a running Linux
# VM that this session did not start, is busy: exit 75.
#
# Env: POPGUY_SESSION (default ship-linux-leg), POPGUY_LINUX_OUT (default /Volumes/Thi2TB/vmpal-build/PopGuy, keep equal
# to buildvm.sh, which always writes there), POPGUY_LINUX_VMS_CONF (the registry, default
# /Volumes/Thi2TB/vmpal-build/linux-vms.conf), POPGUY_LEG_POLL (seconds between two looks of finish, default 15), POPGUY_LEG_WAIT (seconds
# finish waits at most, default 10800).
#
# Exit codes: 0 done, 1 a check or a step failed (the reason is on stderr), 2 usage, 75 busy: the Linux lock is held by
# someone else or another Linux VM runs; wait (about 20 min) and re-run, it is not a failure.
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LINUX_SCRIPTS="$REPO_ROOT/linux/scripts"
VMLOCK="$LINUX_SCRIPTS/vmlock.sh"
OUT="${POPGUY_LINUX_OUT:-/Volumes/Thi2TB/vmpal-build/PopGuy}"
REGISTRY="${POPGUY_LINUX_VMS_CONF:-/Volumes/Thi2TB/vmpal-build/linux-vms.conf}"
LOGS="$OUT/logs"
POLL="${POPGUY_LEG_POLL:-15}"
MAX_WAIT="${POPGUY_LEG_WAIT:-10800}"
ROLES=(build-arm64 build-amd64 test test-x11)
FEED_KEY=(popguy-linux-update-key popguy)       # service, account
APT_KEY=(coprimal-apt-signing-key echodiar)     # service, account (the shared Coprimal apt key)
BUCKET=coprimal-apt
INRELEASE_URL=https://apt.coprimal.dev/popguy/dists/stable/InRelease
PROJECT=PopGuy
export POPGUY_SESSION="${POPGUY_SESSION:-ship-linux-leg}"
export POPGUY_LINUX_OUT="$OUT"

USAGE="usage: scripts/linux-leg.sh preflight | lock <tag> | start <tag> <sha> | finish <tag> | abort [<tag>] | release
exit codes: 0 done, 1 failed, 2 usage, 75 busy (Linux lock held or another Linux VM runs: wait and re-run)"

usage() { echo "$USAGE" >&2; exit 2; }
die() { echo "linux-leg: error: $*" >&2; exit 1; }

check_tag() {
  [[ ${1:-} =~ ^v(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "linux-leg: '${1:-}' is not a release tag vX.Y.Z" >&2; exit 2; }
}

# --- the lock and the Linux VMs ------------------------------------------------------------------------------------

# busy_reason: prints why the Linux VMs are busy for this session (empty when free); fails when the state is unknown.
# Reads vmlock.sh status: the lock's key=value lines, then "linux VM: <id> <state>" lines.
busy_reason() {
  local status rc=0 project session started id state
  status="$("$VMLOCK" status)" || rc=$?
  [[ $rc -eq 0 ]] || die "cannot read the Linux lock and VMs (vmlock.sh status exited with $rc)"
  project="$(sed -n 's/^project=//p' <<<"$status" | head -n 1)"
  session="$(sed -n 's/^session=//p' <<<"$status" | head -n 1)"
  if [[ -n $project || -n $session ]] && [[ $project != "$PROJECT" || $session != "$POPGUY_SESSION" ]]; then
    echo "the Linux lock is held by $project $session since $(sed -n 's/^started=//p' <<<"$status" | head -n 1)"
    return 0
  fi
  started="$(sed -n 's/^started_vm=//p' <<<"$status")"
  while read -r id state; do
    [[ -n $id ]] || continue
    [[ $state == stopped || $state == suspended ]] && continue
    grep -Fxq -- "$id" <<<"$started" && continue
    echo "a Linux VM that this session did not start is $state: $id"
    return 0
  done < <(sed -n 's/^linux VM: //p' <<<"$status")
}

lock_is_ours() {
  local lock="$HOME/.vmpal-locks/linux.lock"
  [[ -f $lock ]] &&
    [[ "$(sed -n 's/^project=//p' "$lock" | head -n 1)" == "$PROJECT" ]] &&
    [[ "$(sed -n 's/^session=//p' "$lock" | head -n 1)" == "$POPGUY_SESSION" ]]
}

exit_if_busy() {
  local reason
  reason="$(busy_reason)"
  [[ -z $reason ]] && return 0
  echo "linux-leg: busy: $reason: wait (about 20 min) and re-run" >&2
  exit 75
}

# --- preflight -----------------------------------------------------------------------------------------------------

FAILED=0
check_fail() { echo "linux-leg: preflight: $*" >&2; FAILED=1; }

# keychain_item <service> <account>: whether the item exists, by name only (never -w or -g: no secret is read).
keychain_item() {
  local rc=0
  security find-generic-password -s "$1" -a "$2" >/dev/null 2>&1 || rc=$?
  case $rc in
    0) echo "Keychain: $1 ($2) present" ;;
    44) check_fail "no Keychain item $1 (account $2)" ;;
    *) check_fail "could not look up $1 in the Keychain (security exited with $rc)" ;;
  esac
}

# run_check <label> <cmd...>: runs a check, its output indented; a failure is recorded.
run_check() {
  local label="$1" rc=0
  shift
  "$@" 2>&1 | sed 's/^/    /' || rc=$?
  if [[ $rc -eq 0 ]]; then echo "$label: OK"; else check_fail "$label failed"; fi
}

# apt_repository: seed mode or the live check (README "Apt seed mode"). Read-only.
apt_repository() {
  local listing count code
  if ! listing="$(cloudflare r2 objects list --bucket-name "$BUCKET" --prefix popguy/ --per-page 1 </dev/null 2>/dev/null)"; then
    check_fail "cloudflare r2 objects list failed (logged out? cloudflare auth whoami; ! cloudflare auth login)"
    return
  fi
  if ! count="$(jq -er 'if type == "array" then length else error("not an array") end' <<<"$listing" 2>/dev/null)"; then
    check_fail "unexpected answer of cloudflare r2 objects list (not a JSON array)"
    return
  fi
  if [[ $count -eq 0 ]]; then
    echo "apt: seed mode: the bucket $BUCKET holds no popguy/ key; the first publish builds the index (no live check)"
    return
  fi
  code="$(curl -sS --proto '=https' --tlsv1.2 --max-time 60 -o /dev/null -w '%{http_code}' "$INRELEASE_URL" 2>/dev/null)" || code="error"
  case "$code" in
    404)
      echo "apt: seed mode: $INRELEASE_URL answers 404; the first publish builds the index (no live check)" ;;
    200)
      run_check "apt: live repository (apt-publish.sh --check-live)" "$LINUX_SCRIPTS/apt-publish.sh" --check-live ;;
    *)
      check_fail "$INRELEASE_URL answered $code (not 200 or 404): the apt repository state is unknown" ;;
  esac
}

cmd_preflight() {
  local role value reason
  # The SSD: the folder that holds OUT must be there and writable.
  if [[ -d ${OUT%/*} && -w ${OUT%/*} ]]; then
    echo "SSD: ${OUT%/*} mounted"
  else
    check_fail "${OUT%/*} is missing or not writable (is the SSD mounted?)"
  fi
  if [[ -f $REGISTRY ]]; then
    for role in "${ROLES[@]}"; do
      value="$(sed -n "s/^$role=//p" "$REGISTRY" | head -n 1)"
      [[ -n $value ]] || check_fail "no $role= line in $REGISTRY"
    done
    echo "registry: roles ${ROLES[*]} checked"
  else
    check_fail "no registry $REGISTRY"
  fi
  keychain_item "${FEED_KEY[@]}"
  keychain_item "${APT_KEY[@]}"
  run_check "sign-feed.sh --preflight" "$LINUX_SCRIPTS/sign-feed.sh" --preflight
  run_check "sign-apt.sh --preflight" "$LINUX_SCRIPTS/sign-apt.sh" --preflight
  if cloudflare auth whoami >/dev/null 2>&1 </dev/null; then
    echo "cloudflare: authenticated"
    apt_repository
  else
    check_fail "cloudflare is not authenticated (run: ! cloudflare auth login)"
  fi
  reason="$(busy_reason)" || FAILED=1
  [[ $FAILED -eq 0 ]] || die "preflight failed (see above)"
  if [[ -n $reason ]]; then
    echo "linux-leg: busy: $reason: wait (about 20 min) and re-run" >&2
    exit 75
  fi
  echo "Linux lock: free, no other Linux VM runs"
  echo "preflight OK"
}

# --- lock, start, finish, abort, release ---------------------------------------------------------------------------

cmd_lock() {
  check_tag "${1:-}"
  exit_if_busy
  "$VMLOCK" acquire "ship $1 linux leg"
}

state_files() {
  PIDF="$LOGS/$1.linux-leg.pid"
  RCF="$LOGS/$1.linux-leg.rc"
  LOGF="$LOGS/$1.linux-leg.log"
}

# group_alive <pid> <rc file>: the recorded process is still our build wrapper (its argv names <rc file>) and leads its
# own process group. A recycled pid of another process never matches.
group_alive() {
  [[ $1 =~ ^[0-9]+$ && $1 -gt 1 ]] || return 1
  [[ "$(ps -o pgid= -p "$1" 2>/dev/null | tr -d ' ')" == "$1" ]] || return 1
  [[ "$(ps -ww -o command= -p "$1" 2>/dev/null)" == *" $2 "* ]]
}

cmd_start() {
  local tag="${1:-}" sha="${2:-}" pid
  check_tag "$tag"
  [[ -n $sha && $sha != -* ]] || usage
  lock_is_ours || die "the Linux lock is not this session's ($POPGUY_SESSION): run linux-leg.sh lock $tag first"
  mkdir -p "$LOGS"
  state_files "$tag"
  if [[ -f $PIDF ]] && pid="$(<"$PIDF")" && group_alive "$pid" "$RCF" && [[ ! -f $RCF ]]; then
    die "a build of $tag already runs (pid $pid): finish or abort it first"
  fi
  rm -f "$RCF" "$PIDF"
  # Its own process group (setpgrp), so abort kills the whole build; its exit code lands in RCF.
  # shellcheck disable=SC2016 # expanded by the inner bash
  /usr/bin/perl -e 'setpgrp(0, 0) or die "setpgrp: $!\n"; exec { $ARGV[0] } @ARGV or die "exec: $!\n"' \
    /bin/bash -c 'rc=0; "${@:2}" || rc=$?; echo "$rc" >"$1.tmp" && mv -f "$1.tmp" "$1"; exit "$rc"' linux-leg \
    "$RCF" "$LINUX_SCRIPTS/buildvm.sh" all package --ref "$sha" </dev/null >"$LOGF" 2>&1 &
  pid=$!
  echo "$pid" >"$PIDF"
  sleep 1
  if ! group_alive "$pid" "$RCF" && [[ ! -f $RCF ]]; then
    die "the build did not start in its own process group: see $LOGF"
  fi
  echo "Linux build of $tag started (pid $pid, log $LOGF)"
}

cmd_finish() {
  local tag="${1:-}" pid rc waited=0
  check_tag "$tag"
  state_files "$tag"
  [[ -f $PIDF ]] || die "no build of $tag was started ($PIDF missing)"
  pid="$(<"$PIDF")"
  echo "Waiting for the Linux build of $tag (log $LOGF)"
  while [[ ! -f $RCF ]]; do
    if ! group_alive "$pid" "$RCF"; then
      sleep 1
      [[ -f $RCF ]] && break
      die "the Linux build of $tag ended without an exit code (killed?): see $LOGF"
    fi
    (( waited < MAX_WAIT )) || die "the Linux build of $tag still runs after ${MAX_WAIT}s: abort it (linux-leg.sh abort $tag)"
    sleep "$POLL"
    waited=$((waited + POLL))
  done
  rc="$(<"$RCF")"
  rm -f "$PIDF"
  if [[ $rc != 0 ]]; then
    tail -n 30 "$LOGF" >&2 || true
    die "the Linux build of $tag failed (buildvm.sh exited with $rc): see $LOGF"
  fi
  "$LINUX_SCRIPTS/release.sh" --check "$tag" --dir "$OUT/release/$tag" ||
    die "release.sh --check $tag failed for $OUT/release/$tag"
  echo "Linux packages of $tag OK in $OUT/release/$tag"
}

# kill_build <pid file>: TERM the recorded group, KILL it after 15 s, then drop the pid file. A pid that is no longer
# our build's wrapper is left alone.
kill_build() {
  local pidf="$1" pid i
  pid="$(<"$pidf")" || return 0
  if group_alive "$pid" "${pidf%.pid}.rc"; then
    echo "Stopping the Linux build (process group $pid)"
    kill -TERM -- "-$pid" 2>/dev/null || true
    for ((i = 0; i < 15; i++)); do
      kill -0 -- "-$pid" 2>/dev/null || break
      sleep 1
    done
    if kill -0 -- "-$pid" 2>/dev/null; then
      kill -KILL -- "-$pid" 2>/dev/null || true
      sleep 1
    fi
    ! kill -0 -- "-$pid" 2>/dev/null || die "the build's process group $pid does not end"
  fi
  rm -f "$pidf"
}

cmd_abort() {
  local tag="${1:-}" f
  if [[ -n $tag ]]; then
    check_tag "$tag"
    state_files "$tag"
    [[ ! -f $PIDF ]] || kill_build "$PIDF"
  elif [[ -d $LOGS ]]; then
    for f in "$LOGS"/*.linux-leg.pid; do
      if [[ -f $f ]]; then kill_build "$f"; fi
    done
  fi
  if lock_is_ours; then
    "$VMLOCK" release
  else
    echo "Linux lock not held by this session ($POPGUY_SESSION): left as it is"
  fi
}

cmd_release() {
  "$VMLOCK" release
}

case "${1:-}" in
  preflight) [[ $# -eq 1 ]] || usage; cmd_preflight ;;
  lock) [[ $# -eq 2 ]] || usage; cmd_lock "$2" ;;
  start) [[ $# -eq 3 ]] || usage; cmd_start "$2" "$3" ;;
  finish) [[ $# -eq 2 ]] || usage; cmd_finish "$2" ;;
  abort) [[ $# -le 2 ]] || usage; cmd_abort "${2:-}" ;;
  release) [[ $# -eq 1 ]] || usage; cmd_release ;;
  -h|--help) echo "$USAGE" ;;
  *) usage ;;
esac
