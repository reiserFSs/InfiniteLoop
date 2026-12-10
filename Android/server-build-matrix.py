import json
import os
import re
import subprocess
from pathlib import Path


def batches(event, head):
    commits = [commit["id"] for commit in event.get("commits", [])]
    before = event.get("before")
    if not all(re.fullmatch(r"[0-9a-f]{40}", value) for value in [head, *commits, *([before] if before else [])]):
        raise ValueError("Invalid push commit")
    size = event.get("size", 0)
    if before and before != "0" * 40 and (not commits or size > len(commits) or len(commits) >= 2048):
        commits = subprocess.check_output(["git", "rev-list", "--reverse", f"{before}..{head}"], text=True).splitlines()
    elif before == "0" * 40 and size > len(commits):
        commits = subprocess.check_output(["git", "rev-list", "--reverse", f"--max-count={size}", head], text=True).splitlines()
    earlier = list(dict.fromkeys(value for value in commits if value != head))
    width = max(1, (len(earlier) + 254) // 255)
    return [earlier[index:index + width] for index in range(0, len(earlier), width)] + [[head]]


if __name__ == "__main__":
    groups = batches(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text()), os.environ["GITHUB_SHA"])
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print("matrix=" + json.dumps({"include": [{"commits": group} for group in groups]}), file=output)
