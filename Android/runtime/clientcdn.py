from __future__ import annotations

import hashlib
import json
import os
import re
import shlex
import shutil
import subprocess
import tempfile
import time
import zipfile
from collections.abc import Callable
from contextlib import contextmanager
from http.client import HTTPException, HTTPSConnection, RemoteDisconnected
from concurrent.futures import ThreadPoolExecutor, as_completed
from threading import Lock, local
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import urljoin, urlsplit
from urllib.request import getproxies, urlopen

REGIONS = {
    "en": ("com.kurogame.punishing.grayraven.en", "clEoudH0zUSDQsQa",
           "prod-encdn-ak.pgr-game.com", "prod-encdn-aliyun.kurogame.net"),
    "jp": ("com.kurogame.punishing.grayraven.jp", "u6ubWH4wy50y8LDz",
           "prod-jpcdn-ak.pgr-game.com", "prod-jpcdn-aliyun.kurogame.net"),
    "cn": ("com.kurogame.haru.kuro", "tAWC541FSRl5WHwq",
           "prod-zspnsalicdn.kurogame.com", "prod-zspns-txcdn.kurogame.com"),
    "kr": ("com.kurogame.punishing.grayraven.kr", "vxUrzyBXEyY1L5T8",
           "prod-krcdn-ak.pgr-game.com", "prod-krcdn-aliyun.kurogame.net"),
    "tw": ("com.kurogame.punishing.grayraven.tw", "KaWGXt8A8wm5iqm5",
           "prod-twcdn-ak.pgr-game.com", "prod-twcdn-aliyun.kurogame.net"),
}
# Compatibility hints only. The current installed APK is authoritative; never pin a future client to these values.
# The 7.0 hints are from supported-client.json (PC); Android must confirm them against official metadata.
KEY_70 = {"en": "O7flkAzXnuVnBmYk", "jp": "PmbFdeo7JRE4Z47K", "tw": "03uQL9cxI4DIJHTn",
          "kr": "52z50zHrAOOW8xqo", "cn": "5gzSUOFaooIZ6Qmd"}
APK_CONFIG_LIMIT = 128 * 1024 * 1024
KEY_PATTERN = re.compile(rb"\x07\x00\x00\x00Release\x00{0,3}\x10\x00\x00\x00([A-Za-z0-9_-]{16})")


def config_keys(data: bytes, packages: tuple[str, ...], version: str) -> list[str]:
    """Unity serialized XBuildConfig: package, app version, Release, CDNKey (length-prefixed strings)."""
    result = []
    marker = b"XBuildConfig"
    family = version.rsplit(".", 1)[0] + ".0"
    pos = 0
    while (pos := data.find(marker, pos)) != -1:
        next_marker = data.find(marker, pos + len(marker))
        end = min(pos + 4096, next_marker) if next_marker != -1 else pos + 4096
        block = data[pos:end]
        if any(pkg.encode() in block for pkg in packages) and any(v.encode() in block for v in (version, family)):
            for key in KEY_PATTERN.findall(block):
                if (value := key.decode("ascii")) not in result:
                    result.append(value)
                    if len(result) >= 4:
                        return result
        pos += len(marker)
    return result


def stream_config_keys(stream, packages: tuple[str, ...], version: str) -> list[str]:
    keys = []
    tail = b""
    remaining = APK_CONFIG_LIMIT
    while remaining > 0 and (chunk := stream.read(min(1024 * 1024, remaining))):
        remaining -= len(chunk)
        block = tail + chunk
        for key in config_keys(block, packages, version):
            if key not in keys:
                keys.append(key)
                if len(keys) >= 4:
                    return keys
        tail = block[-4112:]
    return keys


def apk_config_keys(apks: list[str], packages: tuple[str, ...], version: str) -> list[str]:
    keys = []
    for apk in apks:
        try:
            with zipfile.ZipFile(apk) as archive:
                for entry in archive.infolist():
                    if entry.filename.rsplit("/", 1)[-1] not in ("resources.assets", "globalgamemanagers.assets", "data.unity3d"):
                        continue
                    if not 0 < entry.file_size:
                        continue
                    with archive.open(entry) as stream:
                        for key in stream_config_keys(stream, packages, version):
                            if key not in keys:
                                keys.append(key)
                                if len(keys) >= 4:
                                    return keys
        except (OSError, ValueError, zipfile.BadZipFile, RuntimeError):
            continue
    return keys


def installed_config_keys(partner, package: str, region: str, version: str) -> list[str]:
    canonical = REGIONS[region][0]
    try:
        paths = partner.run(f"pm path {shlex.quote(package)}", verify_exit=True).splitlines()
        apks = [line.removeprefix("package:").strip() for line in paths if line.startswith("package:/")]
        keys = apk_config_keys(apks, (canonical, package), version)
        # Termux may not be allowed to open an installed APK directly; Shizuku can read the same bounded entry.
        if keys:
            return keys
        if not apks or all(os.access(apk, os.R_OK) for apk in apks):
            return []
        SHARE.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=SHARE, prefix="apk-config-") as directory:
            target = Path(directory) / "resources.assets"
            q = shlex.quote
            for apk in apks[:16]:
                for entry in ("assets/bin/Data/resources.assets", "assets/bin/Data/globalgamemanagers.assets", "assets/bin/Data/data.unity3d"):
                    # 'head -c' bounds the scratch file even if the APK is malformed.
                    partner.run(f"unzip -p {q(apk)} {q(entry)} 2>/dev/null | head -c {APK_CONFIG_LIMIT} > {q(str(target))}",
                                verify_exit=True)
                    if target.is_file():
                        with target.open("rb") as stream:
                            keys = stream_config_keys(stream, (canonical, package), version)
                        if keys:
                            return keys
        return []
    except (OSError, RuntimeError):
        return []


def config_routes(package: str, region: str, version: str, keys: list[str] | None = None):
    canonical, legacy, *hosts = REGIONS[region]
    hint = KEY_70[region]
    preferred = (hint, legacy) if version.startswith("7.") else (legacy, hint)
    for key in dict.fromkeys([*(keys or []), *preferred]):
        if not re.fullmatch(r"[A-Za-z0-9_-]{16}", key):
            continue
        for identifier in dict.fromkeys((canonical, package)):
            for candidate in dict.fromkeys((version, version.rsplit(".", 1)[0] + ".0")):
                route = f"{key}/{identifier}/{candidate}/android"
                yield tuple(hosts), route


def config_candidates(package: str, region: str, version: str, keys: list[str] | None = None):
    """Try each verified official host/route. A 404 must not pin a whole region to obsolete metadata."""
    errors = []
    found = False
    for hosts, route in config_routes(package, region, version, keys):
        path = f"client/config/{route}/config.tab"
        try:
            raw = fetch(hosts, path, 256 * 1024).decode("utf-8")
            config = {row[0]: row[2].strip() for line in raw.splitlines() if len(row := line.split("\t", 3)) >= 3}
            if not SHA1.fullmatch(config.get("IndexSha1", "")):
                raise ValueError("missing official matrix checksum")
        except (OSError, ValueError) as exc:
            errors.append(f"{route}: {exc}")
            continue
        found = True
        yield hosts, f"client/patch/{route}/Release", config
    if not found:
        raise OSError("No verified official Android configuration: " + "; ".join(errors))


INDEX_LIMIT = 32 * 1024 * 1024
WORK_LIMIT = 20_000_000_000
DOWNLOAD_WORKERS = 24
SHARE = Path("/sdcard/Download/InfiniteLoop/cdn-stage")
FILE = re.compile(r"[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*")
SHA1 = re.compile(r"[a-fA-F0-9]{40}")


def report_progress(phase: str, done: int = 0, total: int = 0,
                    transfer: tuple[int, int, int, int] | None = None) -> None:
    line = f"CRADLE_PROGRESS {phase} {done} {total}"
    if transfer is not None:
        line += " " + " ".join(str(value) for value in transfer)
    print(line, flush=True)
    job = os.environ.get("CRADLE_CDN_JOB", "")
    if not re.fullmatch(r"[0-9a-f]{32}", job):
        return
    path = Path.home() / ".cache" / "infinite-loop-logs" / f".cdn-{job}.progress"
    pending = path.with_suffix(".tmp")
    path.parent.mkdir(parents=True, exist_ok=True)
    pending.write_text(line + "\n", encoding="utf-8")
    os.replace(pending, path)


class DownloadProgress:
    def __init__(self, files: int, total_bytes: int, staged_files: int = 0, staged_bytes: int = 0):
        self.files = files
        self.total_bytes = total_bytes
        self.finished = staged_files
        self.received = staged_bytes
        self.rate = 0
        self.sample_bytes = staged_bytes
        self.sample_time = time.monotonic()
        self.started = self.sample_time
        self.staged_bytes = staged_bytes
        self.lock = Lock()
        report_progress("download", staged_files, files, (staged_bytes, total_bytes, 0, 0))

    def update(self, delta: int):
        with self.lock:
            self.received += delta
            self.report()

    def complete(self):
        with self.lock:
            self.finished += 1
            self.report(force=self.finished == self.files)

    def report(self, *, force: bool = False):
        now = time.monotonic()
        elapsed = now - self.sample_time
        if elapsed < 2 and not force:
            return
        if elapsed >= 2:
            sample = max(0, int((self.received - self.sample_bytes) / elapsed))
            self.rate = sample if not self.rate else (self.rate + sample) // 2
            self.sample_time = now
            self.sample_bytes = self.received
        elapsed_total = now - self.started
        transferred = self.received - self.staged_bytes
        eta = int((self.total_bytes - self.received) * elapsed_total / transferred) if transferred > 0 else 0
        report_progress("download", self.finished, self.files,
                        (self.received, self.total_bytes, self.rate, eta))


@dataclass(frozen=True)
class Row:
    name: str
    sha: str
    size: int
    build: str
    flag: int


def index_rows(partner, detector: str, path: Path) -> dict[str, Row]:
    q = shlex.quote
    report = path.with_suffix(".rows")
    try:
        partner.run(f"{q(detector)} --index-rows {q(str(path))} > {q(str(report))}", verify_exit=True)
        if report.stat().st_size > INDEX_LIMIT:
            raise ValueError("Resource index report is too large")
        result = parse_rows(report.read_text(encoding="utf-8").splitlines())
        if not result:
            raise ValueError("Empty resource index")
        return result
    finally:
        report.unlink(missing_ok=True)


def parse_rows(lines: list[str]) -> dict[str, Row]:
    result = {}
    for line in lines:
        fields = line.split("\t")
        if len(fields) != 5:
            raise ValueError("Incomplete resource index report")
        name, sha, size, build, flag = fields
        if (not FILE.fullmatch(name) or not SHA1.fullmatch(sha)
                or not re.fullmatch(r"[0-9]{1,10}", build)
                or not size.isascii() or not size.isdecimal() or name in result):
            raise ValueError("Invalid resource index entry")
        result[name] = Row(name, sha.lower(), int(size), build, int(flag))
    return result


def sha_matches(path: Path, size: int, expected: str) -> bool:
    if not path.is_file() or path.stat().st_size != size:
        return False
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha1").hexdigest() == expected


class DownloadConnections:
    def __init__(self):
        proxies = getproxies()
        self.use_pool = not (proxies.get("https") or proxies.get("all"))
        self.local = local()
        self.all_connections = []
        self.lock = Lock()

    def __enter__(self):
        return self

    def __exit__(self, *exception):
        for connection in self.all_connections:
            connection.close()

    def connection(self, host: str):
        if not hasattr(self.local, "connections"):
            self.local.connections = {}
        connection = self.local.connections.get(host)
        if connection is None:
            connection = HTTPSConnection(host, timeout=18)
            self.local.connections[host] = connection
            with self.lock:
                self.all_connections.append(connection)
        return connection

    @contextmanager
    def open(self, url: str, hosts: tuple[str, ...]):
        if not self.use_pool:
            with urlopen(url, timeout=18) as response:
                yield response, response.geturl()
            return
        for _ in range(6):
            parsed = urlsplit(url)
            if (parsed.scheme != "https" or parsed.hostname not in hosts or parsed.port not in (None, 443)
                    or parsed.username is not None or parsed.password is not None):
                raise ValueError("CDN redirect is outside the official HTTPS hosts")
            path = parsed.path or "/"
            if parsed.query:
                path += "?" + parsed.query
            connection = self.connection(parsed.hostname)
            try:
                try:
                    connection.request("GET", path)
                    response = connection.getresponse()
                except (RemoteDisconnected, BrokenPipeError, ConnectionResetError):
                    connection.close()
                    connection.request("GET", path)
                    response = connection.getresponse()

                with response:
                    if response.status in (301, 302, 303, 307, 308):
                        location = response.getheader("Location")
                        if not location:
                            raise OSError("CDN redirect has no location")
                        url = urljoin(url, location)
                        connection.close()
                        continue
                    if response.status != 200:
                        raise OSError(f"HTTP {response.status} {response.reason}")
                    yield response, url
                    return
            except BaseException:
                connection.close()
                raise
        raise OSError("Too many official CDN redirects")


@contextmanager
def open_download(url: str, hosts: tuple[str, ...], connections: DownloadConnections | None):
    if connections is None:
        with urlopen(url, timeout=18) as response:
            yield response, response.geturl()
    else:
        with connections.open(url, hosts) as result:
            yield result


def fetch(hosts: tuple[str, ...], path: str, bound: int, *,
          destination: Path | None = None, sha: str | None = None,
          progress: Callable[[int], None] | None = None,
          connections: DownloadConnections | None = None) -> bytes:
    failures = []
    if destination and sha and sha_matches(destination, bound, sha):
        if progress:
            progress(bound)
        return b""
    part = destination.with_suffix(destination.suffix + ".part") if destination else None
    for host in hosts:
        reported = 0
        try:
            with open_download(f"https://{host}/prod/{path}", hosts, connections) as (reply, final_url):
                if urlsplit(final_url).hostname not in hosts:
                    raise ValueError("CDN redirect is outside the official hosts")
                if part is None:
                    body = reply.read(bound + 1)
                    if len(body) > bound:
                        raise ValueError("CDN metadata is too large")
                    if sha and hashlib.sha1(body).hexdigest() != sha:
                        raise ValueError("CDN metadata SHA-1 mismatch")
                    return body
                digest = hashlib.sha1()
                written = 0
                with part.open("wb") as stream:
                    while chunk := reply.read(65536):
                        written += len(chunk)
                        if written > bound:
                            raise ValueError("CDN file exceeds the indexed size")
                        digest.update(chunk)
                        stream.write(chunk)
                        if progress:
                            progress(len(chunk))
                            reported += len(chunk)
                if written != bound or digest.hexdigest() != sha:
                    raise ValueError("CDN resource SHA-1 or size mismatch")
                os.replace(part, destination)
                return b""
        except (OSError, ValueError, HTTPException) as error:
            if progress and reported:
                progress(-reported)
            failures.append(f"{host}: {error}")
        finally:
            if part is not None:
                part.unlink(missing_ok=True)
    raise OSError("; ".join(failures))


def select_files(old: dict[str, Row], target: dict[str, Row], existing: set[str]) -> list[Row]:
    return [entry for entry in target.values()
            if entry.name not in existing
            and (entry.name not in old or entry.sha != old[entry.name].sha)]


def build_path(release: str, versions: dict, row: Row, tree: str) -> str:
    entry = versions.get(row.build)
    if entry:
        key, version = entry.get("key", ""), entry.get("version", "")
        if not re.fullmatch(r"[A-Za-z0-9_-]+", key) or not re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", version):
            raise ValueError("Invalid CDN route in official metadata")
        package = release.split("/")[3]
        release = f"client/patch/{key}/{package}/{version}/android/Release"
    return f"{release}/{row.build}/{tree}/{row.name}"



def verified_cache(partner, stage: Path, directory: str, rows: list[Row], *, replace: bool) -> dict[str, str]:
    if not rows:
        return {}
    q = shlex.quote
    existing = set(partner.run(
        f"if [ -d {q(directory)} ]; then ls -1 {q(directory)}; fi", verify_exit=True).splitlines())
    expected = {row.name: row.sha for row in rows if row.name in existing}
    if not expected:
        return {}

    script = stage / "cache-check.sh"
    checks = [f"set -eu; cd {q(directory)}"]
    names = list(expected)
    for first in range(0, len(names), 128):
        batch = names[first:first + 128]
        for name in batch:
            checks.append(f"test -f {q(name)} && test ! -L {q(name)}")
        checks.append("sha1sum -- " + " ".join(q(name) for name in batch))
    script.write_text("\n".join(checks) + "\n", encoding="utf-8")
    audited = partner.run(f"sh {q(str(script))}", verify_exit=True, timeout=1800)
    verified = {}
    for line in audited.splitlines():
        fields = line.split(None, 1)
        if len(fields) == 2 and expected.get(fields[1]) == fields[0]:
            verified[fields[1]] = fields[0]
    if not replace and verified.keys() != expected.keys():
        raise ValueError("The existing download cache contains a conflicting resource")
    return verified


def download_batches(rows: list[Row], budget: int):
    batch = []
    size = 0
    for row in rows:
        if batch and size + row.size > budget:
            yield batch
            batch, size = [], 0
        batch.append(row)
        size += row.size
    if batch:
        yield batch



def preload_compatibility_profiles(package: str) -> dict[str, Path]:
    runtime = os.environ.get("CRADLE_CLIENT_RUNTIME")
    roots = [Path(runtime) if runtime else Path(__file__).parent]
    if not runtime:
        roots.append(Path.home() / ".local/share/infinite-loop")
    return {
        manifest.parent.name: manifest
        for root in roots
        for manifest in (root / "preload-compatibility" / package).glob("*/profile.json")
        if manifest.is_file()
    }


def installed_apk_version(partner, package: str) -> str:
    command = f"dumpsys package {shlex.quote(package)} | sed -n 's/^[[:space:]]*versionCode=\\([0-9]*\\).*/\\1/p'"
    for _ in range(3):
        versions = partner.run(command, verify_exit=True).split()
        if versions and versions[0].isdigit():
            return versions[0]
    raise RuntimeError("Could not identify the installed Android APK version")


def preload_compatibility(partner, package: str, target: str, matrix_sha: str, *, apk_version: str | None = None):
    manifest = preload_compatibility_profiles(package).get(target)
    if manifest is None:
        return None
    folder = manifest.parent
    if manifest.stat().st_size > 65536:
        raise ValueError("Too many preload compatibility entries")
    profile = json.loads(manifest.read_text(encoding="utf-8"))
    if profile["matrixIndex"] != matrix_sha or not re.fullmatch(r"[0-9]{1,19}", profile["apkVersionCode"]):
        raise ValueError("Preload compatibility profile does not match the selected build")
    version = apk_version or installed_apk_version(partner, package)
    if version != profile["apkVersionCode"]:
        raise ValueError("Preload compatibility profile does not match the installed APK")
    files = profile["files"]
    if not isinstance(files, dict) or not files or len(files) > 50:
        raise ValueError("Invalid preload compatibility file list")
    total = 0
    for rel, entry in files.items():
        parts = rel.split("/")
        if (len(parts) != 2 or parts[0] not in ("launch", "matrix") or not FILE.fullmatch(parts[1])
                or rel == "matrix/index" or not SHA1.fullmatch(entry["patched"])
                or not isinstance(entry["originals"], list) or not entry["originals"]
                or any(value != "" and not SHA1.fullmatch(value) for value in entry["originals"])):
            raise ValueError("Invalid preload compatibility entry")
        source = folder / rel
        if source.is_symlink() or not source.is_file():
            raise ValueError("Preload compatibility payload is missing")
        size = source.stat().st_size
        total += size
        if total > 64 * 1024 * 1024 or not sha_matches(source, size, entry["patched"]):
            raise ValueError("Preload compatibility payload failed verification")
    return folder, files


def prepare_preload_compatibility(partner, package: str, target: str, matrix_sha: str):
    profile = preload_compatibility(partner, package, target, matrix_sha)
    if profile is not None or (package, target, matrix_sha) != (
        "com.herogame.gplay.punishing.grayraven.jp", "1829549", "7e5a9a41ff89fb348c6af6b6fb2b98e98fee3159",
    ):
        return profile
    setup = os.environ.get("CRADLE_CLIENT_SETUP")
    if not setup:
        raise RuntimeError("JP prerelease preparation must run through the launcher runtime")
    version = installed_apk_version(partner, package)
    if version != "1792678401":
        return None
    subprocess.run(["bash", setup, "prepare-jp-prerelease", target, matrix_sha], check=True)
    profile = preload_compatibility(partner, package, target, matrix_sha)
    if profile is None:
        raise ValueError("Could not generate the installed client's prerelease compatibility")
    return profile


def apply_preload_compatibility(partner, package: str, matrix_sha: str, profile) -> bool:
    folder, files = profile
    q = shlex.quote
    document = f"/sdcard/Android/data/{package}/files/document"
    index = q(document + "/matrix/index")
    verify_index = f'test "$(sha1sum {index} | cut -d " " -f1)" = {q(matrix_sha)}'
    locations = " ".join(q(document + "/" + rel) for rel in files)
    checks = (
        f"set -eu; {verify_index}; for f in {locations}; do "
        'test ! -L "$f"; if [ -f "$f" ]; then sha1sum "$f"; '
        'elif [ ! -e "$f" ]; then printf "missing  %s\\n" "$f"; else exit 1; fi; done'
    )
    installed = {}
    expected_paths = {document + "/" + rel: rel for rel in files}
    for line in partner.run(checks, verify_exit=True).splitlines():
        match = re.fullmatch(r"([a-fA-F0-9]{40}|missing) [ *](.+)", line)
        if match is None or match[2] not in expected_paths:
            continue
        rel = expected_paths[match[2]]
        if rel in installed:
            raise ValueError("Duplicate verification for a preload compatibility file")
        installed[rel] = "" if match[1] == "missing" else match[1].lower()
    if installed.keys() != files.keys():
        raise ValueError("Could not verify installed preload compatibility files")
    pending = []
    for rel, entry in files.items():
        digest = installed[rel]
        if digest == entry["patched"]:
            continue
        if digest not in entry["originals"]:
            raise ValueError(f"Preload compatibility target was modified by another patch: {rel}")
        pending.append((rel, entry["patched"], digest))
    if not pending:
        return False

    SHARE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=SHARE, prefix="preload-compat-") as directory:
        stage = Path(directory)
        operations = ["set -eu", verify_index]
        moves = []
        for i, (rel, digest, original) in enumerate(pending):
            source = stage / str(i)
            shutil.copyfile(folder / rel, source)
            destination = q(document + "/" + rel)
            incoming = q(document + "/" + rel + ".cradle-compat-next")
            backup = q(document + "/" + rel + ".ascnet-backup")
            operations.append(f"test ! -L {destination}; test ! -L {incoming}; test ! -L {backup}")
            if original:
                operations.append(f'test "$(sha1sum {destination} | cut -d " " -f1)" = {q(original)}')
                operations.append(f'if [ -e {backup} ]; then test "$(sha1sum {backup} | cut -d " " -f1)" = {q(original)}; '
                                  f"else cp {destination} {backup}; chmod o+r {backup}; fi")
            else:
                operations.append(f"test ! -e {destination}")
            operations.append(f"cp {q(str(source))} {incoming}; chmod o+r {incoming}")
            operations.append(f'test "$(sha1sum {incoming} | cut -d " " -f1)" = {q(digest)}')
            moves.append(f"mv -f {incoming} {destination}")
        script = stage / "apply.sh"
        script.write_text("\n".join(operations + [
            f"if pidof {q(package)} >/dev/null; then am force-stop {q(package)}; fi",
            f"! pidof {q(package)} >/dev/null", verify_index, *moves, "",
        ]), encoding="utf-8")
        partner.run(f"sh {q(str(script))}", verify_exit=True)
    return True


def apply_generated_startup(partner, package: str, matrix_sha: str, profile) -> bool:
    folder, _ = profile
    manifest = json.loads((folder / "profile.json").read_text(encoding="utf-8"))
    startup = manifest.get("startup")
    if not startup:
        return False
    index = f"/sdcard/Android/data/{package}/files/document/launch/index"
    q = shlex.quote
    current = partner.run(
        f"if [ -f {q(index)} ]; then sha1sum {q(index)} | cut -d ' ' -f1; fi",
        verify_exit=True,
    ).strip()
    if current != startup["officialIndex"]:
        return False

    bundle = "launch/59507b0cd8f6e42f.uab"
    files = {
        "launch/index": {"originals": [startup["officialIndex"]], "patched": startup["installedIndex"]},
        bundle: {"originals": [startup["officialBundle"]], "patched": startup["files"][bundle.split("/")[-1]]},
    }
    for relative, entry in files.items():
        source = folder / relative
        digests = [*entry["originals"], entry["patched"]]
        if (any(not SHA1.fullmatch(digest) for digest in digests) or source.is_symlink()
                or not source.is_file() or source.stat().st_size > 4 * 1024 * 1024
                or not sha_matches(source, source.stat().st_size, entry["patched"])):
            raise ValueError("Generated startup payload failed integrity verification")
    return apply_preload_compatibility(partner, package, matrix_sha, (folder, files))


def finish_preload_compatibility(partner, package: str, target: str, matrix_sha: str) -> None:
    profile = preload_compatibility(partner, package, target, matrix_sha)
    if profile is None:
        raise ValueError("Preload compatibility payload was not installed")
    q = shlex.quote
    index = q(f"/sdcard/Android/data/{package}/files/document/matrix/index")
    partner.run(
        f'i=0; while [ "$i" -lt 240 ]; do '
        f'if [ "$(sha1sum {index} 2>/dev/null | cut -d " " -f1)" = {q(matrix_sha)} ]; then exit 0; fi; '
        'i=$((i+1)); sleep 3; done; exit 1',
        verify_exit=True, timeout=840,
    )
    changed = apply_preload_compatibility(partner, package, matrix_sha, profile)
    changed = apply_generated_startup(partner, package, matrix_sha, profile) or changed
    if changed:
        component = partner.run(f"cmd package resolve-activity --brief -a android.intent.action.MAIN "
                                f"-c android.intent.category.LAUNCHER {q(package)}",
                                verify_exit=True).strip().splitlines()[-1]
        if not re.fullmatch(re.escape(package) + r"/[A-Za-z0-9_.$]+", component):
            raise ValueError("The compatible game launch activity was not found")
        partner.run(f"am start -n {q(component)}", verify_exit=True)
    print(f"Verified preload compatibility {target}", flush=True)


def verify_ready_launch(partner, detector: str, package: str, launch_build: str,
                        game: str, official: Path, installed: Path, compatibility=None) -> None:
    official_hash = hashlib.sha1(official.read_bytes()).hexdigest()
    installed_hash = hashlib.sha1(installed.read_bytes()).hexdigest()
    expected = {row.name: row.sha for row in index_rows(partner, detector, official).values()}
    if installed_hash == official_hash:
        profile_name = "official"
    else:
        startup = {}
        if compatibility is not None:
            manifest = compatibility[0] / "profile.json"
            startup = json.loads(manifest.read_text(encoding="utf-8")).get("startup", {})
        if startup.get("installedIndex") == installed_hash:
            profile = startup
        else:
            runtime = Path(os.environ.get("CRADLE_CLIENT_RUNTIME", Path(__file__).parent))
            profile_path = runtime / "launch-compatibility" / f"{package}.json"
            try:
                profile = json.loads(profile_path.read_text(encoding="utf-8"))
            except FileNotFoundError:
                raise ValueError("Installed startup index differs from the official build and has no verified compatibility profile") from None
        hashes = profile.get("files", {})
        if (profile.get("launchBuild") != launch_build or profile.get("officialIndex") != official_hash
                or profile.get("installedIndex") != installed_hash or not isinstance(hashes, dict)
                or hashes.keys() != expected.keys()
                or any(not isinstance(value, str) or not SHA1.fullmatch(value) for value in hashes.values())):
            raise ValueError("Installed startup index does not match its verified compatibility profile")
        expected = hashes
        profile_name = "compatible"

    q = shlex.quote
    directory = game + "/document/launch"

    files = {"index": installed_hash, **expected}
    lines = [f"{digest}  {name}" for name, digest in files.items()]
    checks = "\n".join(lines)
    partner.run(f"set -eu; cd {q(directory)}; printf '%s\\n' {q(checks)} | sha1sum -c",
                verify_exit=True)
    print(f"Verified startup {launch_build}: {len(expected)} files ({profile_name})", flush=True)

def apply(partner, detector: str, package: str, region: str, version: str, target: str, matrix_sha: str,
          *, keys: list[str] | None = None) -> None:
    report_progress("connect")
    for hosts, release, config in config_candidates(package, region, version, keys):
        if (config.get("PreloadEnable") == "1" and config.get("PreloadSvnVersion") == target
                and config.get("PreloadSha", "").lower() == matrix_sha):
            break
    else:
        raise ValueError("The official preload has changed. Refresh the CDN information first.")
    old_sha = config.get("IndexSha1", "").lower()
    if not SHA1.fullmatch(old_sha):
        raise ValueError("The current official matrix index has no verified SHA-1")
    target_size = int(config.get("PreloadSize", "0"))
    if not 0 < target_size <= 32 * 1024 * 1024:
        raise ValueError("Invalid official preload index size")
    q = shlex.quote
    game = f"/sdcard/Android/data/{package}/files"
    installed = f"{game}/document/matrix/index"
    pre = f"{game}/preload/matrix"
    launch = f"{game}/download/launch"
    partner.run(f"test -f {q(installed)}", verify_exit=True)
    old_digest = partner.run(f"sha1sum {q(installed)}", verify_exit=True).split()[0].lower()
    if old_digest not in (old_sha, matrix_sha):
        raise ValueError("Open the game with its current official data once before applying a preload.")

    ready = partner.run(
        f"if [ -e {q(pre + '/end_index')} ]; then sha1sum {q(pre + '/end_index')}; fi",
        verify_exit=True).split()
    if ready and ready[0].lower() != matrix_sha:
        raise ValueError("The game already has another preload. Finish that update first.")
    if ready and old_digest != matrix_sha:
        start = partner.run(f"sha1sum {q(pre + '/start_index')}", verify_exit=True).split()
        if not start or start[0].lower() != old_digest:
            raise ValueError("The prepared preload belongs to a different installed build")
    metadata = json.loads(fetch(hosts, f"{release}/{target}/LastBuildVersion.json", 256 * 1024))
    launch_build = str(metadata["LeastLaunchVersion"])
    if not re.fullmatch(r"[0-9]{1,10}", launch_build):
        raise ValueError("Invalid official launch revision")
    if str(metadata["LeastVersionFile"]) != target or target not in metadata["VersionOrder"]:
        raise ValueError("The official prerelease metadata does not match the requested revision")
    versions = metadata["VersionPath"]

    SHARE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=SHARE, prefix=f"{region}-{target}-") as temporary:
        stage = Path(temporary)
        launch_index = stage / "launch-index"
        launch_index.write_bytes(fetch(hosts, f"{release}/{launch_build}/launch/index", 1024 * 1024))
        compatibility = prepare_preload_compatibility(partner, package, target, matrix_sha)
        if compatibility is not None and old_digest == matrix_sha:
            apply_preload_compatibility(partner, package, matrix_sha, compatibility)
            apply_generated_startup(partner, package, matrix_sha, compatibility)
        launch_current = stage / "launch-current-index"
        partner.run(f"if [ -f {q(game + '/document/launch/index')} ]; then "
                    f"cp {q(game + '/document/launch/index')} {q(str(launch_current))}; fi", verify_exit=True)
        if old_digest == matrix_sha and launch_current.is_file():
            report_progress("scan")
            try:
                verify_ready_launch(partner, detector, package, launch_build, game, launch_index, launch_current, compatibility)
            except ValueError:
                if launch_current.read_bytes() == launch_index.read_bytes():
                    raise
            else:
                print(f"Verified official preload {target}; game content already applied.", flush=True)
                return

        matrix_pending = not ready and old_digest != matrix_sha
        target_index = stage / "end_index"
        start_index = stage / "start_index"
        matrix = []
        if matrix_pending:
            target_index.write_bytes(fetch(hosts, f"{release}/{target}/matrix/index", target_size, sha=matrix_sha))
            if target_index.stat().st_size != target_size:
                raise ValueError("Official matrix index size mismatch")
            partner.run(f"cp {q(installed)} {q(str(start_index))}", verify_exit=True)
            if not sha_matches(start_index, start_index.stat().st_size, old_digest):
                raise ValueError("The installed client changed during preparation")
            matrix = select_files(index_rows(partner, detector, start_index),
                                  index_rows(partner, detector, target_index), set())
        marker = f"{old_sha}:{matrix_sha}"
        owned = partner.run(f"if [ -f {q(pre + '/.cradle-target')} ]; then cat {q(pre + '/.cradle-target')}; fi",
                            verify_exit=True).strip()
        if matrix_pending and owned and owned != marker:
            raise ValueError("The existing preload belongs to a different release")
        if matrix_pending and not owned:
            patch_dir = q(pre + "/Patch")
            partner.run(f'test ! -d {patch_dir} || test -z "$(ls -A {patch_dir})"', verify_exit=True)
        if matrix:
            packaged = stage / "apk-matrix-index"
            extract = (
                f"for candidate in $(pm path {q(package)}); do "
                f"if unzip -p \"${{candidate#package:}}\" assets/resource/matrix/InPkgIndex > {q(str(packaged))} 2>/dev/null "
                f"&& [ -s {q(str(packaged))} ]; then break; fi; done"
            )
            partner.run(extract, verify_exit=True)
            if packaged.exists() and packaged.stat().st_size:
                package_rows = index_rows(partner, detector, packaged)
                matrix = [row for row in matrix if row.name not in package_rows
                          or package_rows[row.name].flag == 1 or package_rows[row.name].sha != row.sha]
        reused = verified_cache(partner, stage, pre + "/Cache", matrix, replace=owned == marker)
        matrix = [row for row in matrix if row.name not in reused]

        launch_rows = list(index_rows(partner, detector, launch_index).values())
        launch_pending = not launch_current.is_file() or launch_current.read_bytes() != launch_index.read_bytes()
        if not launch_pending:
            launch_rows = []
        elif launch_current.is_file():
            launch_rows = select_files(index_rows(partner, detector, launch_current),
                                      {row.name: row for row in launch_rows}, set())

        launch_pending_index = launch + f"/index_{launch_build}"
        launch_sha = hashlib.sha1(launch_index.read_bytes()).hexdigest()
        pending_launch_check = (
            f"set -- {q(launch)}/index_*; "
            f"if [ -e \"$1\" ]; then test \"$#\" = 1 && test \"$1\" = {q(launch_pending_index)} "
            f"&& test ! -L \"$1\" && test \"$(sha1sum \"$1\" | cut -d ' ' -f1)\" = {q(launch_sha)} "
            "&& printf ready; fi"
        )
        if launch_pending:
            partner.run(pending_launch_check, verify_exit=True)
        reused_launch = verified_cache(partner, stage, launch + "/Cache", launch_rows, replace=False)
        launch_rows = [row for row in launch_rows if row.name not in reused_launch]
        staged_root = f"{game}/.cradle-preload"
        vault = f"{staged_root}/{matrix_sha}-{launch_sha}"
        work_trees = (("matrix", matrix), ("launch", launch_rows))
        outstanding = []
        reserve = 64 * 1024 * 1024
        batch_target = 256 * 1024 * 1024
        inspected = partner.run(
            f"set -eu; test ! -L {q(staged_root)}; test ! -L {q(vault)}; "
            f"if [ -d {q(staged_root)} ]; then du -sk {q(staged_root)}; fi",
            verify_exit=True).split()
        occupied = int(inspected[0]) * 1024 if inspected else 0
        for tree, rows in work_trees:
            destination = vault + "/" + tree
            partner.run(f"test ! -L {q(destination)}", verify_exit=True)
            saved = verified_cache(partner, stage, destination, rows, replace=True)
            outstanding.append((tree, list(download_batches([row for row in rows if row.name not in saved], batch_target))))
        required = sum(row.size for _, batches in outstanding for batch in batches for row in batch)
        peak = max((sum(row.size for row in batch) for _, batches in outstanding for batch in batches), default=0)
        if (occupied + required + peak + reserve > WORK_LIMIT
                or required + peak + reserve > shutil.disk_usage(stage).free):
            raise ValueError("Not enough storage to stage and verify the client update")
        total = sum(len(batch) for _, batches in outstanding for batch in batches)
        print(f"Official client preload: {total} files to download ({required} bytes)", flush=True)
        all_files = sum(len(rows) for _, rows in work_trees)
        all_bytes = sum(row.size for _, rows in work_trees for row in rows)
        transfer = DownloadProgress(all_files, all_bytes, all_files - total, all_bytes - required)
        work = stage / "batch"
        work.mkdir()
        with DownloadConnections() as connections, ThreadPoolExecutor(max_workers=DOWNLOAD_WORKERS) as pool:
            for tree, batches in outstanding:
                destination = vault + "/" + tree
                for batch in batches:
                    def retrieve(row: Row) -> None:
                        fetch(hosts, build_path(release, versions, row, tree), row.size,
                              destination=work / row.name, sha=row.sha, progress=transfer.update,
                              connections=connections)
                    for result in as_completed(pool.submit(retrieve, row) for row in batch):
                        result.result()
                        transfer.complete()

                    script = stage / "stage-batch.sh"
                    incoming = destination + "/.incoming"
                    operations = ["set -eu", f"test ! -L {q(destination)}; test ! -L {q(incoming)}",
                                  f"mkdir -p {q(incoming)}"]
                    checks = []
                    for first in range(0, len(batch), 128):
                        group = batch[first:first + 128]
                        for row in group:
                            path = f"{destination}/{row.name}"
                            pending = f"{incoming}/{row.name}"
                            operations.append(f"test ! -L {q(path)}; test ! -L {q(pending)}")
                            checks.append(f"{row.sha}  {pending}")
                        inputs = " ".join(q(str(work / row.name)) for row in group)
                        operations.append(f"cp -f -t {q(incoming)} -- {inputs}")
                    operations.append(f"printf '%s\\n' {q(chr(10).join(checks))} | sha1sum -c >/dev/null")
                    for first in range(0, len(batch), 128):
                        pending = " ".join(q(f"{incoming}/{row.name}") for row in batch[first:first + 128])
                        operations.append(f"mv -f -t {q(destination)} -- {pending}")
                    operations.append(f"rmdir {q(incoming)} 2>/dev/null || :")
                    script.write_text("\n".join(operations) + "\n", encoding="utf-8")
                    partner.run(f"sh {q(str(script))}", verify_exit=True, timeout=1800)
                    for row in batch:
                        (work / row.name).unlink()

        staged_checks = stage / "staged.sha1"
        if matrix or launch_rows:
            staged_checks.write_text("".join(
                f"{row.sha}  {vault}/{tree}/{row.name}\n" for tree, rows in work_trees for row in rows
            ), encoding="utf-8")
            partner.run(f"sha1sum -c {q(str(staged_checks))} >/dev/null", verify_exit=True, timeout=1800)

        launch_document = game + "/document/launch/index"
        launch_check = (
            f"test \"$(sha1sum {q(launch_document)} | cut -d ' ' -f1)\" = "
            f"{q(hashlib.sha1(launch_current.read_bytes()).hexdigest())}"
            if launch_current.is_file() else f"test ! -e {q(launch_document)}"
        )
        partner.run(f"set -eu; if pidof {q(package)} >/dev/null; then am force-stop {q(package)}; fi; "
                    f"! pidof {q(package)} >/dev/null;"
                    f" test \"$(sha1sum {q(installed)} | cut -d ' ' -f1)\" = {q(old_digest)};"
                    f" {launch_check}", verify_exit=True)
        launch_sealed = launch_pending and partner.run(pending_launch_check, verify_exit=True).strip() == "ready"
        if matrix_pending:
            partner.run(f"test ! -e {q(pre + '/end_index')}", verify_exit=True)
        operations = []
        if matrix_pending:
            operations.extend((f"mkdir -p {q(pre)}", f"printf %s {q(marker)} > {q(pre + '/.cradle-target')}"))
        for (tree, rows), destination in zip(work_trees, (pre + "/Cache", launch + "/Cache")):
            if not rows:
                continue
            path = q(destination)
            operations.append(f"mkdir -p {path}; if [ \"$(stat -c %u {path})\" = 2000 ]; then chmod o+rwx {path}; fi")
            for first in range(0, len(rows), 128):
                group = rows[first:first + 128]
                for row in group:
                    dest = q(f"{destination}/{row.name}")
                    staged = q(f"{vault}/{tree}/{row.name}")
                    operations.append(f"test -f {staged}; test ! -L {staged}; test ! -L {dest}")
                files = " ".join(q(f"{vault}/{tree}/{row.name}") for row in group)
                operations.extend((f"chmod o+rw -- {files}", f"mv -f -t {path} -- {files}"))
        def publish(source: Path, destination: str) -> None:
            operations.extend((f"cp {q(str(source))} {q(destination + '.cradle-new')}",
                               f"chmod o+rw {q(destination + '.cradle-new')}",
                               f"mv -f {q(destination + '.cradle-new')} {q(destination)}"))
        for directory, files in ((launch + "/Cache", reused_launch), (pre + "/Cache", reused)):
            if files:
                path = q(directory)
                operations.append(f"if [ \"$(stat -c %u {path})\" = 2000 ]; then chmod o+rwx {path}; fi")
            for name, digest in files.items():
                cached = q(directory + "/" + name)
                operations.extend((f"test ! -L {cached}",
                                   f"test \"$(sha1sum {cached} | cut -d ' ' -f1)\" = {q(digest)}",
                                   f"if [ \"$(stat -c %u {cached})\" = 2000 ]; then chmod o+rw {cached}; fi"))
        if launch_pending:
            for directory in (game + "/download", launch):
                path = q(directory)
                operations.append(f"mkdir -p {path}; if [ \"$(stat -c %u {path})\" = 2000 ]; then chmod o+rwx {path}; fi")
            if launch_sealed:
                path = q(launch_pending_index)
                operations.append(f"if [ \"$(stat -c %u {path})\" = 2000 ]; then chmod o+rw {path}; fi")
            else:
                publish(launch_index, launch_pending_index)
        if matrix_pending:
            for directory in (game + "/preload", pre, pre + "/Patch", pre + "/Cache"):
                path = q(directory)
                operations.append(f"mkdir -p {path}; if [ \"$(stat -c %u {path})\" = 2000 ]; then chmod o+rwx {path}; fi")
            publish(start_index, pre + "/start_index")
            publish(target_index, pre + "/end_index")
        if operations:
            report_progress("write")
            script = stage / "install.sh"
            script.write_text(f"set -eu\n! pidof {q(package)} >/dev/null || exit 20\n" + "\n".join(operations) + "\n",
                              encoding="utf-8")
            partner.run(f"sh {q(str(script))}", verify_exit=True, timeout=1800)
        if matrix or launch_rows:
            partner.run(f"rmdir {q(vault + '/matrix')} {q(vault + '/launch')} {q(vault)} {q(staged_root)} 2>/dev/null || :",
                        verify_exit=True)
        if compatibility is not None and old_digest != matrix_sha:
            print(f"CRADLE_COMPAT_PENDING {matrix_sha}", flush=True)
        print(f"Verified official preload {target}; game content staged for its updater.", flush=True)


def repair_plan(index_sha: str, rows: dict[str, Row]) -> str:
    data = [(r.name, r.sha, r.size, r.build) for r in sorted(rows.values(), key=lambda row: row.name)]
    return hashlib.sha256(json.dumps([index_sha, data], separators=(",", ":")).encode()).hexdigest()


# Keep verified originals outside both the game's updater-managed matrix and Cradle's replaced release tree.
ORIGINAL_VAULT = Path.home() / ".local/share/cradle-mod-originals"
ORIGINAL_LIMIT = 256 * 1024 * 1024
RECOVERY_PACKAGE = re.compile(r"com\.(?:kurogame|herogame)\.(?:gplay\.)?(?:punishing\.grayraven\.(?:en|jp|tw|kr)|haru\.(?:kuro|hero))")


def recovery_phase(phase: str) -> None:
    # setup.sh's logged-command wrapper keeps stderr in mod-apply.log, and mod-alive reads phase= lines.
    import sys
    print(f"phase={phase} status=running", file=sys.stderr, flush=True)


def cache_original(package: str, bundle: str, source: Path) -> None:
    """Only call after --stage-original succeeded; sources are verified against the active index there."""
    if not RECOVERY_PACKAGE.fullmatch(package) or not re.fullmatch(r"(?:[0-9a-f]{16}|[0-9a-f]{40})\.uab", bundle):
        raise ValueError("Invalid original-cache address")
    size = source.stat().st_size
    if not 0 < size <= ORIGINAL_LIMIT:
        raise ValueError("Original exceeds cache size limit")
    with source.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha1").hexdigest()
    folder = ORIGINAL_VAULT / package
    folder.mkdir(mode=0o700, parents=True, exist_ok=True)
    destination = folder / f"{bundle}.{digest}"
    if sha_matches(destination, size, digest):
        return
    if shutil.disk_usage(folder).free < size + 64 * 1024 * 1024:
        raise OSError("Insufficient space for an independent MOD original")
    with tempfile.NamedTemporaryFile(dir=folder, prefix=".original-", delete=False) as tmp:
        temporary = Path(tmp.name)
    try:
        shutil.copyfile(source, temporary)
        if not sha_matches(temporary, size, digest):
            raise ValueError("MOD original changed while archiving")
        os.replace(temporary, destination)
    finally:
        temporary.unlink(missing_ok=True)
    # Keep the newest two verified copies per client, including different physical bundle names.
    retained = sorted((f for f in folder.iterdir() if f.is_file() and not f.is_symlink()
                       and re.fullmatch(r"[0-9a-f]{16}(?:[0-9a-f]{24})?\.uab\.[0-9a-f]{40}", f.name)),
                      key=lambda f: f.stat().st_mtime_ns, reverse=True)
    for old in retained[2:]:
        old.unlink(missing_ok=True)


def recover_missing_lua_backup(partner, detector: str, package: str, region: str, version: str,
                               bundle: str, *, keys: list[str] | None = None, repair_target: bool = False) -> None:
    """Recover a uniquely identified Lua original, using only its current index row.
    Retain invalid files; replace a damaged game target only if its Lua structure is not readable.
    """
    if (not RECOVERY_PACKAGE.fullmatch(package) or region not in REGIONS
            or (region != "cn" and not package.endswith("." + region))
            or (region == "cn" and not package.endswith((".haru.hero", ".haru.kuro")))
            or not re.fullmatch(r"(?:[0-9a-f]{16}|[0-9a-f]{40})\.uab", bundle)):
        raise ValueError("MOD_ORIGINAL_ID: Invalid Lua recovery address")
    q = shlex.quote
    root = f"/sdcard/Android/data/{package}/files/document/matrix"
    installed = root + "/index"
    target = root + "/" + bundle
    backup = target + ".ascnet-backup"
    meta = backup + ".meta"
    stopped = f"if pidof {q(package)} >/dev/null 2>&1; then echo 'MOD_GAME_RUNNING: Close PGR before repairing MODs.' >&2; exit 20; fi"
    recovery_phase("Checking Lua original")
    output = partner.run(f"sha1sum {q(installed)}", verify_exit=True)
    digest = next((m.group(1).lower() for line in output.splitlines()
                   if (m := re.match(r"^([a-fA-F0-9]{40})\s", line.strip()))), "")
    if not SHA1.fullmatch(digest):
        raise ValueError("MOD_INDEX_INVALID: Invalid installed matrix SHA-1")
    unchanged = f'test "$(sha1sum {q(installed)} | cut -d " " -f1)" = {q(digest)}'
    partner.run(f"set -eu; {stopped}; {unchanged}; test ! -L {q(backup)}; test ! -L {q(target)}; test ! -L {q(meta)}", verify_exit=True)

    SHARE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=SHARE, prefix="lua-original-") as tmp:
        index = Path(tmp) / "index"
        partner.run(f"set -eu; {stopped}; {unchanged}; cp {q(installed)} {q(str(index))}", verify_exit=True)
        if index.stat().st_size > INDEX_LIMIT or not sha_matches(index, index.stat().st_size, digest):
            raise ValueError("MOD_INDEX_CHANGED: The active matrix index changed during Lua recovery")
        row = index_rows(partner, detector, index).get(bundle)
        if row is None or not 0 < row.size <= min(ORIGINAL_LIMIT, shutil.disk_usage(tmp).free // 2):
            raise ValueError("MOD_ORIGINAL_ID: Invalid original Lua bundle or insufficient recovery space")
        source = Path(tmp) / bundle
        recovery_phase("Checking saved Lua originals")
        cached = ORIGINAL_VAULT / package / f"{bundle}.{row.sha}"
        if sha_matches(cached, row.size, row.sha):
            shutil.copyfile(cached, source)
        else:
            # A good backup with damaged metadata needs no network; the original game file is equally valid.
            for existing in (backup, target):
                partner.run(f"set -eu; {stopped}; {unchanged}; if [ -f {q(existing)} ] && [ ! -L {q(existing)} ] "
                            f'&& [ "$(stat -c %s {q(existing)})" = {row.size} ] '
                            f'&& [ "$(sha1sum {q(existing)} | cut -d " " -f1)" = {q(row.sha)} ]; then '
                            f"cp {q(existing)} {q(str(source))}; fi", verify_exit=True)
                if sha_matches(source, row.size, row.sha):
                    break
        if not sha_matches(source, row.size, row.sha):
            recovery_phase("Resolving official CDN for Lua repair")
            try:
                for hosts, release, config in config_candidates(package, region, version,
                        keys if keys is not None else installed_config_keys(partner, package, region, version)):
                    official = {config.get("IndexSha1", "").lower(): config.get("LeastVersionFile", "")}
                    if config.get("PreloadEnable") == "1":
                        official[config.get("PreloadSha", "").lower()] = config.get("PreloadSvnVersion", "")
                    revision = official.get(digest, "")
                    if re.fullmatch(r"[0-9]{1,10}", revision):
                        break
                else:
                    raise ValueError("MOD_INDEX_UNADVERTISED: No official CDN configuration matches the installed matrix index")
            except OSError as error:
                raise ValueError(f"MOD_CDN_CONFIG: {str(error)[-800:]}") from error
            recovery_phase("Downloading original Lua bundle")
            try:
                metadata = json.loads(fetch(hosts, f"{release}/{revision}/LastBuildVersion.json", 256 * 1024))
                if str(metadata["LeastVersionFile"]) != revision or revision not in metadata["VersionOrder"]:
                    raise ValueError("Recovery metadata does not match the applied build")
                fetch(hosts, build_path(release, metadata["VersionPath"], row, "matrix"), row.size,
                      destination=source, sha=row.sha)
            except (OSError, KeyError, ValueError) as error:
                raise ValueError(f"MOD_CDN_DOWNLOAD: {str(error)[-800:]}") from error
        recovery_phase("Verifying recovered Lua original")
        if not sha_matches(source, row.size, row.sha):
            raise ValueError("MOD_ORIGINAL_HASH: Original Lua recovery failed verification")

        # Stage a verified replacement before moving anything. Preserve old backups/metadata and damaged targets.
        # Recheck stopped state and index immediately before the atomic rename. A valid MOD is never replaced here.
        recovery_phase("Restoring verified Lua original")
        import secrets
        candidate = backup + ".repair-" + secrets.token_hex(8)
        preserve = ('preserve() { if [ -f "$1" ]; then i=0; '
                    'while [ -e "$1.preserved.$i" ] || [ -L "$1.preserved.$i" ]; do i=$((i+1)); done; '
                    'cp -p "$1" "$1.preserved.$i" 2>/dev/null || cp -f "$1" "$1.preserved.$i"; '
                    'cmp -s "$1" "$1.preserved.$i"; fi; }; ')
        replace_target = ""
        if repair_target:
            replace_target = (
                f"if [ ! -f {q(target)} ] || ! {q(detector)} --verify {q(target)} >/dev/null 2>&1; then "
                f"preserve {q(target)}; {stopped}; {unchanged}; "
                f"if [ -f {q(target)} ]; then cp {q(candidate)} {q(candidate + '.target')}; "
                f' test "$(sha1sum {q(candidate + ".target")} | cut -d " " -f1)" = {q(row.sha)}; '
                f"chmod o+r {q(candidate + '.target')}; mv -f {q(candidate + '.target')} {q(target)}; else "
                f"{q(detector)} --publish-missing {q(str(source))} {q(target)} {row.size} {q(row.sha)}; "
                f"chmod o+r {q(target)}; fi; "
                f'test "$(sha1sum {q(target)} | cut -d " " -f1)" = {q(row.sha)}; fi; ')
        try:
            partner.run(
                f"set -eu; {stopped}; {unchanged}; test ! -L {q(backup)}; test ! -L {q(meta)}; test ! -L {q(target)}; "
                f"{q(detector)} --verify {q(str(source))}; {preserve}"
                f"trap 'rm -f {q(candidate)} {q(candidate + '.target')}' EXIT; "
                f"{q(detector)} --publish-missing {q(str(source))} {q(candidate)} {row.size} {q(row.sha)}; "
                f'test "$(sha1sum {q(candidate)} | cut -d " " -f1)" = {q(row.sha)}; '
                + replace_target
                + f"preserve {q(backup)}; preserve {q(meta)}; {stopped}; {unchanged}; "
                f"mv -f {q(candidate)} {q(backup)}; rm -f {q(meta)}; "
                f'test "$(sha1sum {q(backup)} | cut -d " " -f1)" = {q(row.sha)}',
                verify_exit=True)
        except RuntimeError as error:
            raise ValueError(f"MOD_ORIGINAL_PUBLISH: {error}") from error
        try:
            cache_original(package, bundle, source)
        except (OSError, ValueError):
            pass


def audit(partner, detector: str, package: str, region: str, version: str, plan: str | None, selected: str | None = None, missing_only: bool = False,
          close_game: bool = False, *, keys: list[str] | None = None) -> None:
    report_progress("connect")
    q = shlex.quote
    root = f"/sdcard/Android/data/{package}/files/document/matrix"
    installed = f"{root}/index"
    digest = partner.run(f"sha1sum {q(installed)}", verify_exit=True).split()[0].lower()
    if not SHA1.fullmatch(digest):
        raise ValueError("Invalid installed matrix SHA-1")
    for hosts, release, config in config_candidates(package, region, version, keys):
        official = {config.get("IndexSha1", "").lower(): config.get("LeastVersionFile", "")}
        if config.get("PreloadEnable") == "1":
            official[config.get("PreloadSha", "").lower()] = config.get("PreloadSvnVersion", "")
        revision = official.get(digest, "")
        if re.fullmatch(r"[0-9]{1,10}", revision):
            break
    else:
        print("CRADLE_AUDIT_INDEX_DIFFERENT", flush=True)
        return

    SHARE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=SHARE, prefix="matrix-audit-") as temporary:
        stage = Path(temporary)
        index = stage / "index"
        packaged = stage / "InPkgIndex"
        check_index = f'test "$(sha1sum {q(installed)} | cut -d " " -f1)" = {q(digest)}'
        partner.run(
            f"set -eu; cp {q(installed)} {q(str(index))}; "
            f"for candidate in $(pm path {q(package)}); do "
            f'if unzip -p "${{candidate#package:}}" assets/resource/matrix/InPkgIndex > {q(str(packaged))} 2>/dev/null '
            f"&& [ -s {q(str(packaged))} ]; then exit 0; fi; done; exit 21",
            verify_exit=True)
        if not sha_matches(index, index.stat().st_size, digest):
            raise ValueError("The active matrix index changed during the integrity check")

        mode = "missing" if missing_only or plan is not None else "full"
        report = stage / "report.tsv"
        report_progress("scan")
        scan_progress = stage / "scan"
        command = (f"{q(detector)} --audit-matrix {q(str(index))} {q(str(packaged))} "
                   f"{q(root)} {mode} {q(str(scan_progress))} > {q(str(report))}")
        if mode == "missing":
            partner.run(command, verify_exit=True, timeout=1800)
        else:
            previous = ""
            with ThreadPoolExecutor(max_workers=1) as pool:
                scan = pool.submit(partner.run, command, verify_exit=True, timeout=1800)
                while not scan.done():
                    try:
                        scan.result(timeout=3)
                    except TimeoutError:
                        text = scan_progress.read_text(encoding="utf-8") if scan_progress.exists() else ""
                        if text != previous and re.fullmatch(r"[0-9]+ [0-9]+", text):
                            done, total = map(int, text.split())
                            report_progress("scan", done, total)
                            previous = text
                scan.result()
        if report.stat().st_size > INDEX_LIMIT:
            raise ValueError("Matrix integrity report is too large")
        lines = report.read_text(encoding="utf-8").strip().splitlines()
        if not lines or not re.fullmatch(r"audit\t[0-9]+\t[0-9]+", lines[-1]):
            raise ValueError("Incomplete matrix integrity check")
        _, matched, changed = lines.pop().split("\t")
        missing = parse_rows(lines)
        size = sum(row.size for row in missing.values())
        receipt = repair_plan(digest, missing)
        partner.run(check_index, verify_exit=True)
        if plan is None:
            if missing_only:
                print(f"CRADLE_AUDIT_FAST {len(missing)} {size} {receipt}", flush=True)
            else:
                print(f"CRADLE_AUDIT {len(missing)} {matched} {changed} {size} {receipt}", flush=True)
            return
        if receipt != plan:
            print("CRADLE_AUDIT_PLAN_DIFFERENT", flush=True)
            return
        if selected is not None:
            if selected not in missing:
                print("CRADLE_AUDIT_FILE_NOT_MISSING", flush=True)
                return
            missing = {selected: missing[selected]}
            size = missing[selected].size
        if size * 2 + 64 * 1024 * 1024 > min(WORK_LIMIT, shutil.disk_usage(stage).free):
            raise ValueError("Insufficient space for the verified repair")
        if missing:
            stopped = f"! pidof {q(package)} >/dev/null"
            if not close_game and partner.run(
                    f"if {stopped}; then printf stopped; fi", verify_exit=True).strip() != "stopped":
                print("CRADLE_AUDIT_GAME_RUNNING", flush=True)
                return
            metadata = json.loads(fetch(hosts, f"{release}/{revision}/LastBuildVersion.json", 256 * 1024))
            if str(metadata["LeastVersionFile"]) != revision or revision not in metadata["VersionOrder"]:
                raise ValueError("Repair metadata does not match the applied build")
            versions = metadata["VersionPath"]
            transfer = DownloadProgress(len(missing), size)

            def retrieve(row: Row) -> None:
                fetch(hosts, build_path(release, versions, row, "matrix"), row.size,
                      destination=stage / row.name, sha=row.sha, progress=transfer.update,
                      connections=connections)

            with DownloadConnections() as connections, ThreadPoolExecutor(max_workers=DOWNLOAD_WORKERS) as pool:
                for result in as_completed(pool.submit(retrieve, row) for row in missing.values()):
                    result.result()
                    transfer.complete()
            if close_game:
                partner.run(f"set -eu; {check_index}; if pidof {q(package)} >/dev/null; then "
                            f"am force-stop {q(package)}; fi; {stopped}", verify_exit=True)
        restored = 0
        rows = list(missing.values())
        if rows:
            report_progress("write", 0, len(rows))
        for start in range(0, len(rows), 24):
            operations = ["set -eu", stopped, check_index]
            for row in rows[start:start + 24]:
                destination = f"{root}/{row.name}"
                operations.extend((
                    f"if [ ! -e {q(destination)} ] && [ ! -L {q(destination)} ]; then",
                    f"  {stopped}",
                    f"  {q(detector)} --publish-missing {q(str(stage / row.name))} "
                    f"{q(destination)} {row.size} {q(row.sha)}",
                    "fi",
                ))
            command = "\n".join(operations)
            partner.run(f"sh -c {q(command)} > {q(str(report))}", verify_exit=True, timeout=1800)
            restored += report.read_text(encoding="utf-8").splitlines().count("restored")
            report_progress("write", min(start + 24, len(rows)), len(rows))
        print(f"CRADLE_REPAIRED {restored}", flush=True)

def main() -> None:
    import argparse
    import shutil
    from uuid import uuid4

    from modctl import PACKAGE, connected_client

    parser = argparse.ArgumentParser()
    parser.add_argument("active", type=Path)
    parser.add_argument("operation", choices=("apply", "compat", "quick", "audit", "repair"))
    parser.add_argument("package")
    parser.add_argument("region", choices=REGIONS)
    parser.add_argument("version")
    parser.add_argument("parameters", nargs="*")
    parser.add_argument("--config-key")
    args = parser.parse_args()
    if args.config_key is not None and not re.fullmatch(r"[A-Za-z0-9_-]{16}", args.config_key):
        parser.error("Invalid CDN key hint")
    if (not PACKAGE.fullmatch(args.package)
            or not re.fullmatch(r"[0-9]{1,3}(?:\.[0-9]{1,3}){2}", args.version)):
        parser.error("Invalid Android client or application version")
    canonical = REGIONS[args.region][0]
    if args.region == "cn":
        compatible = args.package in ("com.kurogame.haru.hero", "com.kurogame.haru.kuro")
    else:
        compatible = canonical.rsplit(".", 1)[1] == args.package.rsplit(".", 1)[1]
    if not compatible:
        parser.error("Client and CDN regions differ")
    if args.operation in ("apply", "compat"):
        if (len(args.parameters) != 2 or not re.fullmatch(r"[0-9]{1,10}", args.parameters[0])
                or not SHA1.fullmatch(args.parameters[1])):
            parser.error("Invalid prerelease build or checksum")
    elif args.operation == "repair":
        if len(args.parameters) != 1 or not re.fullmatch(r"[0-9a-f]{64}", args.parameters[0]):
            parser.error("Invalid resource repair plan")
    elif args.parameters:
        parser.error("Unexpected resource arguments")

    partner = connected_client(str(args.active / "rish" / "rish"))
    if args.operation == "compat":
        finish_preload_compatibility(partner, args.package, args.parameters[0], args.parameters[1].lower())
        return
    detector = args.active / "runtime" / "moddetect-aarch64"
    with detector.open("rb") as source:
        expected = hashlib.file_digest(source, "sha256").hexdigest()
    SHARE.mkdir(parents=True, exist_ok=True)
    q = shlex.quote
    with tempfile.TemporaryDirectory(dir=SHARE, prefix="cdn-tool-") as work:
        shared = Path(work) / "moddetect"
        shutil.copyfile(detector, shared)
        remote = "/data/local/tmp/cradle-cdn-" + uuid4().hex
        try:
            partner.run(
                f"set -eu; cp {q(str(shared))} {q(remote)}; "
                f'test "$(sha256sum {q(remote)} | cut -d " " -f1)" = {expected}; chmod 700 {q(remote)}',
                verify_exit=True)
            common = (partner, remote, args.package, args.region, args.version)
            keys = installed_config_keys(partner, args.package, args.region, args.version)
            if args.config_key and args.config_key not in keys:
                keys.append(args.config_key)
            if args.operation == "apply":
                target, sha = args.parameters
                apply(*common, target, sha.lower(), keys=keys)
            else:
                plan = args.parameters[0] if args.operation == "repair" else None
                audit(*common, plan, missing_only=args.operation == "quick", close_game=plan is not None, keys=keys)
        finally:
            partner.run(f"rm -f {q(remote)}", verify_exit=True)


if __name__ == "__main__":
    main()
