import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path

TAG = "android-server-latest"
POINTER = "android-server.json"
NEXT = "android-server.next.json"
PREVIOUS = "android-server.previous.json"
PAYLOAD = re.compile(r"server-[0-9a-f]{40}\.tar\.gz")


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True).strip()


def publish(directory, repository, branch, commit):
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("Invalid commit")
    payload = directory / f"server-{commit}.tar.gz"
    with payload.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if json.loads((directory / POINTER).read_text()) != {"commit": commit, "sha256": digest}:
        raise ValueError("Artifact digest does not match its manifest")

    api = f"repos/{repository}"

    def current():
        return gh("api", f"{api}/git/ref/heads/{branch}", "--jq", ".object.sha") == commit

    if not current():
        return
    try:
        release = gh("api", "--include", f"{api}/releases/tags/{TAG}", "--jq", ".id").splitlines()[-1]
    except subprocess.CalledProcessError as error:
        if not re.search(r"(?m)^HTTP/\S+\s+404\b", error.output):
            raise
        gh("release", "create", TAG, "--repo", repository, "--target", commit, "--prerelease",
           "--latest=false", "--title", "Android server", "--notes", "")
        release = gh("api", f"{api}/releases/tags/{TAG}", "--jq", ".id")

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

    previous = {}
    if POINTER in listed:
        previous = json.loads(gh("api", "-H", "Accept: application/octet-stream", f"{api}/releases/assets/{listed[POINTER]['id']}"))
    version = previous.get("version", "0.0.0")
    if not re.fullmatch(r"0\.0\.[0-9]+", version):
        raise ValueError("Invalid server version")
    if previous.get("commit") != commit:
        version = f"0.0.{int(version[4:]) + 1}"
    candidate = directory / NEXT
    candidate.write_text(json.dumps({"commit": commit, "sha256": remote_digest[7:], "version": version}) + "\n", encoding="utf-8")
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


if __name__ == "__main__":
    publish(Path(sys.argv[1]), os.environ["GITHUB_REPOSITORY"], os.environ["DEFAULT_BRANCH"], os.environ["GITHUB_SHA"])
