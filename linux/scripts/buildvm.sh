#!/usr/bin/env bash
# Builds PopGuy for Linux in the shared Linux build VMs (VMPal Agent OS, ubuntu:22.04).
#
#   buildvm.sh <arm64|amd64> setup             apt packages + .NET SDK (idempotent); no sync
#   buildvm.sh <arm64|amd64> sync              copy this checkout into /build/PopGuy/src
#   buildvm.sh <arm64|amd64> baseline          sync, run the Windows tests with no exclusions, print and save the failing
#                                               test names ($OUT/logs/baseline-<arch>.txt); always exit 0 when the tests ran
#   buildvm.sh <arm64|amd64> gate              sync, build linux/PopGuy.Linux.slnx with -warnaserror, run the Windows tests
#                                               (minus KNOWN_LINUX_FAILURES) and every linux/tests/*/*.csproj
#   buildvm.sh <arm64|amd64> publish [--debug] sync, self-contained publish of the Linux app, copied back to $OUT/publish/<rid>
#   buildvm.sh <arm64|amd64> smoke [<dir|.AppImage>]
#                                               run the app with --smoke under xvfb (a publish folder or an AppImage on this
#                                               Mac; with no argument the VM's own publish folder)
#   buildvm.sh <arm64|amd64> clean             empty the VM's build output (artifacts/, publish/), keep its caches and
#                                               SDK; prints the size before and after. No sync
#   buildvm.sh <arm64|amd64> spike <dir>       build a spike folder under $OUT/spikes/ in the VM, copy its output back
#   buildvm.sh <arm64|amd64> package           not implemented until phase 20
#
# --ref <sha|tag> (any mode that syncs): copy the files of that commit (git archive, same deny filter) instead of the working tree. A ship-*
# session always copies committed files: that commit, or HEAD.
#
# VM ids come from the registry linux-vms.conf (POPGUY_LINUX_VMS_CONF overrides its path). The script takes the Linux
# lock (vmlock.sh acquire + switch); when it was the one that created the lock, it releases it (and stops the VMs it
# started) on exit, otherwise the lock is left to its owner. POPGUY_SESSION is required. Exit codes: 75 lock held, 76 a
# Linux VM runs without a lock, 124 a VM command timed out.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
LOCK_FILE="$HOME/.vmpal-locks/linux.lock"
SSD=/Volumes/Thi2TB
REGISTRY="${POPGUY_LINUX_VMS_CONF:-$SSD/vmpal-build/linux-vms.conf}"
OUT="$SSD/vmpal-build/PopGuy"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
TIMEOUT="${POPGUY_GATE_TIMEOUT:-1800}s"

ROOT=/build/PopGuy
BUILD_USER="${BUILD_USER:-builder}"
DOTNET_SDK=10.0.402 # keep equal to linux/global.json
# sha256 of dotnet-install.sh, checked before every use. On a mismatch read the diff of the new script, then re-pin.
DOTNET_INSTALL_SHA256=082f7685e156738a1b2e2ed8381a621870d4ce8e8c59278034556f05c186eb2e
APP_PROJECT=linux/src/PopGuy.Linux.App/PopGuy.Linux.App.csproj
APP_TFM=net10.0-desktop
APP_EXE=PopGuy
WIN_TESTS=windows/tests/PopGuy.Tests/PopGuy.Tests.csproj
# The Windows tests that need a native LLM never run here.
TEST_FILTER='Category!=NativeLLM'
# DENY_GLOBS, is_denied and copyin_tar (the copy-in file selection; secrets never leave this Mac): copyin.sh.
# shellcheck disable=SC1091 # copyin.sh is shellchecked on its own
source "$SCRIPT_DIR/copyin.sh"
# Windows tests that fail on Linux, by FullyQualifiedName (filled from the 1.3 baseline runs).
# Empty since Phase 4. An entry here is a test that fails on Linux and has an owner task in the plan.
KNOWN_LINUX_FAILURES=()
# Publish properties: JIT for now (spike 2.6 decides about trimming and AOT). Everything that shapes the published app
# is here.
PUBLISH_PROPS=(--self-contained true)
# apt packages (phase 1 task 1.3 list).
APT_PACKAGES=(curl ca-certificates xz-utils python3 rsync xvfb xauth dbus dbus-x11 libx11-6 libxext6 libxi6 libxtst6
  libxfixes3 libxrandr2 libxcursor1 libxres1 libfontconfig1 libgl1 libicu70 libsecret-1-0 libespeak-ng1
  gstreamer1.0-plugins-base gstreamer1.0-plugins-good tesseract-ocr tesseract-ocr-eng at-spi2-core strace file
  desktop-file-utils appstream dpkg-dev apt-utils patchelf clang zlib1g-dev)

# Exported in every build-user command inside the VM.
ENV_PROLOGUE="export HOME=$ROOT/home DOTNET_ROOT=$ROOT/dotnet NUGET_PACKAGES=$ROOT/nuget/ \
DOTNET_CLI_HOME=$ROOT/home XDG_CACHE_HOME=$ROOT/cache PATH=$ROOT/dotnet:/usr/local/bin:/usr/bin:/bin \
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1"

usage() {
  echo "usage: POPGUY_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|baseline|gate|publish [--debug]|smoke [<dir|.AppImage>]|clean|spike <dir>> [--ref <sha|tag>]" >&2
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

# vm_root <script>: run a bash script in the VM as root (apt, mkdir, chown only).
vm_root() {
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc "set -eo pipefail; $1"
}

# vm_build <script>: run a bash script in the VM as BUILD_USER, with ENV_PROLOGUE. It starts in $ROOT:
# exec's working directory is /root, which BUILD_USER can't read (find fails to restore it).
vm_build() {
  local inner
  inner="$(printf '%q' "$ENV_PROLOGUE; set -eo pipefail; $1")"
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc \
    "cd $ROOT && setpriv --reuid=$BUILD_USER --regid=$BUILD_USER --init-groups env HOME=$ROOT/home /bin/bash -lc $inner"
}

# Fails when the build would run as root (expanded in the VM, hence the single quotes).
# shellcheck disable=SC2016
NOT_ROOT='[ "$(id -u)" != 0 ] || { echo "refusing to build as root" >&2; exit 1; }; echo "build user: $(whoami)"'

# --- arguments, checked before the lock or a VM is touched ---------------------------------------

ARCH="${1:-}"
MODE="${2:-}"
[[ $# -ge 2 ]] || usage
shift 2
case "$ARCH" in
  arm64) ROLE=build-arm64 RID=linux-arm64 ;;
  amd64) ROLE=build-amd64 RID=linux-x64 ;;
  *) usage ;;
esac

# --ref <sha|tag> may stand anywhere after the mode.
REF=""
REST=()
while [[ $# -gt 0 ]]; do
  if [[ $1 == --ref ]]; then
    [[ $# -ge 2 && -n $2 && $2 != -* ]] || usage
    REF="$2"
    shift 2
  else
    REST+=("$1")
    shift
  fi
done
set -- ${REST[@]+"${REST[@]}"}

CONFIG=Release
SMOKE_ARG=""
SPIKE_DIR=""
case "$MODE" in
  setup | sync | baseline | gate | clean) [[ $# -eq 0 ]] || usage ;;
  publish)
    [[ $# -eq 0 || ($# -eq 1 && $1 == --debug) ]] || usage
    [[ $# -eq 1 ]] && CONFIG=Debug
    ;;
  smoke)
    [[ $# -le 1 ]] || usage
    SMOKE_ARG="${1:-}"
    if [[ -n $SMOKE_ARG ]]; then
      [[ -d $SMOKE_ARG || ($SMOKE_ARG == *.AppImage && -f $SMOKE_ARG) ]] ||
        { echo "smoke: $SMOKE_ARG is not a folder or an .AppImage" >&2; exit 2; }
    fi
    ;;
  spike)
    [[ $# -eq 1 ]] || usage
    SPIKE_DIR="${1%/}"
    [[ -d $SPIKE_DIR ]] || { echo "spike: $SPIKE_DIR is not a folder" >&2; exit 2; }
    SPIKE_DIR="$(cd "$SPIKE_DIR" && pwd -P)"
    [[ $SPIKE_DIR == "$OUT/spikes/"* && ${SPIKE_DIR#"$OUT/spikes/"} != */* ]] ||
      { echo "spike: the folder must be a direct child of $OUT/spikes/" >&2; exit 2; }
    SPIKE_NAME="${SPIKE_DIR##*/}"
    [[ $SPIKE_NAME =~ ^[A-Za-z0-9._-]+$ ]] || { echo "spike: bad folder name $SPIKE_NAME" >&2; exit 2; }
    ;;
  package)
    echo "package: not implemented until phase 20" >&2
    exit 2
    ;;
  *) usage ;;
esac
SESSION="${POPGUY_SESSION:-}"
[[ -n $SESSION ]] || { echo "POPGUY_SESSION is required" >&2; exit 2; }

TOP="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel)"
COMMIT=""
if [[ -n $REF || $SESSION == ship-* ]]; then
  # A release builds one commit, never the working tree.
  COMMIT="$(git -C "$TOP" rev-parse --verify --quiet "${REF:-HEAD}^{commit}")" ||
    { echo "${REF:-HEAD} is not a commit in $TOP" >&2; exit 2; }
fi
if [[ $MODE == publish && -z $COMMIT && ! -f $TOP/$APP_PROJECT ]]; then
  echo "publish: $APP_PROJECT not found in $TOP" >&2
  exit 1
fi

# --- preflight ------------------------------------------------------------------------------------

[[ -d $SSD ]] || not_ready "$SSD is not mounted"
[[ -f $REGISTRY ]] || not_ready "no $ROLE in linux-vms.conf"
VM="$(sed -n "s/^$ROLE=//p" "$REGISTRY" | head -n 1)"
[[ -n $VM ]] || not_ready "no $ROLE in linux-vms.conf"
vmpal info "$VM" --json >/dev/null 2>&1 || not_ready "VMPal does not know the $ROLE VM $VM"
mkdir -p "$OUT/incoming" "$OUT/logs" "$OUT/publish" "$OUT/spikes"

# The lock: released on exit only when this run created it (a lock that already was this session's stays).
TOOK_LOCK=1
[[ ! -f $LOCK_FILE ]] || TOOK_LOCK=0
"$VMLOCK" acquire "buildvm $ARCH $MODE"
if [[ $TOOK_LOCK -eq 1 ]]; then
  release_lock() { "$VMLOCK" release || true; }
  trap release_lock EXIT
fi
"$VMLOCK" switch "$VM"

# Busy: another controller, a mask, or no command execution. The CLI status has no exec-jobs field,
# so running exec jobs are left to the Linux lock and the caller's vmpal_status.
STATUS="$(vmpal status "$VM" --json)" || not_ready "$ROLE VM $VM has no status"
BUSY="$(jq -r '[
    (if .controller != "free" then "controller " + (.controller | tostring) else empty end),
    (if (.mask.state // "off") != "off" then "mask " + .mask.state else empty end),
    (if .executionAvailable != true then "no command execution" else empty end)
  ] | join(", ")' <<<"$STATUS")"
[[ -z $BUSY ]] || not_ready "$ROLE VM $VM is busy: $BUSY"

# --- modes ----------------------------------------------------------------------------------------

# sync: tar this checkout's files (or a commit's), copy the tar in, mirror it into $ROOT/src, chown to BUILD_USER.
do_sync() {
  local tar="$OUT/incoming/src-$ARCH.tar"
  # Working tree or --ref commit, both without build output, node_modules or secrets (copyin.sh).
  copyin_tar "$TOP" "$COMMIT" "$tar"
  vmpal cp "$tar" "$VM:$ROOT/incoming/src.tar" >/dev/null
  vm_root "mkdir -p $ROOT/incoming/tree $ROOT/src
find $ROOT/incoming/tree -mindepth 1 -delete
tar --warning=no-unknown-keyword -xf $ROOT/incoming/src.tar -C $ROOT/incoming/tree
rsync -a --delete $ROOT/incoming/tree/ $ROOT/src/
find $ROOT/incoming/tree -mindepth 1 -delete
chown -R $BUILD_USER:$BUILD_USER $ROOT
# GlyphCoverageTests walks up from the test binaries (under $ROOT/artifacts) to a folder holding windows/PopGuy.slnx.
ln -sfn $ROOT/src/windows $ROOT/windows
echo \"synced \$(find $ROOT/src -type f | wc -l) files into $ROOT/src\""
}

do_setup() {
  vm_root "id $BUILD_USER >/dev/null 2>&1 || { echo 'not ready: no build user $BUILD_USER in the VM' >&2; exit 1; }
missing=''
for p in ${APT_PACKAGES[*]}; do
  dpkg-query -W -f='\${Status}' \"\$p\" 2>/dev/null | grep -q 'install ok installed' || missing=\"\$missing \$p\"
done
if [ -z \"\$missing\" ]; then
  echo 'apt: already installed (${#APT_PACKAGES[@]} packages)'
else
  echo \"apt: installing\$missing\"
  apt-get update -q
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends \$missing
fi
mkdir -p $ROOT/src $ROOT/dotnet $ROOT/nuget $ROOT/artifacts $ROOT/home $ROOT/cache $ROOT/publish $ROOT/spikes $ROOT/incoming
chown -R $BUILD_USER:$BUILD_USER $ROOT"
  vm_build "$NOT_ROOT
if [ \"\$(dotnet --version 2>/dev/null || true)\" = '$DOTNET_SDK' ]; then
  echo 'dotnet: SDK $DOTNET_SDK already installed'
else
  echo 'dotnet: installing SDK $DOTNET_SDK'
  f=$ROOT/cache/dotnet-install.sh
  if ! echo '$DOTNET_INSTALL_SHA256  '\"\$f\" | sha256sum --check --status 2>/dev/null; then
    curl --proto '=https' -fsSL https://dot.net/v1/dotnet-install.sh -o \"\$f.part\"
    mv \"\$f.part\" \"\$f\"
  fi
  echo '$DOTNET_INSTALL_SHA256  '\"\$f\" | sha256sum --check --quiet ||
    { echo 'dotnet-install.sh does not match the pinned sha256: read its diff, then re-pin DOTNET_INSTALL_SHA256' >&2; exit 1; }
  bash \"\$f\" --version $DOTNET_SDK --install-dir $ROOT/dotnet --no-path
fi
dotnet --version"
}

do_gate() {
  local log="$OUT/logs/gate-$ARCH.log" filter="$TEST_FILTER" run_args="" f rc=0 uno
  do_sync
  for f in ${KNOWN_LINUX_FAILURES[@]+"${KNOWN_LINUX_FAILURES[@]}"}; do
    filter="$filter&FullyQualifiedName!=$f"
  done
  [[ $ARCH == amd64 ]] && run_args="-- xUnit.MaxParallelThreads=1"
  vm_build "$NOT_ROOT
cd $ROOT/src/linux
dotnet build PopGuy.Linux.slnx --artifacts-path $ROOT/artifacts -warnaserror -nologo -v:minimal" 2>&1 | tee "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: build failed ($rc), log $log" >&2; exit "$rc"; }
  uno="$({ grep -iE 'warning UNO0001' "$log" || true; } | sort -u | wc -l | tr -d ' ')"
  echo "UNO0001 $uno"
  vm_build "$NOT_ROOT
cd $ROOT/src
for p in linux/tests/*/*.csproj; do
  [ -e \"\$p\" ] || continue
  dotnet test \"\$p\" --artifacts-path $ROOT/artifacts -nologo $run_args </dev/null
done
dotnet test $WIN_TESTS --filter $(printf '%q' "$filter") \
  --artifacts-path $ROOT/artifacts -nologo $run_args" 2>&1 | tee -a "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: tests failed ($rc), log $log" >&2; exit "$rc"; }
  # popguy-edit: self-contained single file for this arch's RID (the Terminal Composer's $VISUAL editor).
  vm_build "$NOT_ROOT
cd $ROOT/src
rm -rf $ROOT/publish-edit/$RID
dotnet publish windows/src/PopGuy.Edit/PopGuy.Edit.csproj -c Release -r $RID --artifacts-path $ROOT/artifacts \
  -o $ROOT/publish-edit/$RID -nologo -v:minimal
test -s $ROOT/publish-edit/$RID/popguy-edit
echo 'POPGUY-EDIT OK $RID'" 2>&1 | tee -a "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: popguy-edit publish failed ($rc), log $log" >&2; exit "$rc"; }
  echo "LINUX GATE OK $ARCH"
}

# baseline: the Windows tests with no exclusions; the failing test names are printed and saved, the run does not fail.
do_baseline() {
  local log="$OUT/logs/baseline-$ARCH.log" list="$OUT/logs/baseline-$ARCH.txt" run_args="" rc=0
  do_sync
  [[ $ARCH == amd64 ]] && run_args="-- xUnit.MaxParallelThreads=1"
  vm_build "$NOT_ROOT
cd $ROOT/src
dotnet test $WIN_TESTS --artifacts-path $ROOT/artifacts -nologo --logger \"console;verbosity=normal\" $run_args" \
    2>&1 | tee "$log" || rc=$?
  # A run without a test summary never ran the tests (build error, timeout): that is a failure, not a baseline.
  grep -qE '^(Passed|Failed)!|^Total tests:' "$log" || { echo "baseline: no test summary in $log (exit $rc)" >&2; exit 1; }
  sed -n 's/^ *Failed \(.*\) \[[^]]*\]$/\1/p' "$log" | sort -u >"$list"
  echo "baseline: $(wc -l <"$list" | tr -d ' ') failing tests, saved in $list"
  cat "$list"
}

# publish_script: the VM script that publishes the app into $ROOT/publish/$RID.
publish_script() {
  cat <<EOF
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -f $APP_TFM -r $RID ${PUBLISH_PROPS[*]} \
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal
EOF
}

do_publish() {
  do_sync
  vm_build "$NOT_ROOT
$(publish_script)
tar -C $ROOT/publish -cf $ROOT/publish/$RID.tar $RID"
  vmpal cp "$VM:$ROOT/publish/$RID.tar" "$OUT/incoming/$RID.tar" >/dev/null
  rm -rf -- "${OUT:?}/publish/${RID:?}"
  tar -xf "$OUT/incoming/$RID.tar" -C "$OUT/publish"
  echo "$OUT/publish/$RID"
}

# clear_appimage_magic <file>, run in the VM: zeroes the "AI\x02" in an AppImage's ELF header. With them the amd64 VM
# (Rosetta) can't run the file ("Exec format error"), probably because its binfmt entry expects zeros there.
clear_appimage_magic() {
  printf '\0\0\0' | dd of="$1" bs=1 seek=8 conv=notrunc status=none
}

do_smoke() {
  local dir="$ROOT/publish/$RID" app="./$APP_EXE" log="$OUT/logs/smoke-$ARCH.log" rc=0 name
  if [[ -d $SMOKE_ARG ]]; then
    (cd "$SMOKE_ARG/.." && COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -cf "$OUT/incoming/smoke.tar" "$(basename "$SMOKE_ARG")")
    name="$(basename "$SMOKE_ARG")"
    vmpal cp "$OUT/incoming/smoke.tar" "$VM:$ROOT/incoming/smoke.tar" >/dev/null
    vm_root "mkdir -p $ROOT/publish/smoke
find $ROOT/publish/smoke -mindepth 1 -delete
tar --warning=no-unknown-keyword -xf $ROOT/incoming/smoke.tar -C $ROOT/publish/smoke
chown -R $BUILD_USER:$BUILD_USER $ROOT/publish/smoke"
    dir="$ROOT/publish/smoke/$name"
  elif [[ -n $SMOKE_ARG ]]; then
    name="$(basename "$SMOKE_ARG")"
    vm_root "mkdir -p $ROOT/publish/smoke
find $ROOT/publish/smoke -mindepth 1 -delete"
    vmpal cp "$SMOKE_ARG" "$VM:$ROOT/publish/smoke/$name" >/dev/null
    vm_root "$(declare -f clear_appimage_magic)
clear_appimage_magic $(printf '%q' "$ROOT/publish/smoke/$name")
chown -R $BUILD_USER:$BUILD_USER $ROOT/publish/smoke && chmod +x $(printf '%q' "$ROOT/publish/smoke/$name")"
    dir="$ROOT/publish/smoke" app="./$name"
  fi
  vm_build "$NOT_ROOT
export APPIMAGE_EXTRACT_AND_RUN=1
XDG_CONFIG_HOME=\$(mktemp -d $ROOT/home/smoke.XXXXXX)
export XDG_CONFIG_HOME
trap 'rm -rf \"\$XDG_CONFIG_HOME\"' EXIT
cd $(printf '%q' "$dir")
[ -x $(printf '%q' "$app") ] || { printf 'smoke: no %s in %s\n' $(printf '%q' "$app") $(printf '%q' "$dir") >&2; exit 1; }
dbus-run-session -- xvfb-run -a timeout --kill-after=5 90 $(printf '%q' "$app") --smoke" 2>&1 | tee "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "smoke: the app exited with $rc, log $log" >&2; exit "$rc"; }
  echo "LINUX SMOKE OK $ARCH"
}

# spike: $OUT/spikes/<name> is built in the VM as BUILD_USER (its one .csproj or .slnx), its output copied back to
# $OUT/spikes/<name>/out.
do_spike() {
  local name="$SPIKE_NAME" tar="$OUT/incoming/spike-$ARCH.tar" out="$OUT/spikes/$SPIKE_NAME/out"
  (cd "$OUT/spikes" && COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata --exclude "$name/out" --exclude bin \
    --exclude obj -cf "$tar" "$name")
  vmpal cp "$tar" "$VM:$ROOT/incoming/spike.tar" >/dev/null
  vm_root "mkdir -p $ROOT/spikes
rm -rf $ROOT/spikes/$name
tar --warning=no-unknown-keyword -xf $ROOT/incoming/spike.tar -C $ROOT/spikes
chown -R $BUILD_USER:$BUILD_USER $ROOT/spikes"
  vm_build "$NOT_ROOT
cd $ROOT/spikes/$name
set -- *.slnx *.sln *.csproj
for p in \"\$@\"; do [ -e \"\$p\" ] && break; done
[ -e \"\$p\" ] || { echo 'spike: no .slnx, .sln or .csproj in the folder' >&2; exit 1; }
dotnet build \"\$p\" -c Release -o $ROOT/spikes/$name/out -nologo -v:minimal
tar -C $ROOT/spikes/$name -cf $ROOT/spikes/$name-out.tar out"
  vmpal cp "$VM:$ROOT/spikes/$name-out.tar" "$OUT/incoming/spike-out-$ARCH.tar" >/dev/null
  rm -rf -- "$out"
  tar -xf "$OUT/incoming/spike-out-$ARCH.tar" -C "$OUT/spikes/$name"
  echo "$out"
}

do_clean() {
  vm_root "echo \"before: \$(du -sh $ROOT)\"
for d in $ROOT/artifacts $ROOT/publish; do
  [ ! -d \$d ] || find \$d -mindepth 1 -delete
done
echo \"after: \$(du -sh $ROOT)\""
}

case "$MODE" in
  setup) do_setup ;;
  sync) do_sync ;;
  baseline) do_baseline ;;
  gate) do_gate ;;
  publish) do_publish ;;
  smoke) do_smoke ;;
  spike) do_spike ;;
  clean) do_clean ;;
esac
