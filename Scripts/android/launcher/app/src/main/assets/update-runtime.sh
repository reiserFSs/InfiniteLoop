set -Eeuo pipefail
# Run by the launcher inside Termux: update-runtime <owner/repo> <android-v tag>
# Downloads the release's Infinite-Loop-Android.zip, checks it against the release's SHA256SUMS, unpacks it and
# runs the same `setup.sh install` that a manual update runs. setup.sh needs the files next to it
# (runtime/, Mods/, pgr_*.py), which is why the whole archive is fetched rather than single files.
die() { printf '%s\n' "$*" >&2; exit 1; }

repo=${1:-} tag=${2:-}
[[ $repo =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ && $repo != *..* && $repo != ./* && $repo != */. ]] || die 'Invalid update repository.'
[[ $tag =~ ^android-v[0-9]{1,6}(\.[0-9]{1,6}){0,3}$ ]] || die 'Invalid update release.'
command -v curl >/dev/null || die 'curl is required.'
command -v unzip >/dev/null || pkg install -y unzip
command -v sha256sum >/dev/null || die 'sha256sum is required.'

archive=Infinite-Loop-Android.zip
base=https://github.com/$repo/releases/download/$tag
work=${HOME:?}/.cache/infinite-loop-update
rm -rf -- "$work"
mkdir -p "$work"
# The launcher reads this file to show the update's progress; it is removed when the update ends.
progress=/sdcard/Download/InfiniteLoop/update-progress.txt
note() { { mkdir -p "${progress%/*}" && printf '%s\n' "$1" > "$progress"; } 2>/dev/null || true; }
trap 'rm -rf -- "$work"; rm -f -- "$progress" 2>/dev/null || true' EXIT

fetch() {
    curl --proto '=https' --proto-redir '=https' --max-redirs 5 --retry 3 --retry-all-errors -fsSL -o "$2" "$base/$1"
}

note 'Checking release'
fetch SHA256SUMS "$work/SHA256SUMS"
# pack.ps1 writes SHA256SUMS on Windows with CRLF line ends: drop the CR or no file name would match.
expected=$(tr -d '\r' < "$work/SHA256SUMS" | awk -v name="$archive" '$2 == name && $1 ~ /^[0-9a-fA-F]{64}$/ { print tolower($1); exit }')
[[ -n $expected ]] || die "Release has no checksum for $archive."
total=$(curl --proto '=https' --proto-redir '=https' --max-redirs 5 -fsSLI "$base/$archive" 2>/dev/null | tr -d '\r' | awk 'tolower($1) == "content-length:" { n = $2 } END { print n + 0 }') || total=0
note 'Downloading 0%'
fetch "$archive" "$work/$archive" &
download=$!
while kill -0 "$download" 2>/dev/null; do
    size=$(stat -c %s "$work/$archive" 2>/dev/null || echo 0)
    if (( total > 0 )); then note "Downloading $(( size * 100 / total ))%"; else note "Downloading $(( size / 1048576 )) MB"; fi
    sleep 1
done
wait "$download"
note 'Verifying'
actual=$(sha256sum "$work/$archive" | awk '{ print tolower($1) }')
[[ $actual == "$expected" ]] || die 'Checksum mismatch; the update was not installed.'

note 'Unpacking'
mkdir "$work/package"
unzip -q "$work/$archive" -d "$work/package"
[[ -f $work/package/setup.sh && -f $work/package/server-arm64.tar.gz ]] || die 'Release archive is incomplete.'
note 'Installing'
bash "$work/package/setup.sh" install "$work/package/server-arm64.tar.gz"
