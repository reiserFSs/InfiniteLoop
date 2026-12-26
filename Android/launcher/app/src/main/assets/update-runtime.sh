set -Eeuo pipefail
# --- diagnostics ---
# Timestamped lines on every step of the update, for the exported logs: written only to update-runtime.log in Termux's cache
# (copied beside update-progress.txt when the update ends), never to the output or the progress file the launcher reads.
# Nothing here may fail the update. The log moves to update-runtime.log.1, the one older copy kept, once over 2 MiB.
update_log=${HOME:+$HOME/.cache/infinite-loop-logs/update-runtime.log}
trace_s=0 trace_us=0 elapsed_ms=0
trace_clock() {
    if [[ ${EPOCHREALTIME:-} =~ ^([0-9]+)[^0-9]([0-9]{1,6}) ]]; then
        trace_s=${BASH_REMATCH[1]}
        local fraction=${BASH_REMATCH[2]}000000
        trace_us=$(( trace_s * 1000000 + 10#${fraction:0:6} ))
    else
        printf -v trace_s '%(%s)T' -1
        trace_us=$(( trace_s * 1000000 ))
    fi
}
trace_clock
update_began=$trace_us
# trace TOPIC MESSAGE...: "2026-01-31T12:34:56.789+0900 [update/TOPIC] MESSAGE" in update-runtime.log.
trace() {
    [[ -n ${update_log:-} ]] || return 0
    local topic=$1 stamp zone message
    shift
    message=$*
    message=${message//$'\r'/}
    message=${message//$'\n'/ | }
    trace_clock
    printf -v stamp '%(%Y-%m-%dT%H:%M:%S)T' "$trace_s"
    printf -v zone '%(%z)T' "$trace_s"
    printf '%s.%03d%s [update/%s] %s\n' "$stamp" $(( trace_us / 1000 % 1000 )) "$zone" "$topic" "$message" \
        >> "$update_log" 2>/dev/null || true
    return 0
}
elapsed_since() { trace_clock; elapsed_ms=$(( (trace_us - $1) / 1000 )); }
if [[ -n $update_log ]]; then
    if mkdir -p -- "${update_log%/*}" 2>/dev/null; then
        update_log_size=$(stat -c %s -- "$update_log" 2>/dev/null) || update_log_size=0
        if [[ $update_log_size =~ ^[0-9]+$ ]] && (( update_log_size > 2097152 )); then
            mv -f -- "$update_log" "$update_log.1" 2>/dev/null || true
        fi
    else
        update_log=
    fi
fi
# What a failed command was, where, and how long into the update: in the log only (the launcher shows die's message).
trace_error() {
    local frames= index
    # A download that failed was logged by transfer_end; its function's return is not a second failure.
    [[ $3 != 'return "$code"' ]] || return 0
    for (( index = 1; index < ${#FUNCNAME[@]}; index++ )); do frames+=" < ${FUNCNAME[index]}:${BASH_LINENO[index - 1]}"; done
    elapsed_since "$update_began"
    trace fail "exit $1 at line $2 after ${elapsed_ms} ms (process $BASHPID): ${3:0:300}${frames:+ (in$frames)}"
    return 0
}
trap 'trace_error "$?" "$LINENO" "$BASH_COMMAND"' ERR
# Free space where the update writes, before and after.
space_note() {
    local report
    report=$(df -Pk "${cache:-$HOME}" /sdcard/Download 2>/dev/null | awk 'NR > 1 { printf " %s: %d MB free of %d MB;", $6, $4 / 1024, $2 / 1024 }') || true
    trace space "$1:${report:- df failed}"
    return 0
}
# --- diagnostics end ---
# Why the update stopped, in one line: cleanup writes it into the journal beside "finished", so the launcher's status
# probe shows the real cause even when it reads the journal before Termux returns the update's output.
die_reason=
die() {
    elapsed_since "${update_began:-0}"
    trace fail "stopped: $* (line ${BASH_LINENO[0]}, ${elapsed_ms} ms into the update)"
    die_reason=${*//[$'\r\n']/ }
    die_reason=${die_reason:0:300}
    printf '%s\n' "$*" >&2; exit 1;
}

repo=${1:-} tag=${2:-} operation=${3:-}
[[ $repo =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ && $repo != *..* && $repo != ./* && $repo != */. ]] || die 'Invalid update repository.'
[[ $tag =~ ^android-v([A-Za-z]{1,16})?[0-9]{1,6}(\.[0-9]{1,6}){0,3}(-[0-9]{1,6}|-[A-Za-z]{1,16}([.-]?[0-9]{1,6})?)?$ ]] || die 'Invalid update release.'
[[ -z $operation || $operation =~ ^[0-9a-f-]{36}$ ]] || die 'Invalid update operation.'
revision=${4:-} digest=${5:-}
trace start "update-runtime.sh: repository $repo, release $tag, operation ${operation:-none}, server build ${revision:-none}${digest:+ (sha256 $digest)};" \
    "pid $$, bash $BASH_VERSION, euid $EUID, Termux ${TERMUX_VERSION:-unknown} (${TERMUX_APP__PACKAGE_NAME:-${TERMUX_APP_PACKAGE:-?}})"
if (( $# > 3 )); then
    [[ $# == 5 && $revision =~ ^[0-9a-f]{40}$ && $digest =~ ^[0-9a-f]{64}$ ]] || die 'Invalid server build.'
fi
# The server runs only on 64-bit ARM. The phone's own list of ABIs can name arm64-v8a where only a translation layer
# runs it, so what counts is the machine this Termux runs on, known here before anything is downloaded.
machine=$(uname -m)
android=
if command -v getprop >/dev/null 2>&1; then
    android="Android $(getprop ro.build.version.release 2>/dev/null) (SDK $(getprop ro.build.version.sdk 2>/dev/null)), $(getprop ro.product.manufacturer 2>/dev/null) $(getprop ro.product.model 2>/dev/null); " || android=
fi
trace env "${android}machine $machine; PATH=$PATH; proxy $( [[ -n ${https_proxy:-}${HTTPS_PROXY:-}${all_proxy:-}${ALL_PROXY:-} ]] && echo set || echo none)"
[[ $machine == aarch64 ]] || die "Install requires an ARM64 device. This Termux runs on $machine."
command -v curl >/dev/null || die 'curl is required.'
command -v flock >/dev/null || pkg install -y util-linux
command -v timeout >/dev/null || pkg install -y coreutils
cache=${HOME:?}/.cache
operations=$cache/infinite-loop-updates
# Downloads in progress, named by the SHA-256 the release lists for them: a try cut off (a slow or broken connection, each
# file having 15 minutes; Termux closed; the phone restarted) leaves the bytes it got, and the next try of the same file
# goes on from there instead of from nothing. A file that arrived whole is checked and used as it is.
downloads=$cache/infinite-loop-downloads
partials=()
# After an update: a finished one keeps nothing; one that stopped part-way keeps only the files it was downloading (older
# releases' files go). One that ended before it began downloading leaves the folder as it was.
forget_downloads() {
    local entry path keep
    [[ -d $downloads ]] || return 0
    if (( $1 == 0 )); then rm -rf -- "$downloads"; return 0; fi
    (( ${#partials[@]} )) || return 0
    for entry in "$downloads"/*; do
        [[ -e $entry || -L $entry ]] || continue
        keep=0
        for path in "${partials[@]}"; do [[ $entry != "$path" ]] || keep=1; done
        (( keep )) || rm -rf -- "$entry"
    done
    return 0
}
mkdir -p "$operations"
progress=/sdcard/Download/InfiniteLoop/update-progress.txt
owns_progress=0
# The log goes beside the progress file, where the launcher's log export finds it.
publish_update_log() { [[ -z ${update_log:-} ]] || cp -f -- "$update_log" "${progress%/*}/update-runtime.log" 2>/dev/null || true; }
work=
# Stops background jobs and every process they started. Killing a job's subshell alone leaves its timeout and curl (timeout
# runs in a process group of its own) or python3 running after the update has ended, still downloading for up to 15 minutes
# into a removed folder and keeping the update's output open. The tree is read from /proc before anything is killed.
stop_jobs() {
    (( $# )) || return 0
    local -a tree=("$@")
    local -A parent=()
    local entry pid rest ppid index=0
    for entry in /proc/[0-9]*/stat; do
        { read -r rest < "$entry"; } 2>/dev/null || continue
        pid=${entry#/proc/} pid=${pid%/stat}
        rest=${rest##*) }
        read -r _ ppid _ <<< "$rest" || continue
        parent[$pid]=$ppid
    done
    while (( index < ${#tree[@]} )); do
        for pid in "${!parent[@]}"; do
            [[ ${parent[$pid]} != "${tree[index]}" ]] || tree+=("$pid")
        done
        index=$(( index + 1 ))
    done
    kill "${tree[@]}" 2>/dev/null || true
    wait "$@" 2>/dev/null || true
}
# journal STATUS [CODE [REASON]]: "STATUS SECONDS CODE", then REASON on a second line when there is one.
journal() {
    [[ -n $operation ]] || return 0
    (umask 077; { printf '%s %s %s\n' "$1" "$(date +%s)" "${2:--}"; [[ -z ${3:-} ]] || printf '%s\n' "$3"; } > "$operations/$operation.tmp")
    mv -Tf -- "$operations/$operation.tmp" "$operations/$operation"
}
cleanup() {
    local code=$?
    # Downloads, checksums and the runtime cache run as background jobs: none may outlive the update or write into the
    # work folder after it is removed.
    local running
    running=$(jobs -pr) || true
    # shellcheck disable=SC2086 # one job id per word
    if [[ -n $running ]]; then stop_jobs $running; fi
    journal finished "$code" "$( (( code == 0 )) || printf '%s' "$die_reason")" || true
    elapsed_since "$update_began"
    trace end "the update ended with exit $code after ${elapsed_ms} ms${running:+ (stopped background jobs: ${running//$'\n'/ })}"
    space_note 'free space at the end'
    publish_update_log
    if (( owns_progress )); then forget_downloads "$code" || true; fi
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
trace start "installed release now: ${previous:-none}"
exec 5>"$cache/infinite-loop-update-serial.lock"
if ! flock -n 5; then
    # A MOD change holds it shared while it uses the installed runtime files (setup.sh mod_update_guard).
    trace lock "another update or a MOD change holds the update lock: waiting for it (up to 2400 s)"
    trace_clock; lock_began=$trace_us
    flock -w 2400 5 || die 'Another runtime update is still active.'
    elapsed_since "$lock_began"
    installed=$(readlink "$current" 2>/dev/null || true)
    trace lock "the update lock was let go after ${elapsed_ms} ms; installed release now ${installed:-none}"
    if [[ -n $installed && $installed != "$previous" && -s $current/server/.runtime-verified && -r $receipt ]] \
        && [[ $(<"$receipt") == "$target $installed" ]]; then
        trace lock "the other update installed this same build: nothing to do"
        exit 0
    fi
fi
exec 8>"$cache/infinite-loop-runtime.lock"
trace_clock; lock_began=$trace_us
# The launcher starts an update once the server's ports have closed, but a stopping server holds this lock until its last
# service has ended (MongoDB may take 7 seconds after its port closed): while its stop request is there, wait for it, up to
# a minute, and 5 seconds more once it is gone (as setup.sh wait_for_runtime_lock does).
lock_waited=0 lock_limit=10
until flock -w 1 8; do
    lock_waited=$((lock_waited + 1))
    if [[ -e $HOME/.local/share/infinite-loop/control/stop ]] && (( lock_waited < 60 )); then
        (( lock_limit >= lock_waited + 5 )) || lock_limit=$((lock_waited + 5))
    fi
    (( lock_waited < lock_limit )) || die 'Another runtime operation is active.'
done
elapsed_since "$lock_began"
trace lock "runtime lock taken in ${elapsed_ms} ms"
owns_progress=1
find "$operations" -maxdepth 1 -type f -mtime +7 -delete 2>/dev/null || true
for abandoned in "$cache"/infinite-loop-{update,runtime-cache,server-parts}.????????; do
    if [[ -d $abandoned && ! -L $abandoned && ${abandoned##*.} =~ ^[a-zA-Z0-9]{8}$ ]]; then
        rm -rf -- "$abandoned"
    fi
done
work=$(mktemp -d "$cache/infinite-loop-update.XXXXXXXX")
trace start "work folder ${work/#"$HOME"/~}"
space_note 'free space before the update'
# The update downloads files, unpacks them and stages a second copy of the server beside the working one.
min_free_mb=${INFINITE_LOOP_MIN_FREE_MB:-1536}
free_storage_kb() { df -Pk "$cache" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print $4 }' || true; }
space_error() { die "No space left on device: $(( $1 / 1024 )) MB free, ${min_free_mb} MB needed for the update."; }
free_kb=$(free_storage_kb)
if [[ $free_kb =~ ^[0-9]+$ ]] && (( free_kb < min_free_mb * 1024 )); then
    # Before fetching release metadata, the whole cache is only an upper bound on what can be reused.
    cached_kb=$(du -sk -- "$downloads" 2>/dev/null | awk '$1 ~ /^[0-9]+$/ { print $1 }') || cached_kb=
    [[ $cached_kb =~ ^[0-9]+$ ]] || cached_kb=0
    if (( free_kb + cached_kb < min_free_mb * 1024 )); then
        rm -rf -- "$downloads"
        space_error "$free_kb"
    fi
fi
note() {
    trace progress "$1"
    journal running
    { mkdir -p "${progress%/*}" && printf '%s\n' "$1" > "$progress"; } 2>/dev/null || true
}
# An install cut off earlier (Termux swiped away, the phone restarted) leaves dpkg half done, and every `pkg install` below
# would then fail until `dpkg --configure -a` has been run by hand: finish it first, keeping configuration files.
if [[ -n $(dpkg --audit 2>/dev/null) ]]; then
    note 'Repairing Termux packages'
    trace_clock; repair_began=$trace_us repair_code=0
    DEBIAN_FRONTEND=noninteractive dpkg --force-confdef --force-confold --configure -a || repair_code=$?
    elapsed_since "$repair_began"
    trace repair "dpkg had an interrupted install: dpkg --configure -a exit $repair_code in ${elapsed_ms} ms"
fi
# A half-upgraded Termux can leave curl unable to start ("CANNOT LINK EXECUTABLE ... libcurl.so"): upgrade its packages once.
if ! curl --version >/dev/null 2>&1; then
    note 'Repairing Termux packages'
    # Not `pkg`: it checks mirrors with curl and refuses to run while curl is broken. apt does not need curl.
    export DEBIAN_FRONTEND=noninteractive
    trace_clock; repair_began=$trace_us repair_code=0
    trace repair "curl does not start: upgrading Termux packages with apt"
    { apt-get update && apt-get -y -o Dpkg::Options::=--force-confold -o Dpkg::Options::=--force-confdef full-upgrade; } || repair_code=$?
    elapsed_since "$repair_began"
    trace repair "apt update and full-upgrade exit $repair_code in ${elapsed_ms} ms"
    curl --version >/dev/null 2>&1 || die 'curl does not work. Open Termux and run: apt update && apt full-upgrade -y'
fi

# curl's own account of each transfer, written by -w to a file of its own beside the download (never to the output), read
# into the log and removed. The URL parts come from curl 8.1 on and the retry count from 8.9 on; an older curl would warn
# about them on the output the launcher shows.
curl_version=$(curl --version 2>/dev/null | head -n 1) || curl_version=
trace env "${curl_version:-curl version unknown}"
curl_report='http=%{http_code} bytes=%{size_download} seconds=%{time_total} dns=%{time_namelookup} connect=%{time_connect} tls=%{time_appconnect} first_byte=%{time_starttransfer} speed=%{speed_download}B/s ip=%{remote_ip} redirects=%{num_redirects}'
if [[ $curl_version =~ ^curl\ ([0-9]+)\.([0-9]+) ]]; then
    curl_major=${BASH_REMATCH[1]} curl_minor=${BASH_REMATCH[2]}
    if (( curl_major > 8 || curl_major == 8 && curl_minor >= 1 )); then curl_report+=' from=%{urle.host}%{urle.path}'; fi
    if (( curl_major > 8 || curl_major == 8 && curl_minor >= 9 )); then curl_report+=' retries=%{num_retries}'; fi
fi
curl_meaning() {
    case $1 in
        0) curl_text=ok ;; 6) curl_text='could not resolve the host' ;; 7) curl_text='could not connect' ;;
        18) curl_text='transfer ended early' ;; 22) curl_text='HTTP error (4xx/5xx)' ;; 23) curl_text='could not write the file (storage full?)' ;;
        28) curl_text='timed out (or slower than 1 KB/s for 45 s)' ;; 33) curl_text='the server does not resume' ;;
        35) curl_text='TLS handshake failed' ;; 47) curl_text='too many redirects' ;; 52) curl_text='empty reply' ;;
        55|56) curl_text='connection broke' ;; 60) curl_text='certificate not trusted (clock wrong, or a proxy)' ;;
        124) curl_text='killed by timeout' ;; 137) curl_text='killed (SIGKILL)' ;; *) curl_text='see curl exit codes' ;;
    esac
}
transfer_begin() {
    local resume=
    trace_clock
    transfer_began=$trace_us transfer_offset=0
    [[ ! -f $2 ]] || transfer_offset=$(stat -c %s -- "$2" 2>/dev/null) || transfer_offset=?
    if [[ $transfer_offset =~ ^[1-9][0-9]*$ ]]; then resume=" (resuming at $transfer_offset bytes)"; fi
    trace fetch "$1: starting$resume from $(asset_url "$1")"
    return 0
}
transfer_end() {
    local report= size=?
    { read -r report < "$2.curl"; } 2>/dev/null || true
    rm -f -- "$2.curl" 2>/dev/null || true
    report=${report%%\?*}
    size=$(stat -c %s -- "$2" 2>/dev/null) && size="$size bytes" || size=missing
    curl_meaning "$3"
    elapsed_since "$transfer_began"
    trace fetch "$1: exit $3 ($curl_text) in ${elapsed_ms} ms; file $size; ${report:-no curl report}"
    if (( $3 != 0 )); then space_note "free space after the failed download of $1"; fi
    return 0
}
command -v unzip >/dev/null || pkg install -y unzip
# Some Termux installs lack sha256sum (it ships in coreutils): install it, and fall back to openssl or python3.
command -v sha256sum >/dev/null || pkg install -y coreutils >/dev/null 2>&1 || true
sha256() {
    local began sum code=0 tool
    trace_clock; began=$trace_us
    if command -v sha256sum >/dev/null; then tool=sha256sum; sum=$(sha256sum "$1" | awk '{ print tolower($1) }') || code=$?
    elif command -v openssl >/dev/null; then tool=openssl; sum=$(openssl dgst -sha256 "$1" | awk '{ print tolower($NF) }') || code=$?
    elif command -v python3 >/dev/null; then tool=python3; sum=$(python3 -c 'import hashlib, sys; print(hashlib.sha256(open(sys.argv[1], "rb").read()).hexdigest())' "$1") || code=$?
    else die 'No tool to check the download was found (sha256sum, openssl or python3). In Termux run: pkg install coreutils'
    fi
    elapsed_since "$began"
    trace sha256 "${1##*/}: ${sum:-no digest} by $tool in ${elapsed_ms} ms (exit $code)"
    printf '%s\n' "$sum"
    return "$code"
}

archive=Infinite-Loop-Android.zip
server_archive=Infinite-Loop-Server.zip
setup_archive=Infinite-Loop-Setup.zip
runtime_archive=Infinite-Loop-Runtime.zip
runtime_id_file=Infinite-Loop-Runtime.id
runtime_cache=$cache/infinite-loop-runtime-cache
base=https://github.com/$repo/releases/download/$tag
rolling=server-$revision.tar.gz
# The server archive is also published as parts that add up to it byte for byte (server_parts.py). The parts of the last
# install are kept, so an update downloads only the parts that changed (usually the server build, not the notices or
# tables) and the whole archive is still checked against its checksum. Anything wrong with the parts and the whole archive
# is downloaded as before.
parts_cache=$cache/infinite-loop-server-parts
parts_list=Infinite-Loop-Server.parts
if [[ -n $revision ]]; then parts_list=server-$revision.parts; fi
asset_url() {
    if [[ -n $revision && ( $1 == "$rolling" || $1 == "$parts_list" || $1 == server-part-* ) ]]; then
        printf 'https://github.com/%s/releases/download/android-server-latest/%s' "$repo" "$1"
    else
        printf '%s/%s' "$base" "$1"
    fi
}
fetch() {
    local code=0
    transfer_begin "$1" "$2"
    timeout -k 5 900 curl --proto '=https' --proto-redir '=https' --max-redirs 5 \
        --connect-timeout 15 --speed-limit 1024 --speed-time 45 --max-time 900 \
        --retry 3 --retry-all-errors --retry-max-time 900 -C - -fsSL -w "$curl_report" -o "$2" "$(asset_url "$1")" \
        > "$2.curl" || code=$?
    transfer_end "$1" "$2" "$code"
    return "$code"
}
# One attempt, no retries: for a file that may not exist (an older release has no runtime id). fetch is the fallback.
fetch_once() {
    local code=0
    transfer_begin "$1" "$2"
    timeout -k 5 60 curl --proto '=https' --proto-redir '=https' --max-redirs 5 \
        --connect-timeout 15 --max-time 60 -fsSL -w "$curl_report" -o "$2" "$(asset_url "$1")" > "$2.curl" || code=$?
    transfer_end "$1" "$2" "$code"
    return "$code"
}
listed() { tr -d '\r' < "$work/SHA256SUMS" | awk -v name="$1" '$2 == name && $1 ~ /^[0-9a-fA-F]{64}$/ { print tolower($1); exit }'; }
size_of() { curl --proto '=https' --proto-redir '=https' --max-redirs 5 --connect-timeout 15 --max-time 30 -fsSLI "$(asset_url "$1")" 2>/dev/null | tr -d '\r' | awk 'tolower($1) == "content-length:" { n = $2 } END { print n + 0 }'; }
link_or_copy() { cp -al -- "$1" "$2" 2>/dev/null || cp -a -- "$1" "$2"; }
# The files are hashed on every core (hashlib releases the GIL); the digest itself is the same as hashing them one by one.
runtime_digest() {
    python3 - "$1" <<'PY'
import hashlib
import os
import sys
from concurrent.futures import ThreadPoolExecutor

root = sys.argv[1]
paths = []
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
        paths.append(path)

def file_hash(path):
    with open(path, "rb") as source:
        return hashlib.file_digest(source, "sha256").digest()

with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 1)) as pool:
    hashes = list(pool.map(file_hash, paths))
digest = hashlib.sha256()
for path, file_digest in zip(paths, hashes):
    relative = os.path.relpath(path, root).replace(os.sep, "/").encode("utf-8")
    digest.update(len(relative).to_bytes(8, "big"))
    digest.update(relative)
    digest.update(file_digest)
print(digest.hexdigest())
PY
}
part_names=() part_sums=() part_sizes=()
read_parts() {
    local sha size name extra count=0
    part_names=() part_sums=() part_sizes=()
    while read -r sha size name extra; do
        [[ $sha =~ ^[0-9a-f]{64}$ && $size =~ ^[1-9][0-9]{0,11}$ && $name == "server-part-$sha.tar.gz" && -z $extra ]] || return 1
        count=$(( count + 1 ))
        (( count <= 64 )) || return 1
        part_names+=("$name") part_sums+=("$sha") part_sizes+=("$size")
    done < <(tr -d '\r' < "$1")
    (( count > 0 ))
}
part_source() { if [[ -f $work/$1 ]]; then printf '%s' "$work/$1"; else printf '%s' "$parts_cache/$1"; fi; }
# Puts the parts together as $1 and checks it against $2. The parts are kept for the next update only when it matches.
assemble_parts() {
    local index name keep
    for index in "${!part_names[@]}"; do
        name=${part_names[$index]}
        if [[ -f $work/$name ]]; then
            [[ -s $work/.sum.$name && $(<"$work/.sum.$name") == "${part_sums[$index]}" ]] || return 1
        else
            [[ -f $parts_cache/$name && $(stat -c %s "$parts_cache/$name") == "${part_sizes[$index]}" ]] || return 1
        fi
    done
    for name in "${part_names[@]}"; do part_source "$name"; printf '\0'; done | xargs -0 cat -- > "$1" || return 1
    [[ $(sha256 "$1") == "$2" ]] || return 1
    keep=$(mktemp -d "$cache/infinite-loop-server-parts.XXXXXXXX") || return 0
    for name in "${part_names[@]}"; do
        link_or_copy "$(part_source "$name")" "$keep/$name" || { rm -rf -- "$keep"; return 0; }
    done
    rm -rf -- "$parts_cache"
    mv -T -- "$keep" "$parts_cache" || rm -rf -- "$keep"
}

# Moves everything in $1 into $2, merging folders both archives have (the server and runtime archives share runtime/).
merge_into() {
    local entry name
    for entry in "$1"/* "$1"/.[!.]* "$1"/..?*; do
        [[ -e $entry || -L $entry ]] || continue
        name=${entry##*/}
        if [[ -d $entry && ! -L $entry && -d $2/$name && ! -L $2/$name ]]; then
            merge_into "$entry" "$2/$name"
        elif [[ -e $2/$name || -L $2/$name ]]; then
            die 'Release archive is incomplete.'
        else
            mv -- "$entry" "$2/"
        fi
    done
}

# Every download runs at the same time as the others, and each file is hashed as soon as it has arrived, while the rest
# are still coming in. The size request (for the progress) runs beside it and is not waited for.
declare -A sizes=()
download_pids=() download_names=() download_paths=()
# The SHA-256 a download must have, or nothing when it is not known.
expected_of() {
    case $1 in
        server-part-*.tar.gz) local sha=${1#server-part-}; printf '%s' "${sha%.tar.gz}" ;;
        *) if [[ -n $revision && $1 == "$rolling" ]]; then printf '%s' "$digest"; else listed "$1" || true; fi ;;
    esac
}
part_is_kept() {
    local index=$1 name=${part_names[$1]}
    [[ -f $parts_cache/$name && $(stat -c %s "$parts_cache/$name") == "${part_sizes[$index]}" ]]
}
check_download_space() {
    local free_kb kept_kb=0 index name digest path
    local -a planned=()
    local -A reusable=()
    free_kb=$(free_storage_kb)
    [[ $free_kb =~ ^[0-9]+$ ]] || return 0
    (( free_kb < min_free_mb * 1024 )) || return 0
    [[ -n $base_check ]] || planned+=("$base_archive")
    if (( split )) && [[ -z $runtime_check ]]; then planned+=("$runtime_archive"); fi
    if (( use_parts )); then
        for index in "${!part_names[@]}"; do
            part_is_kept "$index" || planned+=("${part_names[$index]}")
        done
    elif [[ -n $revision ]]; then
        planned+=("$rolling")
    fi
    for name in "${planned[@]}"; do
        digest=$(expected_of "$name")
        [[ $digest =~ ^[0-9a-f]{64}$ ]] || continue
        path=$downloads/$digest
        [[ -f $path && ! -L $path ]] || continue
        reusable[$path]=1
    done
    if (( ${#reusable[@]} )); then
        kept_kb=$(du -ck -- "${!reusable[@]}" 2>/dev/null | awk 'END { print $1 }') || kept_kb=
        [[ $kept_kb =~ ^[0-9]+$ ]] || kept_kb=0
    fi
    trace space "$(( free_kb / 1024 )) MB free, $(( kept_kb / 1024 )) MB of planned downloads cached, ${min_free_mb} MB needed"
    (( free_kb + kept_kb >= min_free_mb * 1024 )) || space_error "$free_kb"
}
start_download() {
    local name=$1 expected partial
    expected=$(expected_of "$name")
    if [[ $expected =~ ^[0-9a-f]{64}$ ]] && mkdir -p -- "$downloads"; then
        partial=$downloads/$expected
    else
        partial=$work/$name.part
    fi
    (
        code=0
        if [[ -s $partial ]] && sum=$(sha256 "$partial") && [[ $sum == "$expected" ]]; then
            trace fetch "$name: whole from an earlier try ($(stat -c %s -- "$partial") bytes): not downloaded again"
        else
            fetch "$name" "$partial" || code=$?
            if (( code == 33 )) && [[ -s $partial ]]; then
                # Something on the way (a proxy) does not let a download go on from where it stopped: start it over now.
                rm -f -- "$partial"
                code=0
                fetch "$name" "$partial" || code=$?
            fi
            # An HTTP error (a file the release no longer has, or a range past the end of the file) makes the bytes useless.
            if (( code == 22 )); then rm -f -- "$partial"; fi
            (( code == 0 )) || exit "$code"
            sum=
        fi
        link_or_copy "$partial" "$work/$name"
        if [[ -z $sum ]]; then
            sum=$(sha256 "$work/$name")
            # The server said the file is whole and it is not the release's: never continue from these bytes.
            [[ $sum == "$expected" ]] || rm -f -- "$partial"
        fi
        printf '%s\n' "$sum" > "$work/.sum.$name"
    ) 5>&- 8>&- &
    trace fetch "$name: download job $!"
    download_pids+=("$!")
    download_names+=("$name")
    download_paths+=("$partial")
    partials+=("$partial")
    ( size_of "$name" > "$work/.size.$name" ) 5>&- 8>&- 2>/dev/null &
}
downloaded_size() {
    local index total=0 part
    for index in "${!download_names[@]}"; do
        part=$(stat -c %s "$work/${download_names[index]}" 2>/dev/null || stat -c %s "${download_paths[index]}" 2>/dev/null) || part=0
        total=$(( total + part ))
    done
    printf '%s' "$total"
}
expected_size() {
    local name total=0 part
    for name in "${download_names[@]}"; do
        part=$(cat "$work/.size.$name" 2>/dev/null) || part=
        [[ $part =~ ^[1-9][0-9]*$ ]] || { printf 0; return; }
        total=$(( total + part ))
    done
    printf '%s' "$total"
}
download_note() {
    local size total
    size=$(downloaded_size)
    total=$(expected_size)
    if (( total > 0 )); then shown="Downloading $(( (size > total ? total : size) * 100 / total ))%"; else shown="Downloading $(( size / 1048576 )) MB"; fi
    [[ $shown == "${last_note:-}" ]] || { note "$shown"; last_note=$shown; }
}

note 'Checking release'
# The runtime id is asked for together with the checksums, because a split release needs it next. On an older release
# the request simply fails and nothing waits for it.
( fetch_once "$runtime_id_file" "$work/.early.$runtime_id_file" ) 5>&- 8>&- >/dev/null 2>&1 &
early_id=$!
# A rolling build's parts list is asked for beside the checksums; a release lists its own in SHA256SUMS.
early_parts=
if [[ -n $revision ]]; then
    ( fetch_once "$parts_list" "$work/.early.parts" ) 5>&- 8>&- >/dev/null 2>&1 &
    early_parts=$!
fi
fetch SHA256SUMS "$work/SHA256SUMS"
trace release "SHA256SUMS lists:$(tr -d '\r' < "$work/SHA256SUMS" 2>/dev/null | awk '{ printf " %s", $2 }')"
files=("$archive") split=0 reuse=0 runtime_id= runtime_check= base_check=
if [[ -n $(listed "$server_archive") && -n $(listed "$runtime_archive") && -n $(listed "$runtime_id_file") ]]; then
    split=1
    trace release "split release: server, setup and runtime archives"
    if wait "$early_id" && [[ -s $work/.early.$runtime_id_file ]]; then
        mv -- "$work/.early.$runtime_id_file" "$work/$runtime_id_file"
    else
        rm -f -- "$work/.early.$runtime_id_file"
        fetch "$runtime_id_file" "$work/$runtime_id_file"
    fi
    [[ $(sha256 "$work/$runtime_id_file") == "$(listed "$runtime_id_file")" ]] || die 'Checksum mismatch; the update was not installed.'
    runtime_id=$(tr -d '\r\n ' < "$work/$runtime_id_file")
    [[ $runtime_id =~ ^[0-9a-f]{64}$ ]] || die 'Release runtime id is invalid.'
    files=("$server_archive")
    if [[ -n $revision && -n $(listed "$setup_archive") ]]; then files=("$setup_archive"); fi
    if [[ -f $runtime_cache/complete && $(cat "$runtime_cache/id" 2>/dev/null) == "$runtime_id" \
        && -s $runtime_cache/runtime/debs/Packages && -s $runtime_cache/runtime/requirements.lock && -d $runtime_cache/runtime/wheels \
        && -s $runtime_cache/digest ]] \
        && { [[ -s $runtime_cache/runtime/termux/Packages ]] || [[ -f $runtime_cache/no-termux ]]; }; then
        trace runtime "a kept runtime with this id exists: checking its files while the rest downloads"
        # Checked while the server downloads: it only decides whether the runtime archive is needed too.
        ( runtime_digest "$runtime_cache/runtime" > "$work/.runtime-digest" ) 5>&- 8>&- 2>/dev/null &
        runtime_check=$!
    else
        trace runtime "no complete kept runtime for id $runtime_id (kept: $(cat "$runtime_cache/id" 2>/dev/null || echo none)): downloading it"
    fi
else
    trace release "single-archive release"
    stop_jobs "$early_id"
    rm -f -- "$work/.early.$runtime_id_file"
fi
use_parts=0 parts_failed=0 parts_expected= parts_target=
if [[ -n $revision ]]; then
    parts_expected=$digest parts_target=$work/$rolling
elif (( split )) && [[ -n $(listed "$setup_archive") && -n $(listed server-arm64.tar.gz) && -n $(listed "$parts_list") ]]; then
    parts_expected=$(listed server-arm64.tar.gz) parts_target=$work/server-arm64.tar.gz
    if ! { fetch_once "$parts_list" "$work/.early.parts" && [[ $(sha256 "$work/.early.parts") == "$(listed "$parts_list")" ]]; }; then
        rm -f -- "$work/.early.parts"
    fi
fi
if [[ -n $parts_expected ]] && { [[ -z $early_parts ]] || wait "$early_parts"; } && [[ -s $work/.early.parts ]] \
    && read_parts "$work/.early.parts"; then
    use_parts=1
    trace parts "${#part_names[@]} parts make the server archive (sha256 $parts_expected)"
    # The setup files without the server archive: the parts make the archive.
    if [[ -z $revision ]]; then files=("$setup_archive"); fi
elif [[ -n $early_parts ]]; then
    trace parts "no usable parts list: the whole server archive is downloaded"
    stop_jobs "$early_parts"
fi
archives=("${files[@]}")
base_archive=${archives[0]}
cached_base=$cache/infinite-loop-server-base.zip
if [[ $base_archive == "$setup_archive" ]]; then cached_base=$cache/infinite-loop-setup-base.zip; fi
for name in "${files[@]}"; do
    [[ -n $(listed "$name") ]] || die "Release has no checksum for $name."
done
if [[ -n $revision && -f $cached_base ]]; then
    ( sha256 "$cached_base" > "$work/.base-sum" ) 5>&- 8>&- 2>/dev/null &
    base_check=$!
fi
check_download_space
note 'Downloading 0%'
last_note='Downloading 0%'
if (( use_parts )); then
    for index in "${!part_names[@]}"; do
        name=${part_names[$index]}
        if part_is_kept "$index"; then
            parts_kept=$(( ${parts_kept:-0} + 1 ))
        else
            start_download "$name"
            parts_fetched=$(( ${parts_fetched:-0} + 1 )) parts_bytes=$(( ${parts_bytes:-0} + part_sizes[index] ))
        fi
    done
    trace parts "${parts_kept:-0} kept from the last update, ${parts_fetched:-0} to download (${parts_bytes:-0} bytes)"
elif [[ -n $revision ]]; then
    start_download "$rolling"
fi
[[ -n $base_check ]] || start_download "$base_archive"
if (( split )) && [[ -z $runtime_check ]]; then start_download "$runtime_archive"; archives+=("$runtime_archive"); fi
if [[ -n $base_check ]]; then
    if wait "$base_check" && [[ $(<"$work/.base-sum") == "$(listed "$base_archive")" ]] && { ln -- "$cached_base" "$work/$base_archive" 2>/dev/null || cp -- "$cached_base" "$work/$base_archive"; }; then
        cp -- "$work/.base-sum" "$work/.sum.$base_archive"
        trace cache "$base_archive: the kept copy matches its checksum and is used"
    else
        trace cache "$base_archive: the kept copy does not match: downloading it"
        start_download "$base_archive"
    fi
fi
if [[ -n $runtime_check ]]; then
    if wait "$runtime_check" && [[ -s $work/.runtime-digest && $(<"$work/.runtime-digest") == "$(<"$runtime_cache/digest")" ]]; then
        reuse=1
        trace runtime "the kept runtime matches its digest and is used"
    else
        trace runtime "the kept runtime does not match its digest: downloading $runtime_archive"
        start_download "$runtime_archive"
        archives+=("$runtime_archive")
    fi
fi
if (( split )) && ! (( reuse )); then files+=("$runtime_archive"); fi
if [[ -n $revision ]]; then files+=("$rolling"); fi
for index in "${!download_pids[@]}"; do
    while kill -0 "${download_pids[$index]}" 2>/dev/null; do
        download_note
        sleep .25
    done
    if ! wait "${download_pids[$index]}"; then
        trace fetch "${download_names[$index]}: the download or its checksum failed"
        [[ ${download_names[$index]} == server-part-* ]] || die "Download failed: ${download_names[$index]}"
        parts_failed=1
    fi
done
elapsed_since "$update_began"
trace fetch "all downloads ended, ${elapsed_ms} ms into the update; $(downloaded_size) bytes in this update's downloads"
if (( use_parts )); then
    note 'Verifying'
    trace_clock; assemble_began=$trace_us
    if ! (( parts_failed )) && assemble_parts "$parts_target" "$parts_expected"; then
        printf '%s\n' "$parts_expected" > "$work/.sum.${parts_target##*/}"
        elapsed_since "$assemble_began"
        trace parts "the parts make the listed server archive (${elapsed_ms} ms to join, check and keep)"
    else
        elapsed_since "$assemble_began"
        trace parts "the parts did not make the listed archive (a part failed: $parts_failed; ${elapsed_ms} ms): downloading the whole archive"
        # Not the archive the release lists: forget the kept parts and download the whole archive instead.
        rm -rf -- "$parts_cache" "$parts_target"
        for name in "${part_names[@]}"; do rm -f -- "$work/$name"; done
        fallback=$rolling
        if [[ -z $revision ]]; then
            fallback=$server_archive
            for index in "${!archives[@]}"; do [[ ${archives[$index]} != "$setup_archive" ]] || archives[index]=$server_archive; done
            for index in "${!files[@]}"; do [[ ${files[$index]} != "$setup_archive" ]] || files[index]=$server_archive; done
        fi
        [[ -n $(listed "$fallback") || -n $revision ]] || die "Release has no checksum for $fallback."
        download_pids=() download_names=() download_paths=()
        last_note=
        start_download "$fallback"
        while kill -0 "${download_pids[0]}" 2>/dev/null; do download_note; sleep .25; done
        wait "${download_pids[0]}" || die "Download failed: $fallback"
    fi
    for name in "${part_names[@]}"; do rm -f -- "$work/$name"; done
fi
download_note
note 'Verifying'
for name in "${files[@]}"; do
    if [[ $name == "$rolling" ]]; then expected=$digest; else expected=$(listed "$name"); fi
    if [[ -s $work/.sum.$name && $(<"$work/.sum.$name") == "$expected" ]]; then
        trace verify "$name: sha256 matches ($expected)"
    else
        trace verify "$name: sha256 mismatch: expected $expected, got $(cat "$work/.sum.$name" 2>/dev/null || echo nothing);" \
            "file $(stat -c %s -- "$work/$name" 2>/dev/null || echo missing) bytes"
    fi
    [[ -s $work/.sum.$name && $(<"$work/.sum.$name") == "$expected" ]] || die 'Checksum mismatch; the update was not installed.'
done

note 'Unpacking'
mkdir "$work/package"
# Each archive is unpacked into a folder of its own at the same time, then moved into one package.
unpack_pids=() unpack_dirs=()
for name in "${archives[@]}"; do
    unpack_dir=$work/unpack.${#unpack_dirs[@]}
    mkdir "$unpack_dir"
    excluded=()
    if [[ -n $revision && $name != "$runtime_archive" && $name != "$setup_archive" ]]; then excluded=(-x server-arm64.tar.gz); fi
    (
        trace_clock; unzip_began=$trace_us unzip_code=0
        unzip -q "$work/$name" -d "$unpack_dir" "${excluded[@]}" || unzip_code=$?
        elapsed_since "$unzip_began"
        trace unpack "$name: unzip exit $unzip_code in ${elapsed_ms} ms ($(stat -c %s -- "$work/$name" 2>/dev/null || echo ?) bytes)"
        exit "$unzip_code"
    ) 5>&- 8>&- &
    unpack_pids+=("$!")
    unpack_dirs+=("$unpack_dir")
done
for index in "${!unpack_pids[@]}"; do
    wait "${unpack_pids[$index]}" || die 'Release archive is incomplete.'
done
space_note 'free space after unpacking'
for unpack_dir in "${unpack_dirs[@]}"; do
    merge_into "$unpack_dir" "$work/package"
    rm -rf -- "$unpack_dir"
done
if [[ -n $revision ]]; then
    embedded=$(tar -xzOf "$work/$rolling" ./server-revision 2>/dev/null || tar -xzOf "$work/$rolling" server-revision) || die 'Server revision is missing.'
    trace verify "server build inside the archive: $embedded (expected $revision)"
    [[ $embedded == "$revision" ]] || die 'Server revision mismatch.'
    mv -- "$work/$rolling" "$work/package/server-arm64.tar.gz"
    if (( split )) && [[ ! "$work/$base_archive" -ef $cached_base ]]; then
        mv -Tf -- "$work/$base_archive" "$cached_base"
    fi
fi
if [[ -z $revision && -f $work/server-arm64.tar.gz ]]; then
    [[ ! -e $work/package/server-arm64.tar.gz ]] || die 'Release archive is incomplete.'
    mv -- "$work/server-arm64.tar.gz" "$work/package/server-arm64.tar.gz"
fi
keeper=
if (( split && reuse )); then
    mkdir -p "$work/package/runtime"
    link_or_copy "$runtime_cache/runtime/." "$work/package/runtime/"
    trace runtime "the kept runtime was linked into the package"
elif (( split )); then
    [[ -s $work/package/runtime/debs/Packages && -s $work/package/runtime/requirements.lock && -d $work/package/runtime/wheels ]] \
        || die 'Release archive is incomplete.'
    keep=$(mktemp -d "$cache/infinite-loop-runtime-cache.XXXXXXXX")
    mkdir "$keep/runtime"
    for part in debs wheels requirements.lock; do link_or_copy "$work/package/runtime/$part" "$keep/runtime/"; done
    # The Termux packages and the Ubuntu image are kept too: a reinstall from the kept runtime (after the server data was
    # deleted, say) still needs no network. A runtime that has none says so; an older cache that says neither is not reused.
    if [[ -d $work/package/runtime/termux ]]; then link_or_copy "$work/package/runtime/termux" "$keep/runtime/"; else : > "$keep/no-termux"; fi
    # The kept copy is hashed while the server installs; nothing in the install waits for it.
    (
        if cached_digest=$(runtime_digest "$keep/runtime" 2>/dev/null); then
            printf '%s\n' "$runtime_id" > "$keep/id"
            printf '%s\n' "$cached_digest" > "$keep/digest"
            : > "$keep/complete"
            rm -rf -- "$runtime_cache"
            mv -T -- "$keep" "$runtime_cache" || rm -rf -- "$keep"
        else
            rm -rf -- "$keep"
        fi
    ) 5>&- 8>&- &
    keeper=$!
fi
[[ -f $work/package/setup.sh && -f $work/package/server-arm64.tar.gz ]] || die 'Release archive is incomplete.'
note 'Installing'
elapsed_since "$update_began"
trace install "running setup.sh install for version ${tag#android-v}, ${elapsed_ms} ms into the update (its own log: install.log)"
trace_clock; install_began=$trace_us install_code=0
timeout -k 15 1050 bash "$work/package/setup.sh" install "$work/package/server-arm64.tar.gz" "${tag#android-v}" 5>&- || install_code=$?
elapsed_since "$install_began"
trace install "setup.sh install exit $install_code$( (( install_code != 124 )) || echo ' (timed out after 1050 s)') in ${elapsed_ms} ms"
(( install_code == 0 )) || exit "$install_code"
if [[ -n $keeper ]]; then wait "$keeper" || true; fi
installed=$(readlink "$current" 2>/dev/null || true)
trace install "installed release now: ${installed:-none} (before: ${previous:-none})"
if [[ -n $installed ]]; then
    (umask 077; printf '%s %s\n' "$target" "$installed" > "$receipt.tmp" && mv -Tf -- "$receipt.tmp" "$receipt") || true
fi
