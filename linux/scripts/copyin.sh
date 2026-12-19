#!/usr/bin/env bash
# Copy-in file selection of buildvm.sh, sourced by it and by buildvm.test.sh. No VM, no vmpal.
# Never copied into a VM (secrets never leave this Mac): DENY_GLOBS match the basename, DENY_DIRS any path
# component, both case-insensitively (APFS is), by is_denied.
DENY_GLOBS=('*.p12' '*.pfx' '*.key' '*.pem' '*.p8' '*.keystore' '*.jks' '*.mobileprovision' '*.password'
  '.env*' '*.env' 'env.json' '.npmrc' '.netrc' 'id_rsa*' 'service-account*.json' 'sparkle_private_key*'
  'credentials' 'credentials.*' '*.gpg' '*.kdbx' '*.mobileconfig' '*_ed25519*'
  '.git-credentials' '.pgpass' '.pypirc' '.htpasswd' 'id_ecdsa*' 'id_dsa*' '*.ppk' '*.tfvars' '*.tfstate'
  '*.keychain*' '*.ovpn')
DENY_DIRS=('.ssh' '.aws' '.gnupg' '.kube' '.docker' '.azure')

# is_denied <path>: true when the basename matches a deny glob or a path component is a deny directory.
# nocasematch is set only inside, and the caller's setting is restored before returning.
is_denied() {
  local name="${1##*/}" g rc=1 saved
  saved="$(shopt -p nocasematch)" || true
  shopt -s nocasematch
  for g in "${DENY_GLOBS[@]}"; do
    # shellcheck disable=SC2053 # $g is a glob on purpose
    if [[ $name == $g ]]; then rc=0; break; fi
  done
  if ((rc != 0)); then
    for g in "${DENY_DIRS[@]}"; do
      # shellcheck disable=SC2053 # $g is a name on purpose
      if [[ /$1/ == */$g/* ]]; then rc=0; break; fi
    done
  fi
  eval "$saved"
  return "$rc"
}

# copyin_filter [dir]: reads NUL-separated paths on stdin, writes those that may be copied (no build output,
# node_modules or secrets) as "./<path>" (so a name starting with "-" is never an option of tar -T). With a
# directory (working tree), also drops paths that do not exist there and real directories (an untracked nested
# git repo or a submodule is listed as "dir/"; its content would bypass the filter).
copyin_filter() {
  local top="${1:-}" p
  while IFS= read -r -d '' p; do
    [[ $p == */ ]] && continue
    if [[ -n $top ]]; then
      [[ -e $top/$p || -L $top/$p ]] || continue
      [[ -d $top/$p && ! -L $top/$p ]] && continue
    fi
    [[ /$p =~ /(bin|obj|node_modules)/ ]] && continue
    is_denied "$p" && continue
    printf './%s\0' "$p"
  done
}

# _copyin_build <repo> <commit|""> <out.tar> <list> <tree>: the work of copyin_tar. Every step is checked by hand
# because set -e is off in a function called from "||".
_copyin_build() {
  local top="$1" commit="$2" tar="$3" list="$4" tree="$5"
  if [[ -n $commit ]]; then
    git -C "$top" ls-tree -r -z --name-only "$commit" | copyin_filter >"$list" || return 1
    git -C "$top" archive --format=tar "$commit" | tar -xf - -C "$tree" || return 1
    (cd "$tree" && COPYFILE_DISABLE=1 tar -cf "$tar" --no-recursion --no-xattrs --no-mac-metadata --null -T "$list") || return 1
  else
    git -C "$top" ls-files -z -co --exclude-standard | copyin_filter "$top" >"$list" || return 1
    (cd "$top" && COPYFILE_DISABLE=1 tar -cf "$tar" --no-recursion --no-xattrs --no-mac-metadata --null -T "$list") || return 1
  fi
}

# _copyin_abort <signal>: trap handler of copyin_tar. Uses its locals (list, tree, saved_traps) by dynamic scope:
# removes the temp files, puts the caller's INT/TERM traps back and re-raises the signal.
_copyin_abort() {
  rm -rf "$list" "$tree"
  trap - INT TERM
  eval "$saved_traps"
  kill -s "$1" "$$"
}

# copyin_tar <repo> <commit|""> <out.tar>: tar of the working tree's tracked and untracked-unignored files, or of the
# files of <commit>, both through the deny filter. The temp list and tree are removed on failure and on INT/TERM too
# (the caller's INT/TERM traps are restored afterwards).
copyin_tar() {
  local top="$1" commit="$2" tar="$3" list tree="" rc=0 saved_traps
  saved_traps="$(trap -p INT TERM)"
  list="$(mktemp)" || return 1
  if [[ -n $commit ]]; then
    tree="$(mktemp -d)" || { rm -f "$list"; return 1; }
  fi
  trap '_copyin_abort INT' INT
  trap '_copyin_abort TERM' TERM
  _copyin_build "$top" "$commit" "$tar" "$list" "$tree" || rc=$?
  trap - INT TERM
  eval "$saved_traps"
  rm -f "$list"
  [[ -z $tree ]] || rm -rf "$tree"
  return "$rc"
}
