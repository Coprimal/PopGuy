#!/usr/bin/env bash
# Copies a PopGuy Linux build into a Linux test VM's ~/Downloads, and optionally launches it.
#
#   vm-deploy.sh --vm <test|test-x11> <dir|.AppImage|.deb> [--launch] [--env NAME=VALUE]... [-- <app args>]
#
# <dir> is a publish folder holding the PopGuy executable (e.g. $OUT/publish/linux-arm64). The build is
# zipped on the Mac, copied in with vmpal cp and unzipped into ~/Downloads/PopGuy-<name>/; older PopGuy-*
# zips and folders there are deleted first. --launch (folder or AppImage only) stops a previous run,
# waits until no PopGuy process is left, then runs the app in the user session as the transient unit
# popguy-test (systemd-run --user, kill mode "process" so an in-app relaunch outlives the unit, as it does
# in GNOME's app scope) and prints its journal. Each --env NAME=VALUE becomes systemd-run
# --setenv=NAME=VALUE (values are printed, so never pass a secret); the words after -- go to the app.
# A .deb is only copied: installing it needs root (by hand in the VM: sudo apt install ./<file>.deb).
#
# --vm picks the registry role in linux-vms.conf: test (the Wayland GNOME VM) or test-x11 (the Xorg
# VM). POPGUY_LINUX_VMS_CONF overrides the registry path. The script takes the Linux lock (vmlock.sh
# acquire + switch, which stops a build VM this session started) and never releases it. POPGUY_SESSION
# is required. Exit codes: 2 usage, 1 not ready, 75 lock held, 76 a Linux VM runs without a lock.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
REGISTRY="${POPGUY_LINUX_VMS_CONF:-/Volumes/Thi2TB/vmpal-build/linux-vms.conf}"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
APP_EXE=PopGuy
UNIT=popguy-test

usage() {
  echo "usage: POPGUY_SESSION=<session> vm-deploy.sh --vm <test|test-x11> <dir|.AppImage|.deb> [--launch] [--env NAME=VALUE]... [-- <app args>]" >&2
  exit 2
}

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

vmpal() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# vm_user <script>: run a bash script in the test VM as its account (exec's default there), from home.
# systemctl --user needs XDG_RUNTIME_DIR, and pkill -u needs USER, which exec may not set.
vm_user() {
  # shellcheck disable=SC2016
  vmpal exec "$VM" --timeout 10m -- /bin/bash -lc \
    'export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}" USER="${USER:-$(id -un)}"; set -eo pipefail; cd ~; '"$1"
}

# --- arguments, checked before the lock or a VM is touched ---------------------------------------

VM_ROLE=""
INPUT=""
LAUNCH=0
SETENV_Q=""   # " --setenv=NAME=VALUE" words, shell-quoted for the VM
APP_ARGS_Q="" # the words after --, shell-quoted for the VM
while [[ $# -gt 0 ]]; do
  case "$1" in
    --vm)
      [[ $# -ge 2 ]] || usage
      VM_ROLE="$2"
      shift 2
      ;;
    --launch)
      LAUNCH=1
      shift
      ;;
    --env)
      [[ $# -ge 2 && $2 == *=* ]] || usage
      env_name="${2%%=*}"
      env_value="${2#*=}"
      [[ $env_name =~ ^[A-Z_][A-Z0-9_]*$ ]] || { echo "deploy: bad --env name: $env_name" >&2; exit 2; }
      echo "env: $env_name=$env_value"
      SETENV_Q+="$(printf ' %q' "--setenv=$env_name=$env_value")"
      shift 2
      ;;
    --)
      shift
      for a in "$@"; do APP_ARGS_Q+="$(printf ' %q' "$a")"; done
      break
      ;;
    -*) usage ;;
    *)
      [[ -z $INPUT ]] || usage
      INPUT="$1"
      shift
      ;;
  esac
done
case "$VM_ROLE" in
  test | test-x11) ;;
  *) usage ;;
esac
[[ -n $INPUT ]] || usage
SESSION="${POPGUY_SESSION:-}"
[[ -n $SESSION ]] || { echo "POPGUY_SESSION is required" >&2; exit 2; }

# The registry comes first: a missing role stops the script before any lock or VM call.
[[ -f $REGISTRY ]] || not_ready "no $VM_ROLE in linux-vms.conf"
VM="$(sed -n "s/^$VM_ROLE=//p" "$REGISTRY" | head -n 1)"
[[ -n $VM ]] || not_ready "no $VM_ROLE in linux-vms.conf"

INPUT="${INPUT%/}"
if [[ -d $INPUT ]]; then
  KIND=dir
  [[ -f $INPUT/$APP_EXE ]] || { echo "deploy: no $APP_EXE in $INPUT" >&2; exit 2; }
elif [[ -f $INPUT && $INPUT == *.AppImage ]]; then
  KIND=appimage
elif [[ -f $INPUT && $INPUT == *.deb ]]; then
  KIND=deb
else
  echo "deploy: $INPUT is not a folder, an .AppImage or a .deb" >&2
  exit 2
fi
if [[ $KIND == dir ]]; then
  INPUT="$(cd "$INPUT" && pwd)"
else
  INPUT="$(cd "$(dirname "$INPUT")" && pwd)/$(basename "$INPUT")"
fi
BASE="$(basename "$INPUT")"
NAME="${BASE%.AppImage}"
NAME="${NAME%.deb}"
NAME="$(LC_ALL=C tr -c 'A-Za-z0-9._\n-' '_' <<<"$NAME")"
# Every name this script creates in ~/Downloads starts with "PopGuy-" (a dash), so the cleanup glob
# PopGuy-* finds them all and structurally cannot match ~/Downloads/PopGuyQA, which holds the user's
# QA key files: "PopGuyQA" has no dash after "PopGuy".
ZIP_NAME="PopGuy-$NAME.zip"
DEST="Downloads/PopGuy-$NAME"
if [[ $KIND == dir ]]; then
  APP="$DEST/$BASE/$APP_EXE"
else
  APP="$DEST/$BASE"
fi

# --- preflight ------------------------------------------------------------------------------------

# info works on a stopped VM (status --json exits 1 with no output there).
INFO="$(vmpal info "$VM" --json 2>/dev/null)" || not_ready "VMPal does not know the $VM_ROLE VM $VM"
PROBLEM="$(jq -r '[
    (if .guest != "linux" then "not a Linux VM" else empty end),
    (if .agentControl != true then "agent control is off" else empty end),
    (if .problem != null then "problem " + (.problem | tostring) else empty end),
    (if .activity != null then "activity " + (.activity | tostring) else empty end)
  ] | join(", ")' <<<"$INFO")"
[[ -z $PROBLEM ]] || not_ready "$VM_ROLE VM $VM: $PROBLEM"

"$VMLOCK" acquire "deploy"
"$VMLOCK" switch "$VM"

# Busy: another controller, a mask, or no command execution (the CLI status has no exec-jobs field).
STATUS="$(vmpal status "$VM" --json)" || not_ready "$VM_ROLE VM $VM has no status"
BUSY="$(jq -r '[
    (if .controller != "free" then "controller " + (.controller | tostring) else empty end),
    (if (.mask.state // "off") != "off" then "mask " + .mask.state else empty end),
    (if .executionAvailable != true then "no command execution" else empty end)
  ] | join(", ")' <<<"$STATUS")"
[[ -z $BUSY ]] || not_ready "$VM_ROLE VM $VM is busy: $BUSY"

# --- deploy ---------------------------------------------------------------------------------------

TMP="$(mktemp -d)"
trap 'rm -rf -- "$TMP"' EXIT

# Stop a previous run before its files go, then delete older PopGuy-* zips and folders (the dash
# keeps PopGuyQA out of reach). No rm in the VM: find -depth -delete removes each folder's content
# first.
vm_user "systemctl --user stop $UNIT >/dev/null 2>&1 || true
mkdir -p Downloads
echo \"~/Downloads before cleanup: \$(du -sh Downloads | cut -f1)\"
find Downloads -mindepth 1 -maxdepth 1 -name 'PopGuy-*' -printf 'deleting ~/%p\n'
find Downloads -mindepth 1 -depth -path 'Downloads/PopGuy-*' -delete
echo \"~/Downloads after cleanup: \$(du -sh Downloads | cut -f1)\""

# A folder keeps its own name in the zip (--keepParent); a single file would get its parent's name
# with --keepParent, so it goes in alone.
if [[ $KIND == dir ]]; then
  ditto -c -k --norsrc --keepParent "$INPUT" "$TMP/$ZIP_NAME"
else
  ditto -c -k --norsrc "$INPUT" "$TMP/$ZIP_NAME"
fi
vmpal cp "$TMP/$ZIP_NAME" "$VM:Downloads" >/dev/null

# python3's zipfile drops the file modes, so only the app's own exec bit is restored there: other
# bundled executables (e.g. createdump) stay non-executable on that path. Linux has no quarantine
# attribute, so there is no xattr step.
CHMOD=""
[[ $KIND == deb ]] || CHMOD="chmod +x $(printf '%q' "$APP")"
vm_user "mkdir -p $(printf '%q' "$DEST")
if command -v unzip >/dev/null 2>&1; then
  unzip -q -o $(printf '%q' "Downloads/$ZIP_NAME") -d $(printf '%q' "$DEST")
else
  python3 -m zipfile -e $(printf '%q' "Downloads/$ZIP_NAME") $(printf '%q' "$DEST")
fi
[ -f $(printf '%q' "$APP") ] || { echo $(printf '%q' "deploy: no $APP after unzip") >&2; exit 1; }
$CHMOD
echo \"deployed: \$HOME/\"$(printf '%q' "$APP")"
echo "deployed $VM_ROLE"

if [[ $KIND == deb ]]; then
  echo "note: the .deb is only copied; installing it needs root (pkexec/apt in the VM)"
  [[ $LAUNCH -eq 0 ]] || echo "note: --launch skipped for a .deb"
  exit 0
fi
[[ $LAUNCH -eq 1 ]] || exit 0

# --- launch ---------------------------------------------------------------------------------------

# The unit inherits the user manager's environment. Right after a cold start the GNOME session may
# not have imported DISPLAY/WAYLAND_DISPLAY yet: wait up to 60 s, then fall back to DISPLAY=:0
# (XWayland), which the Uno X11 host uses. The old unit is stopped and its failed state cleared first,
# then any stray PopGuy process is killed and awaited (up to 5 s), so two instances never overlap.
# The journal is read from the launch on, so an earlier run's lines don't show.
vm_user "for i in \$(seq 30); do
  env=\"\$(systemctl --user show-environment 2>/dev/null || true)\"
  grep -qE '^(DISPLAY|WAYLAND_DISPLAY)=' <<<\"\$env\" && break
  sleep 2
done
display=''
grep -q '^DISPLAY=' <<<\"\$env\" || display='--setenv=DISPLAY=:0'
systemctl --user stop $UNIT >/dev/null 2>&1 || true
systemctl --user reset-failed popguy-test >/dev/null 2>&1 || true
pkill -x -u \"\$USER\" $APP_EXE || true
for i in \$(seq 25); do
  pgrep -x -u \"\$USER\" $APP_EXE >/dev/null || break
  sleep 0.2
done
if pgrep -x -u \"\$USER\" $APP_EXE >/dev/null; then echo '$APP_EXE still running' >&2; exit 1; fi
since=\"\$(date '+%Y-%m-%d %H:%M:%S')\"
systemd-run --user --collect --unit $UNIT --property=KillMode=process \$display$SETENV_Q \"\$HOME/\"$(printf '%q' "$APP")$APP_ARGS_Q
sleep 5
echo \"$UNIT: \$(systemctl --user is-active $UNIT 2>/dev/null || true)\"
journalctl --user -u $UNIT --since \"\$since\" -n 80 --no-pager"
