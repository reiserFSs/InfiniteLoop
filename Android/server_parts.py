"""Packs the Android server as a tar.gz that is the concatenation of a few separately downloadable parts.

The archive is one gzip stream made of several gzip members, each holding a slice of the same tar stream (only the last one
ends the tar archive). Concatenating the parts in the listed order therefore gives back the archive byte for byte, so an
app that already has most parts downloads only the ones that changed and still checks the whole archive against the
digest it trusts. Older apps keep downloading and unpacking the whole archive: for them nothing changes.

The slices follow how often things change: each notice version folder, the tables, and everything else (the server
build, which changes with almost every commit). A part's name is the SHA-256 of its bytes, so an unchanged part keeps
its name from one build to the next: the tar entries carry fixed times and owners and the gzip header no time or name.

Notice version folders with identical contents are packed once: the lowest version is kept and the others are listed in
Configs/Notices/aliases.json ({"7.0.0": "4.9.0"}), from which the server answers them (ConfigController). The kept folder's
part is the same as before, so a phone that has it does not download it again. Folders that differ are packed as they are.

    python3 server_parts.py pack <publish folder> <archive> --parts-dir <folder> --manifest <file>

The manifest lists one part per line, in order: "<sha256>  <size>  server-part-<sha256>.tar.gz".
"""

import argparse
import filecmp
import gzip
import hashlib
import io
import json
import os
import stat
import sys
import tarfile
from pathlib import Path

PART_PREFIX = "server-part-"
PART_SUFFIX = ".tar.gz"
# 2020-01-01T00:00:00Z: a fixed time keeps unchanged parts byte-identical between builds.
MTIME = 1577836800
LEVEL = 6
NOTICES = "Configs/Notices"
# Written by pack() only: which notice versions are answered from another, identical version folder.
NOTICE_ALIASES = "aliases.json"


def group_of(relative):
    parts = relative.split("/")
    if len(parts) >= 3 and parts[0] == "Configs" and parts[1] == "Notices" and relative != f"{NOTICES}/{NOTICE_ALIASES}":
        return "notices/" + parts[2]
    if parts[0] == "table":
        return "table"
    return "core"


def entries(source):
    """Every directory and file under source, in a fixed order, each with the group it is packed in."""
    result = []
    for current, dirs, files in os.walk(source, followlinks=False):
        dirs.sort()
        for name in dirs:
            path = Path(current, name)
            if path.is_symlink():
                raise ValueError(f"Symbolic link in the server build: {path}")
        relative_dir = Path(current).relative_to(source).as_posix()
        if relative_dir != ".":
            result.append((relative_dir, Path(current), True))
        for name in sorted(files):
            path = Path(current, name)
            if path.is_symlink() or not path.is_file():
                raise ValueError(f"Not a regular file in the server build: {path}")
            relative = path.relative_to(source).as_posix()
            result.append((relative, path, False))
    return result


def version_key(name):
    try:
        return (0, tuple(int(number) for number in name.split(".")), name)
    except ValueError:
        return (1, (), name)


def tree_digest(folder):
    """The SHA-256 of a folder's names, folders, file modes and file contents, as they would be packed."""
    digest = hashlib.sha256()
    for current, dirs, files in os.walk(folder, followlinks=False):
        dirs.sort()
        relative = Path(current).relative_to(folder).as_posix()
        digest.update(b"D\0" + relative.encode("utf-8") + b"\0")
        for name in sorted(files):
            path = Path(current, name)
            info = info_for(f"{relative}/{name}", path, False)
            digest.update(b"F\0" + name.encode("utf-8") + b"\0" + f"{info.mode:o} {info.size}".encode() + b"\0")
            content = hashlib.sha256()
            with path.open("rb") as stream:
                while chunk := stream.read(1 << 20):
                    content.update(chunk)
            digest.update(content.digest())
    return digest.hexdigest()


def same_tree(first, second):
    """Whether two folders hold the same folders and files, byte for byte, with the same modes."""
    def listing(folder):
        return sorted((path.relative_to(folder).as_posix(), path.is_dir(), None if path.is_dir() else info_for("", path, False).mode)
                      for path in folder.rglob("*"))
    if listing(first) != listing(second):
        return False
    return all(filecmp.cmp(path, second / path.relative_to(first), shallow=False)
               for path in first.rglob("*") if path.is_file())


def notice_aliases(source):
    """{version: kept version} for each notice version folder identical to a lower one; the lowest of each set is kept."""
    root = Path(source, NOTICES)
    if (root / NOTICE_ALIASES).exists():
        raise ValueError(f"{NOTICES}/{NOTICE_ALIASES} is written by the packer, not taken from the build")
    if not root.is_dir():
        return {}
    kept = {}
    aliases = {}
    for folder in sorted((path for path in root.iterdir() if path.is_dir() and not path.is_symlink()),
                         key=lambda path: version_key(path.name)):
        digest = tree_digest(folder)
        if digest in kept:
            if not same_tree(root / kept[digest], folder):
                raise ValueError(f"{folder} and {kept[digest]} hash alike but differ")
            aliases[folder.name] = kept[digest]
        else:
            kept[digest] = folder.name
    return aliases


def info_for(relative, path, directory):
    info = tarfile.TarInfo("./" + relative if relative != "." else ".")
    info.mtime = MTIME
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    if directory:
        info.type = tarfile.DIRTYPE
        info.mode = 0o755
    elif isinstance(path, bytes):
        # A file the packer writes itself.
        info.size = len(path)
        info.mode = 0o644
    else:
        info.size = path.stat().st_size
        executable = os.name != "nt" and path.stat().st_mode & stat.S_IXUSR
        info.mode = 0o755 if executable else 0o644
    return info


def write_part(target, items, last):
    raw = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", fileobj=raw, compresslevel=LEVEL, mtime=0) as compressed:
        archive = tarfile.TarFile(fileobj=compressed, mode="w", format=tarfile.GNU_FORMAT)
        for relative, path, directory in items:
            info = info_for(relative, path, directory)
            if directory:
                archive.addfile(info)
            elif isinstance(path, bytes):
                archive.addfile(info, io.BytesIO(path))
            else:
                with path.open("rb") as stream:
                    archive.addfile(info, stream)
        if last:
            archive.close()
        # Not closing the others leaves their tar stream open: the next part continues it.
    data = raw.getvalue()
    digest = hashlib.sha256(data).hexdigest()
    name = f"{PART_PREFIX}{digest}{PART_SUFFIX}"
    target.mkdir(parents=True, exist_ok=True)
    (target / name).write_bytes(data)
    return digest, len(data), name


def without_duplicate_notices(source, items):
    """The items with each aliased notice version folder left out and the alias list added; the aliases as a dict."""
    aliases = notice_aliases(source)
    if not aliases:
        return items, aliases
    dropped = tuple(f"{NOTICES}/{version}" for version in aliases)
    result = []
    for item in items:
        relative = item[0]
        if any(relative == folder or relative.startswith(folder + "/") for folder in dropped):
            continue
        result.append(item)
        if relative == NOTICES:
            text = json.dumps(dict(sorted(aliases.items(), key=lambda pair: version_key(pair[0]))), indent=2) + "\n"
            result.append((f"{NOTICES}/{NOTICE_ALIASES}", text.encode("utf-8"), False))
    return result, aliases


def pack(source, archive, parts_dir, manifest, dedupe_notices=True, log=None):
    source = Path(source).resolve()
    items = entries(source)
    for required in ("AscNet.dll", "Configs", "table"):
        if not (source / required).exists():
            raise ValueError(f"Missing server content: {required}")
    if dedupe_notices:
        items, aliases = without_duplicate_notices(source, items)
        for version, kept in aliases.items():
            if log:
                log(f"{NOTICES}/{version} is identical to {NOTICES}/{kept}: packed once ({NOTICE_ALIASES})")
    groups = {}
    for item in items:
        groups.setdefault(group_of(item[0]), []).append(item)
    # The root folder comes first, as tar itself writes it; everything else that is not a notice or a table goes last.
    order = sorted(name for name in groups if name.startswith("notices/"))
    order += [name for name in ("table",) if name in groups]
    order.append("core")
    groups.setdefault("core", [])
    listed = []
    parts_dir = Path(parts_dir)
    for index, name in enumerate(order):
        members = groups[name]
        if index == 0:
            members = [(".", source, True)] + members
        listed.append(write_part(parts_dir, members, index == len(order) - 1))
    with open(archive, "wb") as output:
        for _, _, name in listed:
            with (parts_dir / name).open("rb") as part:
                while chunk := part.read(1 << 20):
                    output.write(chunk)
    lines = "".join(f"{digest}  {size}  {name}\n" for digest, size, name in listed)
    Path(manifest).write_text(lines, encoding="utf-8", newline="\n")
    return listed


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    command = commands.add_parser("pack")
    command.add_argument("source")
    command.add_argument("archive")
    command.add_argument("--parts-dir", required=True)
    command.add_argument("--manifest", required=True)
    args = parser.parse_args(argv)
    for digest, size, name in pack(args.source, args.archive, args.parts_dir, args.manifest, log=print):
        print(f"{name}  {size}")


if __name__ == "__main__":
    main(sys.argv[1:])
