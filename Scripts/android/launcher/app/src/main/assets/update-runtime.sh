set -Eeuo pipefail
# Run by the launcher inside Termux: update-runtime <owner/repo> <android-v tag>
# Downloads the release's Infinite-Loop-Android.zip, checks it against the release's SHA256SUMS, unpacks it and
# runs the same `setup.sh install` that a manual update runs. setup.sh needs the files next to it
# (runtime/, Mods/, pgr_*.py), which is why the whole archive is fetched rather than single files.
die() { printf '%s\n' "$*" >&2; exit 1; }

repo=${1:-} tag=${2:-} operation=${3:-}
[[ $repo =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ && $repo != *..* && $repo != ./* && $repo != */. ]] || die 'Invalid update repository.'
[[ $tag =~ ^android-v[0-9]{1,6}(\.[0-9]{1,6}){0,3}$ ]] || die 'Invalid update release.'
[[ -z $operation || $operation =~ ^[0-9a-f-]{36}$ ]] || die 'Invalid update operation.'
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
receipt=$operations/last-install
previous=$(readlink "$current" 2>/dev/null || true)
exec 5>"$cache/infinite-loop-update-serial.lock"
if ! flock -n 5; then
    flock -w 2400 5 || die 'Another runtime update is still active.'
    installed=$(readlink "$current" 2>/dev/null || true)
    if [[ -n $installed && $installed != "$previous" && -s $current/server/.runtime-verified && -r $receipt ]] \
        && [[ $(<"$receipt") == "$repo $tag $installed" ]]; then
        exit 0
    fi
fi
exec 8>"$cache/infinite-loop-runtime.lock"
flock -w 10 8 || die 'Another runtime operation is active.'
owns_progress=1
find "$operations" -maxdepth 1 -type f -mtime +7 -delete 2>/dev/null || true
work=$(mktemp -d "$cache/infinite-loop-update.XXXXXXXX")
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
base=https://github.com/$repo/releases/download/$tag
fetch() {
    timeout -k 5 900 curl --proto '=https' --proto-redir '=https' --max-redirs 5 \
        --connect-timeout 15 --speed-limit 1024 --speed-time 45 --max-time 900 \
        --retry 3 --retry-all-errors --retry-max-time 900 -fsSL -o "$2" "$base/$1"
}

note 'Checking release'
fetch SHA256SUMS "$work/SHA256SUMS"
# pack.ps1 writes SHA256SUMS on Windows with CRLF line ends: drop the CR or no file name would match.
expected=$(tr -d '\r' < "$work/SHA256SUMS" | awk -v name="$archive" '$2 == name && $1 ~ /^[0-9a-fA-F]{64}$/ { print tolower($1); exit }')
[[ -n $expected ]] || die "Release has no checksum for $archive."
total=$(curl --proto '=https' --proto-redir '=https' --max-redirs 5 --connect-timeout 15 --max-time 30 -fsSLI "$base/$archive" 2>/dev/null | tr -d '\r' | awk 'tolower($1) == "content-length:" { n = $2 } END { print n + 0 }') || total=0
note 'Downloading 0%'
fetch "$archive" "$work/$archive" 5>&- 8>&- &
download=$!
while kill -0 "$download" 2>/dev/null; do
    size=$(stat -c %s "$work/$archive" 2>/dev/null || echo 0)
    if (( total > 0 )); then note "Downloading $(( size * 100 / total ))%"; else note "Downloading $(( size / 1048576 )) MB"; fi
    sleep 1
done
wait "$download"
note 'Verifying'
actual=$(sha256 "$work/$archive")
[[ $actual == "$expected" ]] || die 'Checksum mismatch; the update was not installed.'

note 'Unpacking'
mkdir "$work/package"
unzip -q "$work/$archive" -d "$work/package"
[[ -f $work/package/setup.sh && -f $work/package/server-arm64.tar.gz ]] || die 'Release archive is incomplete.'
note 'Installing'
timeout -k 15 1050 bash "$work/package/setup.sh" install "$work/package/server-arm64.tar.gz" "${tag#android-v}" 5>&-
installed=$(readlink "$current" 2>/dev/null || true)
if [[ -n $installed ]]; then
    (umask 077; printf '%s %s %s\n' "$repo" "$tag" "$installed" > "$receipt.tmp" && mv -Tf -- "$receipt.tmp" "$receipt") || true
fi
