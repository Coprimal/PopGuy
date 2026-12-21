#!/usr/bin/env python3
"""Builds the apt index of the PopGuy .deb (dists/stable of https://apt.coprimal.dev/popguy), on the release Mac.

    apt_index.py build    --tag vX.Y.Z --debs DIR --keep N --out DIR [LIVE]
    apt_index.py decide   --tag vX.Y.Z --debs DIR --keep N [LIVE]
    apt_index.py withdraw --tag vX.Y.Z --out DIR LIVE
    LIVE = --release FILE --live-packages amd64=FILE --live-packages arm64=FILE

Run by linux/scripts/apt-publish.sh as /usr/bin/python3 -I (stdlib only). The layout and the Release fields are fixed
contracts: never change them once released. The pool key of a version is pool/main/p/popguy/popguy_X.Y.Z_<arch>.deb,
whatever the local file is called.

DIR holds the release files PopGuy-linux-{amd64,arm64}.deb and SHA256SUMS-linux.txt (buildvm.sh "all package"); the
caller passes a private copy. Each .deb is hashed once and must match its SHA256SUMS-linux.txt line; its Size and
SHA256 in the index are those of these bytes.

LIVE is the live index, already fetched by the caller: --release is the VERIFIED plaintext of the live InRelease (the
output of gpgv --output - --keyring <HEAD's keyring> InRelease, never the raw file: text outside the signed block is
not covered by gpgv) and --live-packages the live Packages of each arch. Every subcommand checks each Packages file
against the SHA256 line of main/binary-<arch>/Packages in that plaintext and refuses it on a mismatch, so only a
signed index is ever carried over. Without LIVE (the first publish, seed mode) the index is built from scratch.

build     writes OUT/dists/stable/{Release, main/binary-{amd64,arm64}/{Packages,Packages.gz,by-hash/SHA256/<sha256>}}
          and OUT/upload-list.txt. Each .deb must carry the right Package/Version/Architecture in its control file
          (read with bsdtar). A new stanza is that control file plus Filename, Size and SHA256. The stanzas of LIVE are
          carried over as they are; each arch keeps the newest --keep (1 or 2) versions, newest first. Refuses a live
          index with a newer version, or with this version under another SHA256/Size. Release is left unsigned
          (sign-apt.sh).
decide    prints what apt-publish.sh does for this tag (stdout format below). Prints nothing and exits 1 on a refusal.
withdraw  drops the tag's version from both arches of LIVE and writes OUT as build does (no .deb in the upload list).
          Refuses a version LIVE does not list, and a result with no version left for an arch.

stdout of decide (one verdict line, then pool keys, one per line; a key is relative to the repo root popguy/):
    first        no live index given: publish the first index
    published    LIVE lists X.Y.Z for both arches with the same SHA256 and Size: nothing to upload
    newer-live   LIVE lists a version newer than X.Y.Z: skip
    differs      LIVE lists X.Y.Z with another SHA256 or Size: refuse (no key lines follow)
    publish      build and upload
    keep <key>   a pool .deb the index lists after this run (after "differs": none)
    prune <key>  a pool .deb LIVE lists and the index will not list after this run (beyond the newest --keep)
  The verdicts are checked in this order: differs, newer-live, published, publish. "prune" lines name only what LIVE
  lists: a .deb dropped by an earlier run is in no index, so prune the pool as "objects listed" minus the "keep" keys.
stdout of withdraw: "withdrawn", then "keep <key>" and "prune <key>" lines (prune = the withdrawn .debs).
OUT/upload-list.txt (build, withdraw): "<kind>\\t<local path>\\t<key>" lines in upload order, kind deb (the two new
  .debs), by-hash, then index (Packages, Packages.gz). The caller uploads Release, Release.gpg, then InRelease last.

Exit codes: 0 done, 1 a refusal or an error (the reason is on stderr), 2 usage.
"""

import argparse
import collections
import email.utils
import gzip
import hashlib
import os
import re
import stat
import subprocess
import sys
import time

ARCHES = ("amd64", "arm64")
TAR = "/usr/bin/tar"  # bsdtar: reads a .deb (ar) and its control.tar.*, as release.sh check_files
VERSION_RE = r"(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}"
FIELD_RE = re.compile(r"([!-9;-~]+):(.*)")
RELEASE_FIELDS = [
    "Origin: Coprimal",
    "Label: PopGuy",
    "Suite: stable",
    "Codename: stable",
    None,  # Date
    "Architectures: amd64 arm64",
    "Components: main",
    "Acquire-By-Hash: yes",
]
SUMS = "SHA256SUMS-linux.txt"

# One version of the package for one arch. text is the stanza without its final newline (None in decide's new entry).
Entry = collections.namedtuple("Entry", "version text sha256 size key")


def die(message):
    sys.exit(f"error: {message}")


def version_key(version):
    return tuple(int(part) for part in version.split("."))


def pool_key(version, arch):
    return f"pool/main/p/popguy/popguy_{version}_{arch}.deb"


def deb_name(arch):
    return f"PopGuy-linux-{arch}.deb"


def sha256_of(data):
    return hashlib.sha256(data).hexdigest()


def tag_version(tag):
    if not re.fullmatch("v" + VERSION_RE, tag):
        print(f"error: '{tag}' is not a release tag vX.Y.Z", file=sys.stderr)
        sys.exit(2)
    return tag[1:]


# --- the .debs of the release ---------------------------------------------------------------------------------------


def read_debs(folder):
    """Returns {arch: (sha256, size)} of the two .debs in folder, each checked against its SHA256SUMS-linux.txt line."""
    try:
        with open(os.open(os.path.join(folder, SUMS), os.O_RDONLY | os.O_NOFOLLOW), encoding="utf-8") as file:
            lines = file.read().splitlines()
    except (OSError, UnicodeDecodeError) as error:
        die(f"cannot read {SUMS} in {folder}: {error}")
    sums = {}
    for line in lines:
        match = re.fullmatch(r"([0-9a-f]{64}) [ *](\S+)", line)
        if not match or match[2] in sums:
            die(f"{SUMS}: unexpected line {line!r}")
        sums[match[2]] = match[1]
    found = {}
    for arch in ARCHES:
        deb = os.path.join(folder, deb_name(arch))
        digest, size = hashlib.sha256(), 0
        try:
            with open(os.open(deb, os.O_RDONLY | os.O_NOFOLLOW), "rb") as file:
                if not stat.S_ISREG(os.fstat(file.fileno()).st_mode):
                    die(f"{deb} is not a regular file")
                for chunk in iter(lambda: file.read(1 << 20), b""):
                    digest.update(chunk)
                    size += len(chunk)
        except OSError as error:
            die(f"cannot read {deb}: {error}")
        if sums.get(deb_name(arch)) != digest.hexdigest():
            die(f"{deb}: its sha256 is {digest.hexdigest()}, {SUMS} says {sums.get(deb_name(arch))}")
        if size == 0:
            die(f"{deb} is empty")
        found[arch] = (digest.hexdigest(), size)
    return found


# --- stanzas and Packages --------------------------------------------------------------------------------------------


def parse_stanza(text, where):
    """Returns {field: value} of one stanza (a continuation line is appended to its field's value)."""
    fields, last = {}, None
    for line in text.split("\n"):
        if line[:1] in (" ", "\t"):
            if last is None:
                die(f"{where}: a continuation line comes before any field")
            fields[last] += "\n" + line
            continue
        match = FIELD_RE.fullmatch(line)
        if not match:
            die(f"{where}: unexpected line {line!r}")
        name = match[1]
        if name in fields:
            die(f"{where}: the field {name} comes twice")
        fields[name], last = match[2].strip(), name
    return fields


def parse_packages(data, arch, where):
    """Returns the entries of a Packages file, each checked: this package, this arch, X.Y.Z, its pool key."""
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError:
        die(f"{where} is not UTF-8")
    if not text:
        return []
    if not text.endswith("\n") or text.endswith("\n\n") or text.startswith("\n"):
        die(f"{where} is not a Packages file (stanzas separated by one blank line, one final newline)")
    entries, versions = [], set()
    for number, stanza in enumerate(text[:-1].split("\n\n"), 1):
        place = f"{where}, stanza {number}"
        if not stanza or stanza.startswith("\n") or stanza.endswith("\n"):
            die(f"{place}: stanzas must be separated by exactly one blank line")
        fields = parse_stanza(stanza, place)
        version = fields.get("Version", "")
        if fields.get("Package") != "popguy" or fields.get("Architecture") != arch:
            die(f"{place} is not the popguy package for {arch}")
        if not re.fullmatch(VERSION_RE, version):
            die(f"{place}: the version {version!r} is not X.Y.Z")
        if version in versions:
            die(f"{place}: the version {version} comes twice")
        versions.add(version)
        if fields.get("Filename") != pool_key(version, arch):
            die(f"{place}: its Filename is not {pool_key(version, arch)}")
        if not re.fullmatch(r"[0-9a-f]{64}", fields.get("SHA256", "")) or not re.fullmatch(r"[1-9][0-9]*",
                                                                                          fields.get("Size", "")):
            die(f"{place}: no valid SHA256 and Size")
        entries.append(Entry(version, stanza, fields["SHA256"], int(fields["Size"]), pool_key(version, arch)))
    return entries


def render_packages(entries):
    return ("\n\n".join(entry.text for entry in entries) + "\n").encode()


# --- the live index --------------------------------------------------------------------------------------------------


def parse_release(path):
    """Returns {path relative to dists/stable: (sha256, size)} of the SHA256 section of a Release plaintext."""
    try:
        with open(path, "rb") as file:
            lines = file.read().decode("utf-8").split("\n")
    except (OSError, UnicodeDecodeError) as error:
        die(f"cannot read the live Release {path}: {error}")
    if "SHA256:" not in lines:
        die(f"{path} has no SHA256 section")
    entries = {}
    for line in lines[lines.index("SHA256:") + 1:]:
        if not line[:1] == " ":
            break
        parts = line.split()
        if len(parts) != 3 or not re.fullmatch(r"[0-9a-f]{64}", parts[0]) or not parts[1].isdigit():
            die(f"{path}: unexpected SHA256 line {line!r}")
        if parts[2] in entries:
            die(f"{path}: {parts[2]} comes twice in the SHA256 section")
        entries[parts[2]] = (parts[0], int(parts[1]))
    return entries


def read_live(args, required):
    """Returns {arch: [Entry]} of the live index (None when none is given), each Packages checked against Release."""
    live = {}
    for item in args.live_packages or []:
        arch, sep, path = item.partition("=")
        if not sep or arch not in ARCHES or not path:
            die(f"--live-packages wants amd64=FILE or arm64=FILE, not {item!r}")
        if arch in live:
            die(f"--live-packages {arch} comes twice")
        live[arch] = path
    if not args.release and not live:
        if required:
            die("give the live index: --release and --live-packages for both arches")
        return None
    if not args.release or set(live) != set(ARCHES):
        die("the live index needs --release and --live-packages for both arches")
    signed = parse_release(args.release)
    result = {}
    for arch in ARCHES:
        name = f"main/binary-{arch}/Packages"
        if name not in signed:
            die(f"the live Release lists no {name}")
        try:
            with open(live[arch], "rb") as file:
                data = file.read()
        except OSError as error:
            die(f"cannot read the live Packages of {arch}: {error}")
        if (sha256_of(data), len(data)) != signed[name]:
            die(f"the live {name} ({live[arch]}) is not the one the live Release lists: refused")
        result[arch] = parse_packages(data, arch, f"the live {name}")
    return result


# --- the new .debs ---------------------------------------------------------------------------------------------------


def control_of(deb):
    """The control file of a .deb, without its final newline."""
    try:
        inner = subprocess.run([TAR, "-xOf", deb, "control.tar*"], check=True, capture_output=True).stdout
        text = subprocess.run([TAR, "-xOf", "-", "./control"], input=inner, check=True,
                              capture_output=True).stdout.decode("utf-8")
    except (OSError, subprocess.CalledProcessError, UnicodeDecodeError) as error:
        die(f"{deb}: cannot read its control file: {error}")
    return text.rstrip("\n")


def new_entries(version, debs, folder):
    """Returns {arch: Entry} of the two .debs in folder (debs: read_debs of it), their control files checked."""
    entries = {}
    for arch in ARCHES:
        sha256, size = debs[arch]
        deb = os.path.join(folder, deb_name(arch))
        control = control_of(deb)
        fields = parse_stanza(control, f"{deb}: control")
        wanted = {"Package": "popguy", "Version": version, "Architecture": arch}
        for name, value in wanted.items():
            if fields.get(name) != value:
                die(f"{deb}: its control has {name} {fields.get(name)!r}, not {value}")
        for name in ("Filename", "Size", "SHA256", "MD5sum", "SHA1"):
            if name in fields:
                die(f"{deb}: its control already has a {name} field")
        key = pool_key(version, arch)
        text = f"{control}\nFilename: {key}\nSize: {size}\nSHA256: {sha256}"
        entries[arch] = Entry(version, text, sha256, size, key)
    return entries


# --- the merge and the tree ------------------------------------------------------------------------------------------


def merge(new, live, keep):
    """The newest keep versions per arch of new ({arch: Entry}) and live ({arch: [Entry]}), newest first."""
    merged = {}
    for arch in ARCHES:
        entries = [new[arch]] + [entry for entry in live.get(arch, []) if entry.version != new[arch].version]
        merged[arch] = sorted(entries, key=lambda entry: version_key(entry.version), reverse=True)[:keep]
    return merged


def write_file(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as file:
        file.write(data)


def write_tree(out, index, debs):
    """Writes OUT/dists/stable and OUT/upload-list.txt for index ({arch: [Entry]}); debs: [(local path, key)]."""
    if os.path.lexists(out) and (not os.path.isdir(out) or os.path.islink(out) or os.listdir(out)):
        die(f"{out} must be an empty folder or not exist")
    os.makedirs(out, exist_ok=True)
    stable = os.path.join(out, "dists", "stable")
    order = [("deb", path, key) for path, key in debs]
    signed, indexes = [], []
    for arch in ARCHES:
        raw = render_packages(index[arch])
        for name, blob in (("Packages", raw), ("Packages.gz", gzip.compress(raw, mtime=0))):
            rel = f"main/binary-{arch}/{name}"
            digest = sha256_of(blob)
            by_hash = f"main/binary-{arch}/by-hash/SHA256/{digest}"
            write_file(os.path.join(stable, rel), blob)
            write_file(os.path.join(stable, by_hash), blob)
            signed.append((digest, len(blob), rel))
            order.append(("by-hash", os.path.join(stable, by_hash), f"dists/stable/{by_hash}"))
            indexes.append(("index", os.path.join(stable, rel), f"dists/stable/{rel}"))
    date = "Date: " + email.utils.formatdate(time.time(), usegmt=True)
    release = [date if field is None else field for field in RELEASE_FIELDS] + ["SHA256:"]
    release += [f" {digest} {size:>16} {rel}" for digest, size, rel in signed]
    write_file(os.path.join(stable, "Release"), ("\n".join(release) + "\n").encode())
    with open(os.path.join(out, "upload-list.txt"), "w", encoding="utf-8") as file:
        file.writelines(f"{kind}\t{path}\t{key}\n" for kind, path, key in order + indexes)


def print_keys(verdict, kept, dropped):
    lines = [verdict] + [f"keep {key}" for key in kept] + [f"prune {key}" for key in dropped]
    sys.stdout.write("\n".join(lines) + "\n")


def keys_of(index):
    return [entry.key for arch in ARCHES for entry in index[arch]]


# --- the subcommands -------------------------------------------------------------------------------------------------


def check_live_against(version, debs, live):
    """Refuses a live index with a newer version, or with this version under another SHA256 or Size."""
    for arch in ARCHES:
        for entry in live[arch]:
            if entry.version == version and (entry.sha256, entry.size) != debs[arch]:
                die(f"the live index lists {version} for {arch} with another SHA256 or Size than the .deb: refused")
            if version_key(entry.version) > version_key(version):
                die(f"the live index lists {entry.version} for {arch}, newer than {version}: refused")


def cmd_build(args):
    version = tag_version(args.tag)
    debs = read_debs(args.debs)
    live = read_live(args, required=False)
    new = new_entries(version, debs, args.debs)
    if live is not None:
        check_live_against(version, debs, live)
    index = merge(new, live or {}, args.keep)
    write_tree(args.out, index, [(os.path.join(args.debs, deb_name(arch)), new[arch].key) for arch in ARCHES])


def cmd_decide(args):
    version = tag_version(args.tag)
    debs = read_debs(args.debs)
    live = read_live(args, required=False)
    new = {arch: Entry(version, None, *debs[arch], pool_key(version, arch)) for arch in ARCHES}
    if live is None:
        print_keys("first", keys_of(merge(new, {}, args.keep)), [])
        return
    listed = {arch: {entry.version: entry for entry in live[arch]} for arch in ARCHES}
    same = [listed[arch].get(version) for arch in ARCHES]
    if any(entry and (entry.sha256, entry.size) != debs[arch] for entry, arch in zip(same, ARCHES)):
        print_keys("differs", [], [])
    elif any(version_key(entry.version) > version_key(version) for arch in ARCHES for entry in live[arch]):
        print_keys("newer-live", keys_of(live), [])
    elif all(same):
        print_keys("published", keys_of(live), [])
    else:
        kept = keys_of(merge(new, live, args.keep))
        print_keys("publish", kept, [key for key in keys_of(live) if key not in kept])


def cmd_withdraw(args):
    version = tag_version(args.tag)
    live = read_live(args, required=True)
    index = {arch: [entry for entry in live[arch] if entry.version != version] for arch in ARCHES}
    dropped = [entry.key for arch in ARCHES for entry in live[arch] if entry.version == version]
    if not dropped:
        die(f"the live index does not list {version}: nothing to withdraw")
    for arch in ARCHES:
        if not index[arch]:
            die(f"withdrawing {version} would leave no version for {arch}: refused")
    write_tree(args.out, index, [])
    print_keys("withdrawn", keys_of(index), dropped)


def main():
    parser = argparse.ArgumentParser(
        prog="apt_index.py", description="Builds the apt index of the PopGuy .deb (see the header of this file).",
        epilog="exit codes: 0 done, 1 a refusal or an error, 2 usage")
    commands = parser.add_subparsers(dest="command", metavar="{build,decide,withdraw}")
    commands.required = True

    def add_live(command, required):
        live = command.add_argument_group("the live index" + (" (required)" if required else " (optional)"))
        live.add_argument("--release", metavar="FILE",
                          help="the verified plaintext of the live InRelease (gpgv --output -)")
        live.add_argument("--live-packages", metavar="ARCH=FILE", action="append",
                          help="the live Packages of amd64 or arm64; give both")

    build = commands.add_parser("build", help="write dists/stable and upload-list.txt for a tag",
                                description="Writes OUT/dists/stable (unsigned Release) and OUT/upload-list.txt.")
    build.add_argument("--tag", required=True, help="the release tag vX.Y.Z")
    build.add_argument("--debs", required=True, metavar="DIR",
                       help="the folder of PopGuy-linux-{amd64,arm64}.deb and SHA256SUMS-linux.txt (private copy)")
    build.add_argument("--keep", required=True, type=int, choices=(1, 2), help="versions kept per arch")
    build.add_argument("--out", required=True, metavar="DIR", help="an empty or new output folder")
    add_live(build, False)
    build.set_defaults(run=cmd_build)

    decide = commands.add_parser("decide", help="print what to do for a tag: first, published, newer-live, differs or "
                                 "publish, then keep/prune lines",
                                 description="Prints a verdict line, then 'keep <key>' and 'prune <key>' lines.")
    decide.add_argument("--tag", required=True, help="the release tag vX.Y.Z")
    decide.add_argument("--debs", required=True, metavar="DIR",
                        help="the folder of PopGuy-linux-{amd64,arm64}.deb and SHA256SUMS-linux.txt")
    decide.add_argument("--keep", required=True, type=int, choices=(1, 2), help="versions kept per arch")
    add_live(decide, False)
    decide.set_defaults(run=cmd_decide)

    withdraw = commands.add_parser("withdraw", help="drop a version from the live index and write OUT",
                                   description="Writes OUT as build does without the tag's version, then prints "
                                   "'withdrawn' and 'keep <key>' / 'prune <key>' lines.")
    withdraw.add_argument("--tag", required=True, help="the release tag vX.Y.Z to withdraw")
    withdraw.add_argument("--out", required=True, metavar="DIR", help="an empty or new output folder")
    add_live(withdraw, True)
    withdraw.set_defaults(run=cmd_withdraw)

    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
