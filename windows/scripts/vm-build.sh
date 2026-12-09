#!/usr/bin/env bash
# Builds the PopGuy Windows app in the Windows VM from this checkout, instead of waiting for CI (the WinUI build
# needs Windows: its XAML compiler, makepri.exe and mt.exe are Windows-only exes).
#
#   windows/scripts/vm-build.sh                                 # Debug app, arm64
#   windows/scripts/vm-build.sh -Arch x64                       # x64 cross-build (runs emulated)
#   windows/scripts/vm-build.sh -Arch both -Test                # both apps, then the tests
#   windows/scripts/vm-build.sh -NoApp -Test                    # tests only
#   windows/scripts/vm-build.sh -Configuration Release
#   POPGUY_LOCK_SESSION=<session> windows/scripts/vm-build.sh -Launch   # build, then start the app in the VM
#
# Takes the Windows OS lock (~/.vmpal-locks/windows.lock) first, then checks that the VM is ready (its SSD mounted,
# VMPal Tools connected, no agent or mask on it), starting it when it is stopped or suspended. Then mirrors
# the windows/ sources (tracked and untracked, not ignored) plus the macos/ files the Windows projects link to
# ~/Downloads/PopGuyBuild-src, the VM's Z:\Downloads\PopGuyBuild-src, keeping timestamps so MSBuild stays
# incremental, and runs vm-build.ps1 there. Arguments go as they are to vm-build.ps1 (-Arch arm64|x64|both,
# -Configuration Debug|Release, -Test, -NoApp), except -Launch: after a successful build it stops any running
# PopGuy in the VM and starts C:\Build\PopGuy\app\<arch>\PopGuy.exe (arm64 for -Arch both) in its own exec.
#
# Lock: with POPGUY_LOCK_SESSION set, the caller already holds the lock (project=PopGuy, session=<that value>);
# this script reuses it and never deletes it or stops the VM (it only appends started_vm= when it starts the VM).
# Without it, the lock must be absent: this script takes it and, on exit, stops the VM if it started it and
# removes the lock. -Launch needs POPGUY_LOCK_SESSION (the launched app keeps the VM in use after this script).
#
# Exit status: 0 success; 75 the Windows VM is not available now (the lock is held by someone else, or the VM is
# busy: an agent or a mask on it, another build running in it), wait and re-run; 3 lock contract misuse; anything
# else a build or test failure, or a hard not-ready case (SSD unmounted, VM missing, VMPal not running).
set -euo pipefail

# The default is the Windows VM's name from the global CLAUDE.md "The VMs" list; POPGUY_WIN_VM overrides it.
VM="${POPGUY_WIN_VM:-WinVM2}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

lock="$HOME/.vmpal-locks/windows.lock"
session="${POPGUY_LOCK_SESSION:-}"
lock_taken=0 # 1 once this process created the lock (standalone run)
started=0    # 1 once this process asked VMPal to start the VM

lower() { printf '%s' "$1" | tr '[:upper:]' '[:lower:]'; }

# Prints the lock's value of key $1 (empty when absent).
lock_field() {
  awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$lock" 2>/dev/null || true
}

held_by_other() {
  echo "busy: the Windows lock $lock is held by:" >&2
  sed 's/^/  /' "$lock" >&2 2>/dev/null || true
  exit 75
}

misuse() {
  echo "lock contract: $*" >&2
  exit 3
}

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

busy() {
  echo "busy: $*" >&2
  exit 75
}

on_exit() {
  local rc=$?
  if [ "$lock_taken" = 1 ]; then
    if [ "$started" = 1 ]; then
      echo "==> stopping $VM (this run started it)" >&2
      "${VMPAL[@]}" stop "$VM" || echo "warning: could not stop $VM; stop it with: vmpal stop $VM" >&2
    fi
    if [ "$(lock_field session)" = "$session" ]; then
      rm -f "$lock"
    fi
  fi
  exit "$rc"
}
trap on_exit EXIT

launch=0
no_app=0
arch=arm64
args=()
prev=""
for arg in "$@"; do
  low=$(lower "$arg")
  if [ "$low" = "-launch" ]; then
    launch=1
  else
    args+=("$arg")
    case "$low" in
      -noapp) no_app=1 ;;
      -arch:*) arch="${low#-arch:}" ;;
    esac
    if [ "$prev" = "-arch" ]; then arch="$low"; fi
  fi
  prev="$low"
done
[ "$arch" = both ] && arch=arm64

# Lock, before anything else.
if [ "$launch" = 1 ] && [ -z "$session" ]; then
  misuse "-Launch needs POPGUY_LOCK_SESSION (an orchestrator that holds the Windows lock and stops the VM)"
fi
if [ "$launch" = 1 ] && [ "$no_app" = 1 ]; then
  echo "-Launch needs the app: drop -NoApp" >&2
  exit 2
fi
if [ -n "$session" ]; then
  [ -f "$lock" ] || misuse "POPGUY_LOCK_SESSION=$session is set but $lock does not exist"
  [ "$(lock_field project)" = PopGuy ] || held_by_other
  [ "$(lock_field session)" = "$session" ] ||
    misuse "$lock is held by PopGuy session '$(lock_field session)', not '$session'"
else
  if [ -e "$lock" ]; then held_by_other; fi
  session="vm-build-$$-$(date +%s)"
  mkdir -p "${lock%/*}"
  if ! (set -o noclobber
    printf 'project=PopGuy\nsession=%s\nstarted=%s\npurpose=vm-build\nvm=%s\n' \
      "$session" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$VM" >"$lock") 2>/dev/null; then
    held_by_other
  fi
  lock_taken=1
fi

# Readiness, before any copy. Each check fails closed: a missing field is not ready.
[ -d /Volumes/Thi2TB ] || not_ready "/Volumes/Thi2TB is not mounted (the VM lives on it)"

# status fails on a VM that isn't running; info says its state either way.
info=$("${VMPAL[@]}" info "$VM" --json) || not_ready "$VM not found or VMPal not running"
state=$(jq -r '.state // ""' <<<"$info") || not_ready "$VM info is not JSON"
activity=$(jq -c '.activity' <<<"$info")
[ "$activity" = null ] || busy "$VM is busy: $activity"
case "$state" in
  running) ;;
  stopped | suspended)
    echo "==> starting $VM ($state)"
    # Recorded before the start, so a half-started VM is still stopped by its owner.
    started=1
    [ -z "$(tail -c 1 "$lock")" ] || echo >>"$lock"
    echo "started_vm=$VM" >>"$lock"
    "${VMPAL[@]}" start "$VM" --wait || not_ready "$VM did not start"
    ;;
  paused) not_ready "$VM is paused (resume it, or stop it)" ;;
  *) busy "$VM is $state" ;;
esac
status=$("${VMPAL[@]}" status "$VM" --json) || not_ready "$VM status failed"
jq -e 'type == "object"' >/dev/null <<<"$status" || not_ready "$VM status is not JSON"

check() { # <jq path> <expected JSON value>
  jq -e "$1 == $2" >/dev/null <<<"$status"
}
require() { # <jq path> <expected JSON value>
  check "$1" "$2" || not_ready "$VM $1 is $(jq -c "$1" <<<"$status"), not $2"
}
# Busy first: an agent or a mask on the VM can make the checks below fail too.
check '.controller' '"free"' || busy "$VM has an agent on it (controller $(jq -c '.controller' <<<"$status"))"
check '.mask.state' '"off"' || busy "$VM has a mask up ($(jq -c '.mask.state' <<<"$status"))"
require '.state' '"running"'
require '.available' 'true'
require '.vm.tools.connected' 'true'
require '.executionAvailable' 'true'
require '.enabled' 'true'
require '.authorized' 'true'

# The Windows projects link files outside windows/, which the includes below must list too:
# PopGuy.Core.csproj embeds ../../../macos/PopGuy/Resources/Emoji/emoji.json and symbols.json, and
# PopGuy.Tests.csproj links ..\..\..\macos\examples\plugins\**. A new link needs its path added here.
repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mirror="$HOME/Downloads/PopGuyBuild-src"
mkdir -p "$mirror"
rsync -a --delete --delete-excluded \
  --filter='dir-merge,- .gitignore' --exclude='.DS_Store' \
  --include='/windows/***' \
  --include='/macos/' --include='/macos/PopGuy/' --include='/macos/PopGuy/Resources/' \
  --include='/macos/PopGuy/Resources/Emoji/***' \
  --include='/macos/examples/' --include='/macos/examples/plugins/***' \
  --exclude='*' \
  "$repo/" "$mirror/"

# vm-build.ps1's two refusals (another build in the VM) map to 75. VMPal exposes no count of running exec jobs,
# so they are the only cover for another session's build.
log=$(mktemp -t popguy-vm-build)
rc=0
"${VMPAL[@]}" exec "$VM" --timeout 2h -- powershell.exe -NoProfile -ExecutionPolicy Bypass \
  -File 'Z:\Downloads\PopGuyBuild-src\windows\scripts\vm-build.ps1' ${args[@]+"${args[@]}"} 2>&1 |
  tee "$log" || rc=$?
if [ "$rc" != 0 ] && grep -Eq 'busy: (another PopGuy build|foreign build process)' "$log"; then rc=75; fi
rm -f "$log"
[ "$rc" = 0 ] || exit "$rc"

if [ "$launch" = 1 ]; then
  exe="C:\\Build\\PopGuy\\app\\$arch\\PopGuy.exe"
  # shellcheck disable=SC2016 # PowerShell's own variables, not the shell's.
  "${VMPAL[@]}" exec "$VM" -- powershell.exe -NoProfile -NonInteractive -Command \
    '$p = @(Get-Process PopGuy -ErrorAction SilentlyContinue); if ($p) { $p | Stop-Process -Force; $p | Wait-Process -Timeout 30 }'
  # Through the shell, so the app outlives this exec; explorer.exe exits 1 even when it starts the app.
  "${VMPAL[@]}" exec "$VM" -- explorer.exe "$exe" || true
  printf '==> launched %s (the window shows in a few seconds)\n' "$exe"
fi
