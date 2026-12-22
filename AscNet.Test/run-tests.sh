#!/usr/bin/env bash
# Runs AscNet.Test switches side by side, each in its own process with its own database and DB tool folder, and
# fails if any of them fails. Every switch gets a working folder of links to the built harness with a real Configs
# folder whose config.json names that switch's database, so nothing shared is written to.
#
#   AscNet.Test/run-tests.sh [--jobs N] [--db-prefix NAME] [--keep-db] -- --dbtool-only --p2p-only ...
#
# Defaults: AscNet.Test/bin/Debug/net8.0 (override with ASCNET_TEST_BIN), jobs = processor count, database names
# <prefix>_<n> with prefix ascnet_manual_full_ci (guild tests need names starting with ascnet_manual_full).
# Each switch's databases are dropped afterwards unless --keep-db is given (needs mongosh or docker exec mongo).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
bin=${ASCNET_TEST_BIN:-$here/bin/Debug/net8.0}
jobs=$(nproc 2>/dev/null || echo 2)
prefix=ascnet_manual_full_ci
keep_db=0
while [ $# -gt 0 ]; do
  case "$1" in
    --jobs) jobs=$2; shift 2 ;;
    --db-prefix) prefix=$2; shift 2 ;;
    --keep-db) keep_db=1; shift ;;
    --) shift; break ;;
    *) break ;;
  esac
done
[ $# -gt 0 ] || { echo "usage: $0 [--jobs N] [--db-prefix NAME] [--keep-db] -- <switch>..." >&2; exit 2; }
[ -f "$bin/AscNet.Test.dll" ] || { echo "AscNet.Test.dll not found in $bin (build AscNet.Test first)" >&2; exit 2; }
case "$prefix" in ascnet_manual_full*) ;; *) echo "--db-prefix must start with ascnet_manual_full" >&2; exit 2 ;; esac

work=$(mktemp -d "${TMPDIR:-/tmp}/ascnet-test-run.XXXXXX")
trap '[ -n "$work" ] && rm -rf -- "$work"' EXIT

# One working folder per switch: links to everything in the harness folder, but Configs is a real folder whose
# entries are links except config.json, which is this switch's own.
i=0
for sw in "$@"; do
  i=$((i + 1))
  dir=$work/$i
  mkdir -p "$dir/Configs" "$dir/dbtool"
  for entry in "$bin"/* "$bin"/.[!.]*; do
    [ -e "$entry" ] || continue
    name=$(basename "$entry")
    [ "$name" = Configs ] || ln -s "$entry" "$dir/$name"
  done
  for entry in "$bin"/Configs/*; do
    [ -e "$entry" ] || continue
    name=$(basename "$entry")
    [ "$name" = config.json ] || ln -s "$entry" "$dir/Configs/$name"
  done
  if [ -f "$bin/Configs/config.json" ]; then
    python3 - "$bin/Configs/config.json" "$dir/Configs/config.json" "${prefix}_$i" <<'PY'
import json, sys
src, dst, name = sys.argv[1:4]
with open(src, encoding="utf-8-sig") as f:
    text = f.read().strip()
config = json.loads(text) if text else {}
config.setdefault("Database", {})["Name"] = name
with open(dst, "w", encoding="utf-8") as f:
    json.dump(config, f)
PY
  else
    printf '{"Database":{"Name":"%s"}}\n' "${prefix}_$i" > "$dir/Configs/config.json"
  fi
  printf '%s\t%s\n' "$i" "$sw" >> "$work/switches"
done

run_one() {
  local i=$1 sw=$2 dir=$work/$1 start rc
  start=$(date +%s)
  set +e
  (cd "$dir" && ASCNET_DB_TOOL_DIR="$dir/dbtool" dotnet AscNet.Test.dll "$sw") > "$work/$i.log" 2>&1
  rc=$?
  set -e
  printf '%s\t%s\t%s\t%s\n' "$i" "$sw" "$rc" "$(( $(date +%s) - start ))" > "$work/$i.result"
}
export -f run_one
export work

started=$(date +%s)
awk -F '\t' '{ printf "%s%c%s%c", $1, 0, $2, 0 }' "$work/switches" | xargs -0 -n 2 -P "$jobs" bash -c 'run_one "$1" "$2"' _ || true

failed=0
while IFS=$'\t' read -r i sw; do
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::group::AscNet.Test $sw"; else echo "=== $sw"; fi
  cat "$work/$i.log" 2>/dev/null || true
  [ -n "${GITHUB_ACTIONS:-}" ] && echo "::endgroup::"
  if [ -f "$work/$i.result" ]; then
    IFS=$'\t' read -r _ _ rc secs < "$work/$i.result"
  else
    rc=missing; secs=?
  fi
  printf '%-44s rc=%s %ss\n' "$sw" "$rc" "$secs" >> "$work/summary"
  [ "$rc" = 0 ] || failed=$((failed + 1))
done < "$work/switches"

if [ "$keep_db" = 0 ]; then
  drop="db.getMongo().getDBNames().filter(n => n.startsWith('${prefix}_')).forEach(n => db.getSiblingDB(n).dropDatabase())"
  if command -v mongosh >/dev/null 2>&1; then
    mongosh --quiet --eval "$drop" >/dev/null 2>&1 || true
  elif command -v docker >/dev/null 2>&1 && docker ps --format '{{.Names}}' 2>/dev/null | grep -qx mongo; then
    docker exec mongo mongosh --quiet --eval "$drop" >/dev/null 2>&1 || true
  fi
fi

echo "--- AscNet.Test: $# switches, $jobs at a time, $(( $(date +%s) - started ))s"
cat "$work/summary"
if [ "$failed" -gt 0 ]; then
  echo "$failed switch(es) failed" >&2
  exit 1
fi
