#!/usr/bin/env bash
# Fixture test of the copy-in file selection (copyin.sh). No VM, no vmpal.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck disable=SC1091 # copyin.sh is shellchecked on its own
source "$HERE/copyin.sh"

T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
listing() { tar -tf "$1" | sed 's#^\./##' | sort | tr '\n' ' '; }

REPO="$T/repo"
mkdir -p "$REPO/sub" "$REPO/bin"
git -C "$REPO" init -q
git -C "$REPO" config user.email t@example.com
git -C "$REPO" config user.name t
echo ok >"$REPO/ok.txt"
echo secret >"$REPO/tracked.pem"
git -C "$REPO" add -f ok.txt tracked.pem
git -C "$REPO" commit -q -m fixture
COMMIT="$(git -C "$REPO" rev-parse HEAD)"
for f in x.key x.pem .env.local service-account-1.json sparkle_private_key_x u.p12 sub/ok.cs bin/out.dll; do
  echo data >"$REPO/$f"
done

# 1. working tree: denied names and build output out, the rest in (tracked.pem is tracked, so also out)
copyin_tar "$REPO" "" "$T/wt.tar"
got="$(listing "$T/wt.tar")"
[[ $got == "ok.txt sub/ok.cs " ]] || fail "working tree selection: '$got'"

# 2. --ref: the tracked secret is out
copyin_tar "$REPO" "$COMMIT" "$T/ref.tar"
got="$(listing "$T/ref.tar")"
[[ $got == "ok.txt " ]] || fail "ref selection: '$got'"

# 3. a deny glob from the array really matches
{ is_denied a.key && ! is_denied ok.txt; } || fail "is_denied"

# 4. case-insensitive names, .ssh, spaces, nested untracked repo (second fixture repo)
R2="$T/repo2"
mkdir -p "$R2/sub dir" "$R2/.ssh" "$R2/n"
git -C "$R2" init -q
git -C "$R2" config user.email t@example.com
git -C "$R2" config user.name t
for f in ok.txt Key.PEM .ENV.local ID_RSA .ssh/config credentials.json a.GPG "sub dir/ok file.txt" "sub dir/x.PEM"; do
  echo data >"$R2/$f"
done
git -C "$R2" add -f .
git -C "$R2" commit -q -m fixture2
COMMIT2="$(git -C "$R2" rev-parse HEAD)"
git -C "$R2/n" init -q
echo secret >"$R2/n/x.pem"
echo ok >"$R2/n/ok.txt"
want="ok.txt sub dir/ok file.txt "

copyin_tar "$R2" "" "$T/wt2.tar"
got="$(listing "$T/wt2.tar")"
[[ $got == "$want" ]] || fail "working tree (case, .ssh, space, nested repo): '$got'"

copyin_tar "$R2" "$COMMIT2" "$T/ref2.tar"
got="$(listing "$T/ref2.tar")"
[[ $got == "$want" ]] || fail "ref (case, .ssh, space): '$got'"

# 4b. names ending in .env, the extra secret files and dirs are out; look-alike normal names are kept
R3="$T/repo3"
mkdir -p "$R3/.kube" "$R3/.docker" "$R3/.azure"
git -C "$R3" init -q
git -C "$R3" config user.email t@example.com
git -C "$R3" config user.name t
for f in .azure.env .prod.env .preprod.env .duplication.env prod.env env.json .git-credentials .pgpass .pypirc \
  .htpasswd id_ecdsa id_dsa.pub k.ppk a.tfvars a.tfstate login.keychain-db c.ovpn .kube/config .docker/config.json \
  .azure/x.txt credentials CredentialStore.cs environment.cs Program.cs envelope.txt; do
  echo data >"$R3/$f"
done
git -C "$R3" add -f .
git -C "$R3" commit -q -m fixture3
COMMIT3="$(git -C "$R3" rev-parse HEAD)"
want="CredentialStore.cs envelope.txt environment.cs Program.cs "

copyin_tar "$R3" "" "$T/wt3.tar"
got="$(listing "$T/wt3.tar")"
[[ $got == "$want" ]] || fail "working tree (extra secret names): '$got'"

copyin_tar "$R3" "$COMMIT3" "$T/ref3.tar"
got="$(listing "$T/ref3.tar")"
[[ $got == "$want" ]] || fail "ref (extra secret names): '$got'"

# 5. is_denied leaves the caller's nocasematch setting alone
shopt -u nocasematch
is_denied Key.PEM
shopt -q nocasematch && fail "nocasematch leaked"
shopt -s nocasematch
is_denied x.key
shopt -q nocasematch || fail "nocasematch not restored when it was set"
shopt -u nocasematch

echo "PASS: buildvm copy-in selection"
