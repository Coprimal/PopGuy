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
#   buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>]
#                                               self-contained publish, then the AppImage and the .deb in $OUT/release/v<x.y.z>
#                                               (the version of the App csproj), PopGuy-linux-<x86_64|aarch64>.AppImage and
#                                               PopGuy-linux-<amd64|arm64>.deb. --debug and --version (test builds) write to
#                                               $OUT/release/test-<x.y.z> instead, so a test package never overwrites a release
#                                               asset or SHA256SUMS-linux.txt. all: deletes both arches' old files, then arm64,
#                                               then amd64, then SHA256SUMS-linux.txt over the four files. One arch: the other
#                                               arch's files stay, SHA256SUMS-linux.txt is deleted. The package checks (desktop
#                                               file, metainfo, .deb listing, rpath, popguy-edit) run in the VM and fail the run.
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
# Publish properties: ReadyToRun (spike 2.6: cold start -30.6 %, compressed package +24.7 %; NativeAOT not adopted).
# Everything that shapes the published app is here.
PUBLISH_PROPS=(--self-contained true -p:PublishReadyToRun=true)
# The AppImage tools (the tags are releases, but GitHub does not lock their assets). The sha256 per arch are set with the
# arch below. Same tools, versions and hashes as EchoDiar's linux/scripts/buildvm.sh pins (checked there against the
# release assets); re-pin both together.
APPIMAGETOOL_RELEASE=https://github.com/AppImage/appimagetool/releases/download/1.9.1
APPIMAGE_RUNTIME_RELEASE=https://github.com/AppImage/type2-runtime/releases/download/20251108
# The shared version (bump-version.sh writes it), and the icon the hicolor sizes are scaled from.
VERSION_FILE=windows/src/PopGuy.App/PopGuy.App.csproj
ICON_SOURCE=windows/src/PopGuy.App/Assets/AppIcon.png
ICON_SIZES=(16 24 32 48 64 128 256)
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
  echo "       POPGUY_SESSION=<session> buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>] [--ref <sha|tag>]" >&2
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

# Released on exit by the run that created the lock (stops the VMs it started).
release_lock() { "$VMLOCK" release || true; }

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
  arm64)
    ROLE=build-arm64 RID=linux-arm64
    APPIMAGE_ARCH=aarch64 FILE_ARCH=aarch64
    APPIMAGETOOL_SHA256=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
    APPIMAGE_RUNTIME_SHA256=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
    ;;
  amd64)
    ROLE=build-amd64 RID=linux-x64
    APPIMAGE_ARCH=x86_64 FILE_ARCH=x86-64
    APPIMAGETOOL_SHA256=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
    APPIMAGE_RUNTIME_SHA256=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
    ;;
  all) [[ $MODE == package ]] || usage ;;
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
VERSION=""
RELEASE_PREFIX=v
PACKAGE_ARGS=() # handed to each arch by "all"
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
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --debug)
          CONFIG=Debug RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--debug)
          ;;
        --version)
          [[ $# -ge 2 && -n $2 ]] || usage
          VERSION="$2" RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--version "$2")
          shift
          ;;
        *) usage ;;
      esac
      shift
    done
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
if [[ $MODE == package ]]; then
  if [[ -z $VERSION ]]; then
    # The version macOS, Windows and Linux share, from the sources do_sync copies.
    if [[ -n $COMMIT ]]; then VERSION_XML="$(git -C "$TOP" show "$COMMIT:$VERSION_FILE")"; else VERSION_XML="$(<"$TOP/$VERSION_FILE")"; fi
    VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' <<<"$VERSION_XML" | head -n 1)"
  fi
  [[ $VERSION =~ ^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "package: \"$VERSION\" is not a version x.y.z" >&2; exit 2; }
  RELEASE_DIR="$OUT/release/$RELEASE_PREFIX$VERSION"
  [[ -z $COMMIT ]] || PACKAGE_ARGS+=(--ref "$COMMIT")
  if [[ $ARCH == all ]]; then
    [[ -d $SSD ]] || not_ready "$SSD is not mounted"
    # The lock first: the files may be those of another session's run. Released on exit only when this run created it.
    TOOK_LOCK=1
    [[ ! -f $LOCK_FILE ]] || TOOK_LOCK=0
    "$VMLOCK" acquire "buildvm all package"
    [[ $TOOK_LOCK -eq 0 ]] || trap release_lock EXIT
    # Both arches' files before either build: a run that fails half-way leaves no file of an earlier one.
    FILES=("PopGuy-linux-"{aarch64,x86_64}.AppImage "PopGuy-linux-"{arm64,amd64}.deb)
    mkdir -p "$RELEASE_DIR"
    (cd "$RELEASE_DIR" && rm -f -- "${FILES[@]}" SHA256SUMS-linux.txt)
    for ARCH in arm64 amd64; do
      "${BASH_SOURCE[0]}" "$ARCH" package ${PACKAGE_ARGS[@]+"${PACKAGE_ARGS[@]}"}
    done
    SUMS="$(cd "$RELEASE_DIR" && shasum -a 256 -- "${FILES[@]}")"
    tee "$RELEASE_DIR/SHA256SUMS-linux.txt" <<<"$SUMS"
    echo "$RELEASE_DIR"
    exit 0
  fi
  APPIMAGE="PopGuy-linux-$APPIMAGE_ARCH.AppImage"
  DEB="PopGuy-linux-$ARCH.deb"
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
[[ $TOOK_LOCK -eq 0 ]] || trap release_lock EXIT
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

# publish_script [<dotnet argument>]: the VM script that publishes the app into $ROOT/publish/$RID, with popguy-edit (the
# Terminal Composer's $VISUAL editor, a self-contained single file of this RID) beside it.
publish_script() {
  cat <<EOF
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -f $APP_TFM -r $RID ${PUBLISH_PROPS[*]} \
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal $*
rm -rf $ROOT/publish-edit/$RID
dotnet publish windows/src/PopGuy.Edit/PopGuy.Edit.csproj -c Release -r $RID --artifacts-path $ROOT/artifacts \
  -o $ROOT/publish-edit/$RID -nologo -v:minimal
install -m 755 $ROOT/publish-edit/$RID/popguy-edit $ROOT/publish/$RID/popguy-edit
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

# fetch_pinned <sha256> <url> <file>, run in the VM: downloads <file> once, and checks its sha256 on every use.
fetch_pinned() {
  if ! echo "$1  $3" | sha256sum --check --status 2>/dev/null; then
    echo "downloading ${3##*/}"
    curl --proto '=https' -fsSL -o "$3.part" "$2"
    echo "$1  $3.part" | sha256sum --check --quiet
    mv "$3.part" "$3"
  fi
}

# bundle_tesseract <appdir>, run in the VM: the VM's tesseract, the shared libraries it needs (ldd, without glibc) and
# eng.traineddata into <appdir>/usr/{bin,lib,share/tesseract-ocr/tessdata}. Nothing sets LD_LIBRARY_PATH: the binary finds
# the libraries through its rpath, and each library finds its own dependencies through its own (so the bundled 22.04
# libraries never shadow the system's for the .NET app). The packages' copyright files and source pointers go to
# <appdir>/usr/share/doc/popguy/tesseract.
bundle_tesseract() {
  local appdir="$1" tess lib name data doc
  tess="$(command -v tesseract)" || { echo "package: no tesseract in the VM" >&2; exit 1; }
  install -D -m 755 "$tess" "$appdir/usr/bin/tesseract"
  mkdir -p "$appdir/usr/lib"
  while read -r lib; do
    name="${lib##*/}"
    case "$name" in
      ld-linux* | libc.so.* | libm.so.* | libdl.so.* | libpthread.so.* | librt.so.* | libresolv.so.* | libutil.so.* | libnss_*) continue ;;
    esac
    install -m 644 "$(readlink -f "$lib")" "$appdir/usr/lib/$name"
  done < <(ldd "$tess" | awk '$2 == "=>" && $3 ~ /^\// { print $3 }')
  data="$(dirname "$(find /usr/share/tesseract-ocr -name eng.traineddata | sort | head -n 1)")"
  [[ -f $data/eng.traineddata && -f $data/configs/tsv ]] ||
    { echo "package: no eng.traineddata with configs/tsv under /usr/share/tesseract-ocr" >&2; exit 1; }
  install -D -m 644 "$data/eng.traineddata" "$appdir/usr/share/tesseract-ocr/tessdata/eng.traineddata"
  cp -R "$data/configs" "$appdir/usr/share/tesseract-ocr/tessdata/configs"
  [[ ! -d $data/tessconfigs ]] || cp -R "$data/tessconfigs" "$appdir/usr/share/tesseract-ocr/tessdata/tessconfigs"
  # shellcheck disable=SC2016 # patchelf's literal $ORIGIN
  patchelf --set-rpath '$ORIGIN/../lib' "$appdir/usr/bin/tesseract"
  for lib in "$appdir"/usr/lib/*; do
    # shellcheck disable=SC2016
    patchelf --set-rpath '$ORIGIN' "$lib"
  done
  doc="$appdir/usr/share/doc/popguy/tesseract"
  mkdir -p "$doc"
  { for lib in "$appdir"/usr/bin/tesseract "$appdir"/usr/lib/*; do printf '*/%s\n' "${lib##*/}"; done; } |
    { xargs dpkg -S 2>/dev/null || true; } | cut -d: -f1 | tr ',' '\n' | tr -d ' ' | sort -u >"$doc/packages"
  [[ -s $doc/packages ]] || { echo "package: no dpkg package found for the bundled tesseract files" >&2; exit 1; }
  while read -r name; do
    [[ ! -f /usr/share/doc/$name/copyright ]] || install -D -m 644 "/usr/share/doc/$name/copyright" "$doc/$name.copyright"
  done <"$doc/packages"
  {
    echo "usr/bin/tesseract, usr/lib and usr/share/tesseract-ocr hold unmodified files of these Ubuntu 22.04 packages (only the rpath was changed). Their sources:"
    # shellcheck disable=SC2016 # dpkg-query's fields
    xargs dpkg-query -W -f '${Package} ${Version}: https://launchpad.net/ubuntu/+source/${source:Package}/${source:Version}\n' <"$doc/packages"
  } >"$doc/SOURCE.txt"
  rm "$doc/packages"
}

# package_in_vm, run in the VM: makes $APPIMAGE and $DEB in $ROOT/publish/package from the published app
# ($ROOT/publish/$RID) and the icons scaled on the Mac ($ROOT/incoming/icons/<size>.png), then checks both. The AppImage
# holds the app in usr/bin (AppRun starts usr/bin/PopGuy) with the bundled tesseract; the .deb holds it in /usr/lib/popguy
# and relies on Depends for tesseract.
package_in_vm() {
  local work="$ROOT/publish/package" src="$ROOT/src" pub="$ROOT/publish/$RID" id=dinh.thi.PopGuy uuid=popguy-helper@coprimal.dev
  local tool="$ROOT/cache/appimagetool-${APPIMAGETOOL_RELEASE##*/}-$APPIMAGE_ARCH"
  local runtime="$ROOT/cache/appimage-runtime-${APPIMAGE_RUNTIME_RELEASE##*/}-$APPIMAGE_ARCH"
  local appdir="$work/AppDir" deb="$work/deb" check="$work/check" icons="$ROOT/incoming/icons" tree f s list sq rc out
  local conffiles=(/etc/apt/sources.list.d/popguy.sources /etc/apt/keyrings/popguy-archive-keyring.pgp)
  local want=(usr/lib/popguy usr/lib/popguy/PopGuy usr/lib/popguy/popguy-edit usr/bin/popguy usr/bin/popguy-edit
    "usr/share/applications/$id.desktop" "usr/share/metainfo/$id.metainfo.xml" "usr/share/gnome-shell/extensions/$uuid"
    "usr/share/gnome-shell/extensions/$uuid/metadata.json" "${conffiles[@]#/}")
  for s in "${ICON_SIZES[@]}"; do want+=("usr/share/icons/hicolor/${s}x$s/apps/$id.png"); done
  fail() { echo "package: $*" >&2; exit 1; }
  rm -rf "${work:?}"
  mkdir -p "$appdir/usr/bin" "$deb/usr/lib" "$deb/usr/bin" "$deb/usr/share/gnome-shell/extensions" "$deb/DEBIAN"

  # The app reports its assembly version, so read it from the built file.
  list="$(python3 -I -c 'import sys
data, key = open(sys.argv[1], "rb").read(), "Assembly Version".encode("utf-16-le")
at = data.rindex(key) + len(key)
print(data[at:at + 60].decode("utf-16-le").strip("\0").split("\0")[0])' "$pub/PopGuy.dll")"
  echo "PopGuy.dll: version $list"
  [[ $list == "$VERSION.0" ]] || fail "PopGuy.dll is $list, not $VERSION.0"

  # The app folder: only this RID's natives; no symbols in a Release.
  cp -a "$pub/." "$appdir/usr/bin/"
  [[ ! -d $appdir/usr/bin/runtimes ]] || find "$appdir/usr/bin/runtimes" -mindepth 1 -maxdepth 1 ! -name "$RID" -exec rm -r {} +
  [[ $CONFIG == Debug ]] || find "$appdir/usr/bin" -name '*.pdb' -delete
  [[ -x $appdir/usr/bin/PopGuy && -x $appdir/usr/bin/popguy-edit ]] || fail "the publish folder has no PopGuy or popguy-edit"
  cp -a "$appdir/usr/bin" "$deb/usr/lib/popguy"

  for tree in "$appdir" "$deb"; do
    install -D "$src/linux/packaging/$id.desktop" "$tree/usr/share/applications/$id.desktop"
    install -D "$src/linux/packaging/$id.metainfo.xml" "$tree/usr/share/metainfo/$id.metainfo.xml"
    for s in "${ICON_SIZES[@]}"; do
      install -D "$icons/$s.png" "$tree/usr/share/icons/hicolor/${s}x$s/apps/$id.png"
    done
    install -D "$src/LICENSE" "$tree/usr/share/doc/popguy/copyright"
  done

  # The .deb: the system's tesseract (Depends), the GNOME extension in the system's folder, the launcher and the apt source.
  [[ -d $deb/usr/lib/popguy/gnome-extension/$uuid ]] || fail "the publish folder has no gnome-extension/$uuid"
  mv "$deb/usr/lib/popguy/gnome-extension/$uuid" "$deb/usr/share/gnome-shell/extensions/"
  rmdir "$deb/usr/lib/popguy/gnome-extension"
  install "$src/linux/packaging/deb/popguy" "$deb/usr/bin/popguy"
  ln -s ../lib/popguy/popguy-edit "$deb/usr/bin/popguy-edit"
  # Its apt source and keyring as conffiles: dpkg keeps a user's edit, "Enabled: no" or deletion; a purge removes them.
  install -D -m 644 "$src/linux/packaging/deb/popguy.sources" "$deb/etc/apt/sources.list.d/popguy.sources"
  install -D -m 644 "$src/linux/packaging/deb/popguy-archive-keyring.pgp" "$deb/etc/apt/keyrings/popguy-archive-keyring.pgp"
  printf '%s\n' "${conffiles[@]}" >"$deb/DEBIAN/conffiles"

  # The AppImage: AppRun, the desktop file and the icon at its root, the bundled tesseract.
  install "$src/linux/packaging/AppRun" "$appdir/AppRun"
  sed -i 's/^Exec=.*/Exec=AppRun %u/' "$appdir/usr/share/applications/$id.desktop"
  cp "$appdir/usr/share/applications/$id.desktop" "$appdir/"
  cp "$icons/256.png" "$appdir/$id.png"
  cp "$icons/256.png" "$appdir/.DirIcon"
  bundle_tesseract "$appdir"

  for tree in "$appdir" "$deb"; do
    find "$tree" -type d -exec chmod 755 {} +
    find "$tree" -type f -exec chmod 644 {} +
    for f in AppRun usr/bin/PopGuy usr/bin/popguy-edit usr/bin/createdump usr/bin/tesseract usr/bin/popguy \
      usr/lib/popguy/PopGuy usr/lib/popguy/popguy-edit usr/lib/popguy/createdump; do
      [[ ! -f $tree/$f ]] || chmod 755 "$tree/$f"
    done
    desktop-file-validate "$tree/usr/share/applications/$id.desktop"
    appstreamcli validate --no-net "$tree/usr/share/metainfo/$id.metainfo.xml"
  done
  [[ -z "$(find "$appdir" -name 'libwayland*')" ]] || fail "libwayland must come from the system"

  # The .deb.
  sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$ARCH/" -e "s/@INSTALLED_SIZE@/$(du -sk --exclude=DEBIAN "$deb" | cut -f1)/" \
    "$src/linux/packaging/deb/control.in" >"$deb/DEBIAN/control"
  cd "$work"
  dpkg-deb --build --root-owner-group deb "$DEB"
  dpkg-deb -I "$DEB"
  list="$(dpkg-deb -c "$DEB")"
  [[ "$(awk '{ print $2 }' <<<"$list" | sort -u)" == root/root ]] || fail "$DEB has files not owned by root"
  [[ "$(dpkg-deb -I "$DEB" conffiles)" == "$(printf '%s\n' "${conffiles[@]}")" ]] || fail "$DEB conffiles are not ${conffiles[*]}"
  for f in "${want[@]}"; do
    awk -v p="./$f" '$6 == p || $6 == p "/" { found = 1 } END { exit !found }' <<<"$list" || fail "$DEB lists no $f"
  done
  for f in "${conffiles[@]}"; do
    awk -v f=".$f" '$1 == "-rw-r--r--" && $2 == "root/root" && $6 == f { found = 1 } END { exit !found }' <<<"$list" ||
      fail "$DEB lacks $f as -rw-r--r-- root/root"
  done
  awk '$6 == "./usr/lib/popguy/popguy-edit" && $1 ~ /^-..x/ { found = 1 } END { exit !found }' <<<"$list" ||
    fail "/usr/lib/popguy/popguy-edit is not executable in $DEB"
  ! grep -q 'tesseract' <<<"$list" || fail "$DEB bundles tesseract"

  # The AppImage.
  fetch_pinned "$APPIMAGETOOL_SHA256" "$APPIMAGETOOL_RELEASE/appimagetool-$APPIMAGE_ARCH.AppImage" "$tool"
  fetch_pinned "$APPIMAGE_RUNTIME_SHA256" "$APPIMAGE_RUNTIME_RELEASE/runtime-$APPIMAGE_ARCH" "$runtime"
  install "$tool" "$work/appimagetool"
  clear_appimage_magic "$work/appimagetool"
  # No FUSE in the VM. appstreamcli ran above: appimagetool looks only for *.appdata.xml.
  ARCH="$APPIMAGE_ARCH" APPIMAGE_EXTRACT_AND_RUN=1 ./appimagetool --no-appstream --runtime-file "$runtime" AppDir "$APPIMAGE"
  [[ "$(od -An -tx1 -j8 -N3 "$APPIMAGE" | tr -d ' \n')" == 414902 ]] || fail "$APPIMAGE has lost its AppImage magic"
  grep -q "$FILE_ARCH" <<<"$(file -b "$APPIMAGE")" || fail "$APPIMAGE is not $FILE_ARCH: $(file -b "$APPIMAGE")"

  # Checks on the files as shipped: the AppImage extracted from a copy (the amd64 VM runs through Rosetta, which can't
  # run a file with the AppImage magic, so only this copy loses it), and the .deb unpacked.
  mkdir -p "$check/appimage" "$check/deb"
  cp "$APPIMAGE" "$check/appimage/$APPIMAGE"
  [[ $ARCH != amd64 ]] || clear_appimage_magic "$check/appimage/$APPIMAGE"
  chmod +x "$check/appimage/$APPIMAGE"
  (cd "$check/appimage" && "./$APPIMAGE" --appimage-extract >/dev/null)
  dpkg-deb -x "$DEB" "$check/deb"
  sq="$check/appimage/squashfs-root"
  for f in "$sq/usr/bin/PopGuy" "$sq/usr/bin/tesseract" "$check/deb/usr/lib/popguy/PopGuy"; do
    grep -q "$FILE_ARCH" <<<"$(file -b "$f")" || fail "$f is not $FILE_ARCH: $(file -b "$f")"
  done
  for f in "$sq/usr/bin/popguy-edit" "$check/deb/usr/lib/popguy/popguy-edit"; do
    [[ -x $f ]] || fail "$f is not executable"
    rc=0
    out="$("$f" 2>&1)" || rc=$?
    [[ $rc -eq 2 && -n $out ]] || fail "$f with no argument exited $rc, not 2 with its usage line: $out"
    echo "${f#"$check"/}: $out"
  done
  [[ -L $check/deb/usr/bin/popguy-edit && "$(readlink "$check/deb/usr/bin/popguy-edit")" == ../lib/popguy/popguy-edit ]] ||
    fail "usr/bin/popguy-edit is not a symlink to ../lib/popguy/popguy-edit"
  # shellcheck disable=SC2016 # the literal rpath
  [[ "$(patchelf --print-rpath "$sq/usr/bin/tesseract")" == '$ORIGIN/../lib' ]] ||
    fail "tesseract has the rpath $(patchelf --print-rpath "$sq/usr/bin/tesseract")"
  for f in "$sq"/usr/lib/*; do
    # shellcheck disable=SC2016
    [[ "$(patchelf --print-rpath "$f")" == '$ORIGIN' ]] || fail "${f##*/} has the rpath $(patchelf --print-rpath "$f")"
  done
  list="$(ldd "$sq/usr/bin/tesseract")"
  ! grep -q 'not found' <<<"$list" || fail "tesseract has unresolved libraries: $(grep 'not found' <<<"$list")"
  for s in libtesseract liblept; do
    # ldd prints the rpath as written ($ORIGIN/../lib), so the path is normalised before the comparison.
    got="$(sed -nE "s/^[[:space:]]*${s}[^ ]* => ([^ ]+) .*/\1/p" <<<"$list" | head -n 1)"
    [[ -n $got && "$(realpath -m "$got")" == "$sq"/usr/lib/* ]] || fail "ldd resolves $s outside $sq/usr/lib: $(grep "$s" <<<"$list")"
  done
  [[ "$(TESSDATA_PREFIX=$sq/usr/share/tesseract-ocr/tessdata "$sq/usr/bin/tesseract" --list-langs | grep -cx eng)" == 1 ]] ||
    fail "the bundled tesseract does not list eng"
  rm -rf "${check:?}"
  ls -l "$work/$APPIMAGE" "$work/$DEB"
}

do_package() {
  local f s icons="$OUT/incoming/icons-$ARCH" png="$OUT/incoming/AppIcon-$ARCH.png"
  # The other arch's files stay and may be from an older run, so one arch never leaves checksums: only "all" writes them.
  mkdir -p "$RELEASE_DIR"
  (cd "$RELEASE_DIR" && rm -f -- "$APPIMAGE" "$DEB" SHA256SUMS-linux.txt)
  # A commit's files have its time, which can be older than the output of a later development build: MSBuild would then
  # take that output, made from other sources, as up to date.
  [[ -z $COMMIT ]] || do_clean
  do_sync
  # The hicolor icons, scaled here (sips) so the VM needs no image tool.
  rm -rf -- "${icons:?}"
  mkdir -p "$icons"
  if [[ -n $COMMIT ]]; then git -C "$TOP" show "$COMMIT:$ICON_SOURCE" >"$png"; else cp "$TOP/$ICON_SOURCE" "$png"; fi
  for s in "${ICON_SIZES[@]}"; do
    sips -z "$s" "$s" "$png" --out "$icons/$s.png" >/dev/null
  done
  (cd "$icons" && COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -cf "$OUT/incoming/icons-$ARCH.tar" ./*.png)
  vmpal cp "$OUT/incoming/icons-$ARCH.tar" "$VM:$ROOT/incoming/icons.tar" >/dev/null
  vm_root "rm -rf $ROOT/incoming/icons
mkdir -p $ROOT/incoming/icons
tar --warning=no-unknown-keyword -xf $ROOT/incoming/icons.tar -C $ROOT/incoming/icons
chown -R $BUILD_USER:$BUILD_USER $ROOT/incoming"
  vm_build "$NOT_ROOT
$(publish_script "-p:PopGuyVersion=$VERSION")"
  vm_build "$NOT_ROOT
$(declare -p ROOT RID ARCH CONFIG VERSION APPIMAGE DEB APPIMAGE_ARCH FILE_ARCH ICON_SIZES APPIMAGETOOL_RELEASE \
    APPIMAGETOOL_SHA256 APPIMAGE_RUNTIME_RELEASE APPIMAGE_RUNTIME_SHA256)
$(declare -f fetch_pinned clear_appimage_magic bundle_tesseract package_in_vm)
package_in_vm"
  for f in "$APPIMAGE" "$DEB"; do
    vmpal cp "$VM:$ROOT/publish/package/$f" "$RELEASE_DIR/$f" >/dev/null
  done
  # The published AppImage keeps its AppImage magic (bytes 8 to 10); only the in-VM copy loses it for Rosetta.
  [[ "$(od -An -tx1 -j8 -N3 "$RELEASE_DIR/$APPIMAGE" | tr -d ' \n')" == 414902 ]] ||
    { echo "package: $RELEASE_DIR/$APPIMAGE has no AppImage magic" >&2; exit 1; }
  echo "$RELEASE_DIR"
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
  package) do_package ;;
esac
