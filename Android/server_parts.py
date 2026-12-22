"""Packs the Android server as a tar.gz that is the concatenation of a few separately downloadable parts.

The archive is one gzip stream made of several gzip members, each holding a slice of the same tar stream (only the last one
ends the tar archive). Concatenating the parts in the listed order therefore gives back the archive byte for byte, so an
app that already has most parts downloads only the ones that changed and still checks the whole archive against the
digest it trusts. Older apps keep downloading and unpacking the whole archive: for them nothing changes.

The slices follow how often things change: each notice version folder, the tables, and everything else (the server
build, which changes with almost every commit). A part's name is the SHA-256 of its bytes, so an unchanged part keeps
its name from one build to the next: the tar entries carry fixed times and owners and the gzip header no time or name.

    python3 server_parts.py pack <publish folder> <archive> --parts-dir <folder> --manifest <file>

The manifest lists one part per line, in order: "<sha256>  <size>  server-part-<sha256>.tar.gz".
"""

import argparse
import gzip
import hashlib
import io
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


def group_of(relative):
    parts = relative.split("/")
    if len(parts) >= 3 and parts[0] == "Configs" and parts[1] == "Notices":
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


def info_for(relative, path, directory):
    info = tarfile.TarInfo("./" + relative if relative != "." else ".")
    info.mtime = MTIME
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    if directory:
        info.type = tarfile.DIRTYPE
        info.mode = 0o755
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


def pack(source, archive, parts_dir, manifest):
    source = Path(source).resolve()
    items = entries(source)
    for required in ("AscNet.dll", "Configs", "table"):
        if not (source / required).exists():
            raise ValueError(f"Missing server content: {required}")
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
    for digest, size, name in pack(args.source, args.archive, args.parts_dir, args.manifest):
        print(f"{name}  {size}")


if __name__ == "__main__":
    main(sys.argv[1:])
