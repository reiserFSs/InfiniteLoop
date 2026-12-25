"""What the published server-only build is made from, and whether the latest build has to be published again.

The rolling server build (release android-server-latest, see publish-server.py) is what every installed app updates its
server from: when the published commit changes, the app offers a server update. So a push that changes nothing the server
is built from must not publish a new build. The workflow's path filter skips most such pushes; this is the second check,
for pushes inside those paths that still change nothing that goes into the server (the workflow and publisher files, or
another commit with the same server sources).

The source fingerprint is the SHA-256 of the git tree entries (mode, object id, path) of every file the server is built
and packed from. It is stored in android-server.json as "source". The build is skipped when the published
android-server.json has the same fingerprint.

    python3 server_source.py fingerprint
    python3 server_source.py plan --repository OWNER/NAME [--force]
"""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path

TAG = "android-server-latest"
POINTER = "android-server.json"
ROOT = Path(__file__).resolve().parents[1]

# Everything the server archive is built and packed from (AscNet.csproj and the projects it references, the content it
# copies from Resources, the Android helpers pack-server.ps1 adds, and the packers themselves).
INPUTS = (
    "AscNet", "AscNet.Common", "AscNet.GameServer", "AscNet.SDKServer", "AscNet.Logging", "AscNet.Table", "AscNet.P2P", "Resources",
    "Android/relay.py", "Android/outbound_proxy.py", "Android/ci/build-p2p.sh", "Android/pack-server.ps1", "Android/server_parts.py",
    "global.json", "NuGet.Config", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
)
SOURCE = re.compile(r"[0-9a-f]{64}")


def counts(path):
    """Whether a tracked file goes into the server: notes for people in the project folders do not (Resources is copied
    whole, so its files all count)."""
    return path.startswith("Resources/") or not path.lower().endswith(".md")


def tree_lines(root=ROOT, revision="HEAD"):
    output = subprocess.check_output(["git", "-C", str(root), "ls-tree", "-r", "--full-tree", revision, "--", *INPUTS],
                                     text=True)
    lines = []
    for line in output.splitlines():
        meta, _, path = line.partition("\t")
        if path and counts(path):
            lines.append(f"{meta}\t{path}")
    if not any(line.endswith("\tAscNet/AscNet.csproj") for line in lines):
        raise ValueError("The server project is not in this tree")
    return lines


def fingerprint(lines):
    digest = hashlib.sha256()
    for line in sorted(lines):
        digest.update(line.encode() + b"\n")
    return digest.hexdigest()


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True).strip()


def published_source(repository):
    """The "source" of the published android-server.json: None when nothing is published or it has none."""
    try:
        listed = gh("api", f"repos/{repository}/releases/tags/{TAG}", "--jq",
                    f'.assets[] | select(.name == "{POINTER}") | .id')
    except subprocess.CalledProcessError:
        return None
    if not listed.isdigit():
        return None
    pointer = json.loads(gh("api", "-H", "Accept: application/octet-stream", f"repos/{repository}/releases/assets/{listed}"))
    source = pointer.get("source")
    return source if isinstance(source, str) and SOURCE.fullmatch(source) else None


def plan(source, published, force):
    """(build, reason)."""
    if force:
        return True, "forced"
    if published is None:
        return True, "the published build records no source"
    if published == source:
        return False, "the published build has the same server sources"
    return True, "the server sources changed"


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    one = commands.add_parser("fingerprint")
    two = commands.add_parser("plan")
    two.add_argument("--repository", required=True)
    two.add_argument("--force", action="store_true")
    args = parser.parse_args(argv)
    source = fingerprint(tree_lines())
    if args.command == "fingerprint":
        print(source)
        return
    build, reason = plan(source, published_source(args.repository), args.force)
    print(f"server source {source}: {'build and publish' if build else 'nothing to publish'} ({reason})")
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        with open(output, "a", encoding="utf-8") as stream:
            stream.write(f"build={'true' if build else 'false'}\nsource={source}\n")


if __name__ == "__main__":
    main(sys.argv[1:])
