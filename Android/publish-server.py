import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import quote

TAG = "android-server-latest"
POINTER = "android-server.json"
NEXT = "android-server.next.json"
PREVIOUS = "android-server.previous.json"
PAYLOAD = re.compile(r"server-[0-9a-f]{40}\.tar\.gz")
PARTS = re.compile(r"server-([0-9a-f]{40})\.parts")
PART = re.compile(r"server-part-([0-9a-f]{64})\.tar\.gz")
SOURCE = re.compile(r"[0-9a-f]{64}")
# What the release page says. It is the server on its own, rebuilt from main, that installed apps update their server from;
# people install the app from the android-vX.Y.Z release instead.
TITLE = "サーバーのみ（常に最新）/ Server only (always the latest)"
NOTES = """\
**これはアプリではありません。** Infinite Loop のサーバー本体だけを置いている場所です。

- main のサーバーが変わるたびに自動で作り直され、いつも最新の 1 つだけが置かれています。
- アプリは「サーバーを更新」で、ここから最新のサーバーを取ってきます（変わった部分だけをダウンロードします）。
- アプリを入れる・更新するときは、`android-v` で始まるリリースの Infinite-Loop.apk を使ってください。ここのファイルを手で使う必要はありません。
- サーバーに関係しない変更では作り直されません。

---

**This is not the app.** It holds only the Infinite Loop server.

- It is rebuilt automatically whenever the server on main changes, and only the newest build is kept here.
- The app's "Update server" downloads the latest server from here (only the parts that changed).
- To install or update the app, use Infinite-Loop.apk from a release whose tag starts with `android-v`. Nothing here needs to be downloaded by hand.
- Changes that do not touch the server do not rebuild it.
"""


def read_parts(text):
    """The parts a manifest lists, in order, as (sha256, size, name); ValueError when it is not one server_parts.py wrote."""
    result = []
    for line in text.splitlines():
        fields = line.split()
        if len(fields) != 3 or not re.fullmatch(r"[0-9a-f]{64}", fields[0]) or not fields[1].isdigit() \
                or fields[2] != f"server-part-{fields[0]}.tar.gz":
            raise ValueError("Invalid server parts manifest")
        result.append((fields[0], int(fields[1]), fields[2]))
    if not 1 <= len(result) <= 64:
        raise ValueError("Invalid server parts manifest")
    return result


def local_parts(directory, commit, digest):
    """The parts of this build when they add up to the payload byte for byte, else None (the app then takes the payload)."""
    manifest = directory / f"server-{commit}.parts"
    if not manifest.is_file():
        return None
    parts = read_parts(manifest.read_text(encoding="utf-8"))
    whole = hashlib.sha256()
    for sha, size, name in parts:
        data = (directory / name).read_bytes()
        if len(data) != size or hashlib.sha256(data).hexdigest() != sha:
            raise ValueError("Server part does not match its manifest")
        whole.update(data)
    if whole.hexdigest() != digest:
        raise ValueError("Server parts do not add up to the payload")
    return manifest, parts


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True).strip()


def publish(directory, repository, branch, commit, force=False):
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("Invalid commit")
    payload = directory / f"server-{commit}.tar.gz"
    with payload.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    built = json.loads((directory / POINTER).read_text())
    source = built.get("source")
    if {key: value for key, value in built.items() if key != "source"} != {"commit": commit, "sha256": digest} or \
            (source is not None and not (isinstance(source, str) and SOURCE.fullmatch(source))):
        raise ValueError("Artifact digest does not match its manifest")

    api = f"repos/{repository}"

    def current():
        branch_name = quote(branch, safe="")
        runs = f"{api}/actions/workflows/android-server.yml/runs?branch={branch_name}&per_page=1"
        if gh("api", runs, "--jq", ".workflow_runs[0].head_sha") != commit:
            return False
        comparison = f"{api}/compare/{commit}...{branch_name}?per_page=1"
        return gh("api", comparison, "--jq", ".status") in ("identical", "ahead")

    if not current():
        return
    try:
        release, title, notes = json.loads(gh("api", "--include", f"{api}/releases/tags/{TAG}", "--jq",
                                              "[.id, .name, .body] | @json").splitlines()[-1])
        release = str(release)
    except subprocess.CalledProcessError as error:
        if not re.search(r"(?m)^HTTP/\S+\s+404\b", error.output):
            raise
        gh("release", "create", TAG, "--repo", repository, "--target", commit, "--prerelease",
           "--latest=false", "--title", TITLE, "--notes", NOTES)
        release = gh("api", f"{api}/releases/tags/{TAG}", "--jq", ".id")
        title, notes = TITLE, NOTES
    if (title, (notes or "").strip()) != (TITLE, NOTES.strip()):
        gh("release", "edit", TAG, "--repo", repository, "--title", TITLE, "--notes", NOTES)

    def assets():
        result = gh("api", "--paginate", f"{api}/releases/{release}/assets?per_page=100", "--jq", ".[] | @json")
        return {asset["name"]: asset for asset in map(json.loads, result.splitlines())}

    def rename(asset, name):
        gh("api", "--method", "PATCH", f"{api}/releases/assets/{asset['id']}", "-f", f"name={name}")

    def delete(asset):
        gh("api", "--method", "DELETE", f"{api}/releases/assets/{asset['id']}")

    listed = assets()
    if POINTER not in listed and PREVIOUS in listed:
        rename(listed[PREVIOUS], POINTER)
        listed = assets()
    previous = {}
    if POINTER in listed:
        previous = json.loads(gh("api", "-H", "Accept: application/octet-stream", f"{api}/releases/assets/{listed[POINTER]['id']}"))
    # A build of the same server sources is already what the apps update from: publishing this commit would only offer
    # every app an update that changes nothing.
    if source and not force and previous.get("source") == source and previous.get("commit") != commit:
        print(f"android-server-latest already has a build of these server sources ({previous.get('commit')}); not published")
        return
    existing = listed.get(payload.name)
    if existing and existing["state"] == "starter":
        delete(existing)
        existing = None
    if not existing:
        gh("release", "upload", TAG, str(payload), "--repo", repository)
        listed = assets()
    remote = listed[payload.name]
    remote_digest = remote.get("digest") or ""
    if (remote["state"] != "uploaded" or remote["size"] <= 0 or
            not re.fullmatch(r"sha256:[0-9a-f]{64}", remote_digest) or
            (not existing and remote_digest != f"sha256:{digest}")):
        raise ValueError("Invalid uploaded server payload")

    # The parts go up before the pointer moves, so an app that sees the new revision finds its parts. They only describe
    # the payload uploaded by this run: a payload kept from an earlier build of the commit keeps the manifest it had.
    parts = local_parts(directory, commit, digest) if not existing else None
    if parts:
        manifest, entries = parts
        for sha, size, name in entries:
            asset = listed.get(name)
            if asset and asset["state"] == "uploaded" and asset.get("digest") == f"sha256:{sha}" and asset["size"] == size:
                continue
            if asset:
                delete(asset)
            gh("release", "upload", TAG, str(directory / name), "--repo", repository)
        listed = assets()
        for sha, size, name in entries:
            if listed.get(name, {}).get("digest") != f"sha256:{sha}":
                raise ValueError("Invalid uploaded server part")
        if manifest.name in listed:
            delete(listed[manifest.name])
        gh("release", "upload", TAG, str(manifest), "--repo", repository)
        listed = assets()
        if listed[manifest.name].get("digest") != "sha256:" + hashlib.sha256(manifest.read_bytes()).hexdigest():
            raise ValueError("Invalid uploaded server parts manifest")

    version = previous.get("version", "0.0.0")
    if not re.fullmatch(r"0\.0\.[0-9]+", version):
        raise ValueError("Invalid server version")
    if previous.get("commit") != commit:
        version = f"0.0.{int(version[4:]) + 1}"
    candidate = directory / NEXT
    pointer = {"commit": commit, "sha256": remote_digest[7:], "version": version}
    if source:
        pointer["source"] = source
    candidate.write_text(json.dumps(pointer) + "\n", encoding="utf-8")
    expected = "sha256:" + hashlib.sha256(candidate.read_bytes()).hexdigest()
    if listed.get(POINTER, {}).get("digest") != expected:
        gh("release", "upload", TAG, str(candidate), "--repo", repository, "--clobber")
        listed = assets()
        if listed[NEXT]["digest"] != expected:
            raise ValueError("Invalid uploaded update manifest")
        if not current():
            delete(listed[NEXT])
            if not existing:
                delete(remote)
            return
        if PREVIOUS in listed:
            delete(listed[PREVIOUS])
        if POINTER in listed:
            rename(listed[POINTER], PREVIOUS)
        try:
            rename(listed[NEXT], POINTER)
        except subprocess.CalledProcessError:
            if POINTER in listed and POINTER not in assets():
                rename(listed[POINTER], POINTER)
            raise

    if gh("api", f"{api}/git/ref/tags/{TAG}", "--jq", ".object.sha") != commit:
        gh("api", "--method", "PATCH", f"{api}/git/refs/tags/{TAG}", "-f", f"sha={commit}", "-F", "force=true")
    older = sorted((asset for name, asset in listed.items() if PAYLOAD.fullmatch(name) and name != payload.name),
                   key=lambda asset: asset["id"], reverse=True)
    for asset in older[2:]:
        delete(asset)
    # Manifests of payloads that are gone, and parts no remaining manifest lists, go too.
    listed = assets()
    kept = {name[7:47] for name in listed if PAYLOAD.fullmatch(name)}
    needed = set()
    for name, asset in listed.items():
        match = PARTS.fullmatch(name)
        if not match:
            continue
        if match.group(1) not in kept:
            delete(asset)
            continue
        text = gh("api", "-H", "Accept: application/octet-stream", f"{api}/releases/assets/{asset['id']}")
        needed.update(part for _, _, part in read_parts(text))
    for name, asset in listed.items():
        if PART.fullmatch(name) and name not in needed:
            delete(asset)


if __name__ == "__main__":
    publish(Path(sys.argv[1]), os.environ["GITHUB_REPOSITORY"], os.environ["DEFAULT_BRANCH"], os.environ["GITHUB_SHA"],
            force=os.environ.get("FORCE_PUBLISH") == "true")
