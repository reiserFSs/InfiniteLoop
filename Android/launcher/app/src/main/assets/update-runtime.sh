set -Eeuo pipefail
die() { printf '%s\n' "$*" >&2; exit 1; }

repo=${1:-} tag=${2:-} operation=${3:-}
[[ $repo =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ && $repo != *..* && $repo != ./* && $repo != */. ]] || die 'Invalid update repository.'
[[ $tag =~ ^android-v[0-9]{1,6}(\.[0-9]{1,6}){0,3}$ ]] || die 'Invalid update release.'
[[ -z $operation || $operation =~ ^[0-9a-f-]{36}$ ]] || die 'Invalid update operation.'
revision=${4:-} digest=${5:-}
if (( $# > 3 )); then
    [[ $# == 5 && $revision =~ ^[0-9a-f]{40}$ && $digest =~ ^[0-9a-f]{64}$ ]] || die 'Invalid server build.'
fi
command -v curl >/dev/null || die 'curl is required.'
command -v flock >/dev/null || pkg install -y util-linux
command -v timeout >/dev/null || pkg install -y coreutils
cache=${HOME:?}/.cache
operations=$cache/infinite-loop-updates
mkdir -p "$operations"
progress=/sdcard/Download/InfiniteLoop/update-progress.txt
owns_progress=0
work=
journal() {
    [[ -n $operation ]] || return 0
    (umask 077; printf '%s %s %s\n' "$1" "$(date +%s)" "${2:--}" > "$operations/$operation.tmp")
    mv -Tf -- "$operations/$operation.tmp" "$operations/$operation"
}
cleanup() {
    local code=$?
    journal finished "$code" || true
    [[ -z $work ]] || rm -rf -- "$work"
    if (( owns_progress )); then rm -f -- "$progress" 2>/dev/null || true; fi
    exit "$code"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP
journal running
current=$HOME/.local/share/infinite-loop/current
target="$repo $tag${revision:+ $revision $digest}"
receipt=$operations/last-install
previous=$(readlink "$current" 2>/dev/null || true)
exec 5>"$cache/infinite-loop-update-serial.lock"
if ! flock -n 5; then
    flock -w 2400 5 || die 'Another runtime update is still active.'
    installed=$(readlink "$current" 2>/dev/null || true)
    if [[ -n $installed && $installed != "$previous" && -s $current/server/.runtime-verified && -r $receipt ]] \
        && [[ $(<"$receipt") == "$target $installed" ]]; then
        exit 0
    fi
fi
exec 8>"$cache/infinite-loop-runtime.lock"
flock -w 10 8 || die 'Another runtime operation is active.'
owns_progress=1
find "$operations" -maxdepth 1 -type f -mtime +7 -delete 2>/dev/null || true
for abandoned in "$cache"/infinite-loop-{update,runtime-cache}.????????; do
    if [[ -d $abandoned && ! -L $abandoned && ${abandoned##*.} =~ ^[a-zA-Z0-9]{8}$ ]]; then
        rm -rf -- "$abandoned"
    fi
done
work=$(mktemp -d "$cache/infinite-loop-update.XXXXXXXX")
# The update downloads about 0.5 GB, unpacks it and stages a second copy of the server beside the working one. Running out of
# space half-way ends in an unreadable tar or dpkg error: check first, before any download, and say how much is missing.
min_free_mb=${INFINITE_LOOP_MIN_FREE_MB:-1536}
free_mb=$(df -Pk "$cache" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print int($4 / 1024) }')
if [[ $free_mb =~ ^[0-9]+$ ]] && (( free_mb < min_free_mb )); then
    die "No space left on device: ${free_mb} MB free, ${min_free_mb} MB needed for the update."
fi
note() {
    journal running
    { mkdir -p "${progress%/*}" && printf '%s\n' "$1" > "$progress"; } 2>/dev/null || true
}
# A half-upgraded Termux can leave curl unable to start ("CANNOT LINK EXECUTABLE ... libcurl.so"): upgrade its packages once.
if ! curl --version >/dev/null 2>&1; then
    note 'Repairing Termux packages'
    # Not `pkg`: it checks mirrors with curl and refuses to run while curl is broken. apt does not need curl.
    export DEBIAN_FRONTEND=noninteractive
    { apt-get update && apt-get -y -o Dpkg::Options::=--force-confold -o Dpkg::Options::=--force-confdef full-upgrade; } || true
    curl --version >/dev/null 2>&1 || die 'curl does not work. Open Termux and run: apt update && apt full-upgrade -y'
fi

command -v unzip >/dev/null || pkg install -y unzip
# Some Termux installs lack sha256sum (it ships in coreutils): install it, and fall back to openssl or python3.
command -v sha256sum >/dev/null || pkg install -y coreutils >/dev/null 2>&1 || true
sha256() {
    if command -v sha256sum >/dev/null; then sha256sum "$1" | awk '{ print tolower($1) }'
    elif command -v openssl >/dev/null; then openssl dgst -sha256 "$1" | awk '{ print tolower($NF) }'
    elif command -v python3 >/dev/null; then python3 -c 'import hashlib, sys; print(hashlib.sha256(open(sys.argv[1], "rb").read()).hexdigest())' "$1"
    else die 'No tool to check the download was found (sha256sum, openssl or python3). In Termux run: pkg install coreutils'
    fi
}

archive=Infinite-Loop-Android.zip
server_archive=Infinite-Loop-Server.zip
runtime_archive=Infinite-Loop-Runtime.zip
runtime_id_file=Infinite-Loop-Runtime.id
runtime_cache=$cache/infinite-loop-runtime-cache
base=https://github.com/$repo/releases/download/$tag
rolling=server-$revision.tar.gz
asset_url() {
    if [[ -n $revision && $1 == "$rolling" ]]; then
        printf 'https://github.com/%s/releases/download/android-server-latest/%s' "$repo" "$1"
    else
        printf '%s/%s' "$base" "$1"
    fi
}
fetch() {
    timeout -k 5 900 curl --proto '=https' --proto-redir '=https' --max-redirs 5 \
        --connect-timeout 15 --speed-limit 1024 --speed-time 45 --max-time 900 \
        --retry 3 --retry-all-errors --retry-max-time 900 -C - -fsSL -o "$2" "$(asset_url "$1")"
}
listed() { tr -d '\r' < "$work/SHA256SUMS" | awk -v name="$1" '$2 == name && $1 ~ /^[0-9a-fA-F]{64}$/ { print tolower($1); exit }'; }
size_of() { curl --proto '=https' --proto-redir '=https' --max-redirs 5 --connect-timeout 15 --max-time 30 -fsSLI "$(asset_url "$1")" 2>/dev/null | tr -d '\r' | awk 'tolower($1) == "content-length:" { n = $2 } END { print n + 0 }'; }
link_or_copy() { cp -al -- "$1" "$2" 2>/dev/null || cp -a -- "$1" "$2"; }
runtime_digest() {
    python3 - "$1" <<'PY'
import hashlib
import os
import sys

root = sys.argv[1]
digest = hashlib.sha256()
for current, dirs, files in os.walk(root, followlinks=False):
    dirs.sort()
    files.sort()
    for name in dirs:
        if os.path.islink(os.path.join(current, name)):
            raise SystemExit(1)
    for name in files:
        path = os.path.join(current, name)
        if os.path.islink(path) or not os.path.isfile(path):
            raise SystemExit(1)
        relative = os.path.relpath(path, root).replace(os.sep, "/").encode("utf-8")
        digest.update(len(relative).to_bytes(8, "big"))
        digest.update(relative)
        with open(path, "rb") as source:
            digest.update(hashlib.file_digest(source, "sha256").digest())
print(digest.hexdigest())
PY
}

note 'Checking release'
fetch SHA256SUMS "$work/SHA256SUMS"
files=("$archive") split=0 reuse=0 runtime_id=
if [[ -n $(listed "$server_archive") && -n $(listed "$runtime_archive") && -n $(listed "$runtime_id_file") ]]; then
    split=1
    fetch "$runtime_id_file" "$work/$runtime_id_file"
    [[ $(sha256 "$work/$runtime_id_file") == "$(listed "$runtime_id_file")" ]] || die 'Checksum mismatch; the update was not installed.'
    runtime_id=$(tr -d '\r\n ' < "$work/$runtime_id_file")
    [[ $runtime_id =~ ^[0-9a-f]{64}$ ]] || die 'Release runtime id is invalid.'
    files=("$server_archive")
    if [[ -f $runtime_cache/complete && $(cat "$runtime_cache/id" 2>/dev/null) == "$runtime_id" \
        && -s $runtime_cache/runtime/debs/Packages && -s $runtime_cache/runtime/requirements.lock && -d $runtime_cache/runtime/wheels \
        && -s $runtime_cache/digest ]] && cached_digest=$(runtime_digest "$runtime_cache/runtime" 2>/dev/null) \
        && [[ $cached_digest == "$(<"$runtime_cache/digest")" ]]; then
        reuse=1
    else
        files+=("$runtime_archive")
    fi
fi
archives=("${files[@]}")
if [[ -n $revision ]]; then files+=("$rolling"); fi
cached_base=$cache/infinite-loop-server-base.zip
downloads=()
total=0
for name in "${files[@]}"; do
    if [[ $name != "$rolling" ]]; then
        expected=$(listed "$name")
        [[ -n $expected ]] || die "Release has no checksum for $name."
        if [[ -n $revision && $name == "$server_archive" && -f $cached_base && $(sha256 "$cached_base") == "$expected" ]] && ln -- "$cached_base" "$work/$name"; then
            continue
        fi
    fi
    downloads+=("$name")
    part=$(size_of "$name") || part=0
    total=$(( total + part ))
done
note 'Downloading 0%'
received=0
for name in "${downloads[@]}"; do
    fetch "$name" "$work/$name" 5>&- 8>&- &
    download=$!
    while kill -0 "$download" 2>/dev/null; do
        size=$(( received + $(stat -c %s "$work/$name" 2>/dev/null || echo 0) ))
        if (( total > 0 )); then note "Downloading $(( size * 100 / total ))%"; else note "Downloading $(( size / 1048576 )) MB"; fi
        sleep 1
    done
    wait "$download"
    received=$(( received + $(stat -c %s "$work/$name") ))
done
note 'Verifying'
for name in "${files[@]}"; do
    if [[ $name == "$rolling" ]]; then expected=$digest; else expected=$(listed "$name"); fi
    [[ $(sha256 "$work/$name") == "$expected" ]] || die 'Checksum mismatch; the update was not installed.'
done

note 'Unpacking'
mkdir "$work/package"
for name in "${archives[@]}"; do
    if [[ -n $revision && $name != "$runtime_archive" ]]; then
        unzip -q "$work/$name" -d "$work/package" -x server-arm64.tar.gz
    else
        unzip -q "$work/$name" -d "$work/package"
    fi
done
if [[ -n $revision ]]; then
    embedded=$(tar -xzOf "$work/$rolling" ./server-revision 2>/dev/null || tar -xzOf "$work/$rolling" server-revision) || die 'Server revision is missing.'
    [[ $embedded == "$revision" ]] || die 'Server revision mismatch.'
    mv -- "$work/$rolling" "$work/package/server-arm64.tar.gz"
    if (( split )) && [[ ! "$work/$server_archive" -ef $cached_base ]]; then
        mv -Tf -- "$work/$server_archive" "$cached_base"
    fi
fi
if (( split && reuse )); then
    mkdir -p "$work/package/runtime"
    link_or_copy "$runtime_cache/runtime/." "$work/package/runtime/"
elif (( split )); then
    [[ -s $work/package/runtime/debs/Packages && -s $work/package/runtime/requirements.lock && -d $work/package/runtime/wheels ]] \
        || die 'Release archive is incomplete.'
    keep=$(mktemp -d "$cache/infinite-loop-runtime-cache.XXXXXXXX")
    mkdir "$keep/runtime"
    for part in debs wheels requirements.lock; do link_or_copy "$work/package/runtime/$part" "$keep/runtime/"; done
    if cached_digest=$(runtime_digest "$keep/runtime" 2>/dev/null); then
        printf '%s\n' "$runtime_id" > "$keep/id"
        printf '%s\n' "$cached_digest" > "$keep/digest"
        : > "$keep/complete"
        rm -rf -- "$runtime_cache"
        mv -T -- "$keep" "$runtime_cache" || rm -rf -- "$keep"
    else
        rm -rf -- "$keep"
    fi
fi
[[ -f $work/package/setup.sh && -f $work/package/server-arm64.tar.gz ]] || die 'Release archive is incomplete.'
note 'Installing'
timeout -k 15 1050 bash "$work/package/setup.sh" install "$work/package/server-arm64.tar.gz" "${tag#android-v}" 5>&-
installed=$(readlink "$current" 2>/dev/null || true)
if [[ -n $installed ]]; then
    (umask 077; printf '%s %s\n' "$target" "$installed" > "$receipt.tmp" && mv -Tf -- "$receipt.tmp" "$receipt") || true
fi
