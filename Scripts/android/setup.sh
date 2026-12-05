#!/usr/bin/env bash
set -Eeuo pipefail

current_phase=initializing
failure() {
    printf 'phase=%s status=failed exit=%s line=%s command=%s\n' \
        "$current_phase" "$1" "$2" "$3" >&2
}
die() { printf '%s\n' "$*" >&2; failure 1 "${BASH_LINENO[0]}" die; exit 1; }
listening() { timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1" 2>/dev/null; }
process_alive() {
    local state
    kill -0 "$1" 2>/dev/null || return 1
    state=$(ps -o stat= -p "$1" 2>/dev/null | awk '{print $1}') || return 0
    [[ $state != Z* ]]
}
service_exited() {
    local name=$1 pid=$2 code=0
    wait "$pid" || code=$?
    die "$name exited unexpectedly (exit $code)."
}
phase() { current_phase=$1; printf 'phase=%s status=%s\n' "$1" "${2:-ok}"; }
trap 'code=$?; failure "$code" "$LINENO" "$BASH_COMMAND"' ERR
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)

# What is left that needs the network runs in Termux (its own resolver works where the guest's does not): the proot-distro
# and python packages, and the Ubuntu image on a first install. A name that does not resolve is reported here within
# seconds, with the host name, instead of after minutes of retries inside a package manager.
need_network() {
    local what=$1 url=$2 host code
    command -v curl >/dev/null || return 0
    host=${url#*://}; host=${host%%/*}
    phase 'Checking network' running
    code=0
    curl -sS --connect-timeout 5 --max-time 10 -o /dev/null -I "$url" 2>/dev/null || code=$?
    case $code in
        6) die "Network check failed: could not resolve host $host ($what). Connect to the internet and try again." ;;
        5|7) die "Network check failed: failed to connect to $host ($what). Connect to the internet and try again." ;;
        28) die "Network check failed: timed out connecting to $host ($what). Connect to the internet and try again." ;;
    esac
}

termux_mirror() {
    awk '/^deb /{ print $2; exit }' "${PREFIX:-/data/data/com.termux/files/usr}/etc/apt/sources.list" 2>/dev/null || true
}

use_official_termux_repo() {
    local sources="${PREFIX:-/data/data/com.termux/files/usr}/etc/apt/sources.list"
    printf '%s\n' 'deb https://packages-cf.termux.dev/apt/termux-main stable main' > "$sources"
    apt-get update || die 'Could not update the Termux package lists from packages-cf.termux.dev.'
}

ensure_distro() {
    local login_error listing
    if login_error=$(proot-distro login "$distro" -- /usr/bin/true 2>&1); then
        return 0
    fi
    if ! listing=$(proot-distro list); then
        printf '%s\n' "$login_error" >&2
        printf '%s\n' 'Could not list PRoot distributions.' >&2
        return 1
    fi
    if printf '%s\n' "$listing" | grep -Fq "$distro"; then
        printf '%s\n' "$login_error" >&2
        return 1
    fi
    phase 'Installing Ubuntu' running
    # proot-distro reuses an image it has downloaded before; only a first download needs the network.
    compgen -G "${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/dlcache/ubuntu*" >/dev/null \
        || need_network 'Ubuntu image' https://github.com
    proot-distro install ubuntu:24.04 --name "$distro"
}

cleanup_runtime_venvs() {
    local link=$1 active candidate
    active=$(readlink -f -- "$link") || return 1
    for candidate in "$base"/venvs/runtime.*; do
        [[ -e $candidate || -L $candidate ]] || continue
        [[ $(readlink -f -- "$candidate") == "$active" ]] && continue
        if [[ -L $candidate ]]; then
            unlink "$candidate"
        elif [[ -d $candidate ]]; then
            rm -rf -- "$candidate"
        fi
    done
}

install_python_runtime() {
    local venv=$1
    python3 -c 'import platform, sys; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"'
    [[ -s /mnt/mod-builder/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl ]] || die 'UnityPy ARM64 wheel is missing.'
    [[ -s /mnt/mod-builder/requirements.lock ]] || die 'Python dependency lock is missing.'
    python3 -m venv "$venv"
    # Every wheel is in the release: nothing is downloaded, so this works where the guest cannot resolve names.
    "$venv/bin/python" -m pip install --disable-pip-version-check --no-index --find-links /mnt/mod-builder/wheels \
        --progress-bar off --require-hashes -r /mnt/mod-builder/requirements.lock
}

verify_runtime() {
    local target=$1 venv=${2:-$1/.venv}
    [[ -s $target/AscNet.dll && -f $target/relay.py && -d $target/Configs && -d $target/table ]] \
        || die 'Server runtime is incomplete.'
    [[ -x $target/mongo/usr/bin/mongod ]] || die 'MongoDB runtime is missing.'
    "$target/mongo/usr/bin/mongod" --version >/dev/null
    "$venv/bin/python" -c 'import platform, sys, importlib.metadata; import Crypto, UnityPy, mitmproxy; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"; assert importlib.metadata.version("UnityPy") == "1.25.2", "Incorrect UnityPy version"'
    "$venv/bin/python" -m pip check
    dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 8\.' || die '.NET 8 ASP.NET runtime is missing.'
}

# The .NET runtime, Python with venv and MongoDB's libraries come from the release (runtime/debs, bound at /mnt/guest-debs),
# installed through a local apt repository: apt never talks to the network, so nothing depends on the guest's DNS.
install_guest_packages() (
    local repo=/mnt/guest-debs state rows name version file installed verification
    local -a roots repairs=()
    [[ -s $repo/Packages && -s $repo/install-roots.txt && -s $repo/MANIFEST.json ]] \
        || die 'The offline package set is missing from the release.'
    state=$(mktemp -d)
    trap 'rm -rf -- "$state"' EXIT
    mkdir -p "$state/lists/partial"
    printf 'deb [trusted=yes] file:%s ./\n' "$repo" > "$state/sources.list"
    local -a apt=(-o Dir::Etc::sourcelist="$state/sources.list" -o Dir::Etc::sourceparts=- -o Dir::State::lists="$state/lists"
        -o Acquire::AllowInsecureRepositories=true -o Acquire::Languages=none -o APT::Sandbox::User=root -o Acquire::Retries=0)
    if ! python3 -c 'import hashlib, json' 2>/dev/null; then
        phase 'Installing system packages' running
        apt-get "${apt[@]}" update
        read -r -a roots < "$repo/install-roots.txt"
        DEBIAN_FRONTEND=noninteractive apt-get "${apt[@]}" install -y --reinstall --no-install-recommends "${roots[@]}"
    fi
    rows=$(python3 - "$repo" <<'PY'
import hashlib, json, sys
from pathlib import Path

repo = Path(sys.argv[1])
manifest = json.loads((repo / "MANIFEST.json").read_text())
for package in manifest["packages"]:
    filename = package["file"]
    if Path(filename).name != filename:
        raise SystemExit(f"Invalid package filename: {filename}")
    with (repo / filename).open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != package["sha256"]:
            raise SystemExit(f"Package does not match the release manifest: {filename}")
    print(package["name"], package["version"], filename, sep="\t")
PY
    )
    [[ -n $rows ]] || die 'The release manifest contains no system packages.'
    while IFS=$'\t' read -r name version file; do
        installed=$(dpkg-query -W -f='${Status} ${Version}' "$name" 2>/dev/null) || installed=
        if [[ $installed != "install ok installed $version" ]] \
            || ! verification=$(dpkg --verify "$name") \
            || [[ -n $(awk '$2 != "c"' <<< "$verification") ]]; then
            repairs+=("$repo/$file")
        fi
    done <<< "$rows"
    if (( ${#repairs[@]} )); then
        phase 'Installing system packages' running
        apt-get "${apt[@]}" update
        DEBIAN_FRONTEND=noninteractive apt-get "${apt[@]}" install -y --reinstall --no-install-recommends "${repairs[@]}"
        while IFS=$'\t' read -r name version file; do
            [[ $(dpkg-query -W -f='${Status} ${Version}' "$name") == "install ok installed $version" ]] \
                || die "Package was not installed at the release version: $name"
        done <<< "$rows"
    else
        phase 'System packages already installed' running
    fi
)

guest_install() (
    local payload=$1 stage= new_venv= replaced_app=
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'The server is running or being installed.'
    install_guest_packages
    stage=$(mktemp -d "$base/.setup.XXXXXXXX")
    cleanup_guest_install() {
        local code=$?
        set +e
        if [[ -n $replaced_app && ( -e $replaced_app || -L $replaced_app ) && ! -e $app && ! -L $app ]]; then
            if mv -T -- "$replaced_app" "$app"; then
                phase 'Runtime rolled back'
            else
                printf 'Could not restore previous runtime; it remains at %s\n' "$replaced_app" >&2
            fi
        fi
        if [[ -n $new_venv && ! $app/.venv -ef $new_venv ]]; then
            rm -rf -- "$new_venv"
        fi
        [[ -z $stage ]] || rm -rf -- "$stage"
        exit "$code"
    }
    trap cleanup_guest_install EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM
    trap 'exit 129' HUP

    local mongo deb expected version
    mongo=$(python3 -c 'import json, sys; p = json.load(open(sys.argv[1]))["mongodb"]; print(p["file"], p["sha256"], p["version"], sep="\t")' /mnt/guest-debs/MANIFEST.json)
    IFS=$'\t' read -r deb expected version <<< "$mongo"
    [[ $deb == mongodb-org-server_*_arm64.deb && $deb != */* ]] || die 'Invalid MongoDB package filename.'
    deb=/mnt/guest-debs/$deb
    [[ -f $deb ]] || die 'MongoDB package is missing from the release.'
    [[ $(sha256sum < "$deb" | cut -d' ' -f1) == "$expected" && $(dpkg-deb -f "$deb" Version) == "$version" ]] \
        || die 'MongoDB package does not match the release manifest.'
    dpkg-deb -x "$deb" "$stage/mongo"
    mkdir "$stage/server"
    tar -xzf "$payload" --no-same-owner -C "$stage/server"
    [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table ]] \
        || die 'Server build is incomplete.'
    mv "$stage/mongo" "$stage/server/mongo"
    # The Python runtime depends only on the dependency lock (it holds the hash of every bundled wheel): an update that
    # did not change it keeps the existing runtime instead of reinstalling it.
    local lock_hash old_venv=
    lock_hash=$(sha256sum < /mnt/mod-builder/requirements.lock | cut -d' ' -f1)
    old_venv=$(readlink -f -- "$app/.venv" 2>/dev/null || true)
    # Only a runtime kept under venvs/ is reusable (one inside the old app folder goes away with it), and verify_runtime
    # may call die (exit), so it runs in a subshell.
    if [[ $old_venv == "$base"/venvs/* && -x $old_venv/bin/python && $(cat "$old_venv/.runtime-lock" 2>/dev/null) == "$lock_hash" ]] \
        && (verify_runtime "$stage/server" "$old_venv") >/dev/null 2>&1; then
        phase 'Reusing Python runtime' running
        ln -s "$old_venv" "$stage/server/.venv"
    else
        phase 'Installing Python packages' running
        mkdir -p "$base/venvs"
        new_venv=$(mktemp -d "$base/venvs/runtime.XXXXXXXX")
        if ! (install_python_runtime "$new_venv" && verify_runtime "$stage/server" "$new_venv"); then
            die 'Could not install the bundled Python packages.'
        fi
        printf '%s\n' "$lock_hash" > "$new_venv/.runtime-lock"
        ln -s "$new_venv" "$stage/server/.venv"
    fi
    phase 'Dependencies installed'
    phase 'Runtime verified'
    if [[ -e $app || -L $app ]]; then
        replaced_app=$(mktemp -d "$base/.replaced.XXXXXXXX")
        rmdir "$replaced_app"
        mv -T "$app" "$replaced_app"
    fi
    mv -T "$stage/server" "$app"
    new_venv=
    [[ -z $replaced_app ]] || rm -rf -- "$replaced_app"
    replaced_app=
    cleanup_runtime_venvs "$app/.venv"
    phase 'Setup complete'
)

enable_client_debug() {
    "$app/.venv/bin/python" - "$1" <<'PY'
import json, sys
path = sys.argv[1]
with open(path, encoding='utf-8-sig') as source:
    config = json.load(source)
config.setdefault('Client', {})['Debug'] = True
with open(path, 'w', encoding='utf-8', newline='\n') as target:
    json.dump(config, target, indent=2)
PY
}

wait_until_stopped() {
    local pid=$1 deadline=$((SECONDS + $2))
    while process_alive "$pid"; do
        (( SECONDS < deadline )) || return 1
        sleep .2
    done
    wait "$pid" || true
}

stop_child() {
    local name=$1 pid=$2
    [[ -n $pid ]] || return 0
    if process_alive "$pid"; then
        kill -TERM "$pid" 2>/dev/null || true
        if ! wait_until_stopped "$pid" 5; then
            kill -KILL "$pid" 2>/dev/null || true
            wait_until_stopped "$pid" 2 || printf 'Could not stop %s (PID %s)\n' "$name" "$pid" >&2
        fi
    else
        wait "$pid" || true
    fi
}

guest_start() {
    control=/mnt/infinite-loop-control
    logs=/mnt/infinite-loop-logs
    [[ -d $logs ]] || logs=$base
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'Already running.'
    [[ -f $app/AscNet.dll ]] || die 'Run install first.'
    verify_runtime "$app"
    # The one database folder: install and update never create, move or delete it, so a reinstall keeps the data.
    mkdir -p "$base/db"
    if [[ -e $control/stop ]]; then unlink "$control/stop"; fi
    for port in 27017 8080 2335 18084; do
        if listening "$port"; then die "Port $port is already in use."; fi
    done

    fifo=$(mktemp -d "$base/.run.XXXXXXXX")
    mkfifo -m 600 "$fifo/commands"
    exec 3<> "$fifo/commands"
    db_pid= game_pid= relay_pid=
    cleanup() {
        local result=$?
        trap - EXIT INT TERM HUP
        trap '' INT TERM HUP
        if [[ -n $game_pid ]] && process_alive "$game_pid"; then
            timeout 1 bash -c 'printf "shutdown\n"' >&3 || true
            wait_until_stopped "$game_pid" 5 || true
        fi
        stop_child AscNet "$game_pid"
        stop_child MongoDB "$db_pid"
        stop_child Relay "$relay_pid"
        exec 3>&-
        rm -f -- "$fifo/commands" "$control/stop" || true
        rmdir "$fifo" || true
        exit "$result"
    }
    trap cleanup EXIT
    trap 'exit 0' INT TERM HUP

    phase 'Starting MongoDB' running
    "$app/mongo/usr/bin/mongod" --bind_ip 127.0.0.1 --port 27017 \
        --dbpath "$base/db" --nounixsocket 3>&- 8>&- 9>&- > "$logs/mongodb.log" 2>&1 &
    db_pid=$!
    for _ in {1..20}; do
        if listening 27017; then break; fi
        process_alive "$db_pid" || service_exited MongoDB "$db_pid"
        sleep 1
    done
    listening 27017 || die "MongoDB did not start. See $logs/mongodb.log."
    phase 'MongoDB online'
    phase 'Starting relay' running
    "$app/.venv/bin/mitmdump" --quiet --mode regular --listen-host 127.0.0.1 --listen-port 18084 \
        --ignore-hosts '.*' --scripts "$app/relay.py" 3>&- 8>&- 9>&- > "$logs/relay.log" 2>&1 &
    relay_pid=$!
    for _ in {1..20}; do
        if listening 18084; then break; fi
        process_alive "$relay_pid" || service_exited Relay "$relay_pid"
        sleep 1
    done
    listening 18084 || die "Relay did not start. See $logs/relay.log."
    phase 'Relay online'
    export DOTNET_ROLL_FORWARD=Major ASCNET_GAME_BIND_ADDRESS=127.0.0.1 ASCNET_MANAGED_STDIN=1
    export ASCNET_GATE_FALLBACK_USERNAME='player' ASCNET_ANDROID_LOCAL_MODE=1 ASCNET_PUBLIC_HTTP_ORIGIN=http://127.0.0.1:8080
    enable_client_debug "$app/Configs/config.json"
    cd "$app"
    phase 'Starting AscNet' running
    dotnet ./AscNet.dll --urls http://127.0.0.1:8080 <&3 3>&- 8>&- 9>&- &
    game_pid=$!
    for _ in {1..30}; do
        if listening 8080 && listening 2335; then break; fi
        process_alive "$game_pid" || service_exited AscNet "$game_pid"
        sleep 1
    done
    listening 8080 && listening 2335 || die 'AscNet did not start. See start-cradle.log.'
    phase 'AscNet online'
    local tick=0
    while [[ ! -e $control/stop ]]; do
        for service in "MongoDB:$db_pid:27017" "Relay:$relay_pid:18084" "AscNet:$game_pid:8080"; do
            IFS=: read -r name pid port <<< "$service"
            process_alive "$pid" || service_exited "$name" "$pid"
            # Each port check is a connection the server logs, so check them every 10 seconds, not every half second.
            (( tick % 20 )) || listening "$port" || die "$name port $port stopped listening."
        done
        (( tick % 20 )) || listening 2335 || die 'AscNet port 2335 stopped listening.'
        tick=$((tick + 1))
        sleep .5
    done
}

guest_relay_only() (
    local target=$1 relay_pid
    control=/mnt/infinite-loop-control
    logs=/mnt/infinite-loop-logs
    [[ -d $logs ]] || logs=$base
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'Already running.'
    [[ -f $app/relay.py && -x $app/.venv/bin/mitmdump ]] || die 'Run install first.'
    if [[ -n $target ]]; then
        [[ $target =~ ^https?://[A-Za-z0-9.-]+(:[0-9]{1,5})?$ ]] || die 'The public server address must look like http://host:port.'
    fi
    if [[ -e $control/stop ]]; then unlink "$control/stop"; fi
    listening 18084 && die 'Port 18084 is already in use.'
    CRADLE_PUBLIC_SERVER=$target "$app/.venv/bin/mitmdump" --quiet --mode regular --listen-host 127.0.0.1 --listen-port 18084 \
        --ignore-hosts '.*' --scripts "$app/relay.py" 3>&- 8>&- 9>&- > "$logs/relay.log" 2>&1 &
    relay_pid=$!
    for _ in {1..20}; do
        if listening 18084; then break; fi
        process_alive "$relay_pid" || service_exited Relay "$relay_pid"
        sleep 1
    done
    listening 18084 || die "Relay did not start. See $logs/relay.log."
    phase 'Relay online'
    while [[ ! -e $control/stop ]]; do
        process_alive "$relay_pid" || service_exited Relay "$relay_pid"
        sleep .5
    done
    kill "$relay_pid" 2>/dev/null || true
    wait "$relay_pid" 2>/dev/null || true
)

if [[ ${1:-} == --guest ]]; then
    shift
    base="$HOME/.local/share/infinite-loop"
    app="$base/server"
    case "$1" in
        install) shift; guest_install "$@" ;;
        packages) install_guest_packages ;;
        start) guest_start ;;
        relay-only) guest_relay_only "${2:-}" ;;
        *) die 'Unknown container command.' ;;
    esac
    exit
fi

distro=infinite-loop
termux_dir="$HOME/.local/share/infinite-loop"
control="$termux_dir/control"

case ${1:-} in
    install|start)
        command -v flock >/dev/null || pkg install -y util-linux
        lock="$HOME/.cache/infinite-loop-runtime.lock"
        mkdir -p -- "${lock%/*}"
        if [[ ! /proc/$$/fd/8 -ef $lock ]]; then
            exec 8>"$lock"
        fi
        flock -w 30 8 || die 'Another runtime operation is active.'
        ;;
esac

if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then
    case ${1:-} in
        install|start|relay-only|client-log|mod-probe|mod-install|mod-remove|mod-apply)
            log_name=$1
            [[ $log_name != start ]] || log_name=start-cradle
            share=/sdcard/Download/InfiniteLoop
            mkdir -p "$share" 2>/dev/null || true
            # The log is written under Termux's own home, where writes cannot fail. Shared storage (a FUSE mount) can
            # return I/O errors mid-run; copying to it is best effort and must never stop the command or its pipe.
            mkdir -p "$HOME/.cache/infinite-loop-logs"
            work_log=$HOME/.cache/infinite-loop-logs/$log_name.log
            : > "$work_log"
            publish() { cp -f -- "$work_log" "$share/$1" 2>/dev/null || true; }
            rm -f -- "$share/$log_name.log.tmp" 2>/dev/null || true
            ( while sleep 15; do publish "$log_name.log.tmp"; done ) 8>&- >/dev/null 2>&1 </dev/null &
            syncer=$!
            # The inner run reports its own failure. Without this, the ERR trap would report the pipeline's last command
            # (tee) as the one that failed, whichever side of the pipe really did.
            trap - ERR
            set +e
            INFINITE_LOOP_LOGGED=1 bash "$0" "$@" 2>&1 | tee "$work_log"
            code=${PIPESTATUS[0]}
            set -e
            kill "$syncer" 2>/dev/null || true
            wait "$syncer" 2>/dev/null || true
            rm -f -- "$share/$log_name.log.tmp" 2>/dev/null || true
            if (( code == 0 )) && [[ $log_name != start-cradle ]]; then
                rm -f -- "$work_log" "$share/$log_name.log" 2>/dev/null || true
            else
                publish "$log_name.log"
            fi
            exit "$code"
            ;;
    esac
fi

apply_mods() {
    local package=$1 gm=$2 lua=$3 bundle detect_output
    mkdir -p /sdcard/Download/InfiniteLoop/mod-staging/{source,bundles}
    phase 'Detecting client Lua bundle' running
    if ! detect_output=$(python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
        discover --plain --package "$package"); then
        printf '%s\n' "$detect_output" >&2
        return 1
    fi
    bundle=$detect_output
    if [[ $gm == 0 && $lua == 0 ]]; then
        python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
            remove --package "$package" --bundle "$bundle"
        return
    fi
    for port in 27017 8080 2335 18084; do
        listening "$port" || die 'Start Infinite Loop Server and VPN before applying MODs.'
    done
    phase 'Staging original Lua bundle' running
    python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
        stage --package "$package" --bundle "$bundle"
    phase 'Building selected MODs' running
    proot-distro login "$distro" \
        --bind "$termux_dir/builder:/mnt/mod-builder" \
        --bind "$termux_dir/Mods:/mnt/mods" \
        --bind "/sdcard/Download/InfiniteLoop/mod-staging:/mnt/mod-staging" \
        -- env ASCNET_MOD_GM="$gm" ASCNET_MOD_LUA="$lua" ASCNET_MOD_BUNDLE="$bundle" /bin/bash -lc '
            python=/root/.local/share/infinite-loop/server/.venv/bin/python
            [[ -x $python ]] || { echo "Start the server once before applying MODs." >&2; exit 1; }
            "$python" -c "import UnityPy, Crypto"
            "$python" /mnt/mod-builder/pgr_gm_bundle.py \
                "/mnt/mod-staging/source/$ASCNET_MOD_BUNDLE" \
                "/mnt/mod-staging/bundles/$ASCNET_MOD_BUNDLE" \
                --mods /mnt/mods --gm "$ASCNET_MOD_GM" --lua "$ASCNET_MOD_LUA"
        '
    phase 'Installing selected MODs' running
    python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
        install --package "$package" --bundle "$bundle"
}

case ${1:-} in
    install)
        [[ $# == 2 && -f $2 ]] || die 'Usage: bash setup.sh install <server-arm64.tar.gz>'
        [[ $(uname -m) == aarch64 ]] || die 'Install requires an ARM64 device.'
        command -v pkg >/dev/null || die 'Run this in Termux.'
        [[ -f $script_dir/runtime/modctl.py && -f $script_dir/runtime/rish/rish \
            && -f $script_dir/runtime/rish/rish_shizuku.dex && -f $script_dir/runtime/moddetect-aarch64 \
            && -f $script_dir/pgr_gm_bundle.py \
            && -f $script_dir/pgr_bundles.py && -d $script_dir/Mods \
            && -f $script_dir/runtime/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl \
            && -s $script_dir/runtime/debs/Packages && -s $script_dir/runtime/debs/install-roots.txt \
            && -f $script_dir/runtime/requirements.lock ]] \
            || die 'Android runtime files are missing.'
        mkdir -p "$control" "$termux_dir/runtime" "$termux_dir/rish" "$termux_dir/builder/wheels" \
            /sdcard/Download/InfiniteLoop
        if [[ $(realpath -- "$0") != "$(realpath -m -- "$termux_dir/setup.sh")" ]]; then
            install -m 0700 "$0" "$termux_dir/setup.sh"
        fi
        install -m 0700 "$script_dir/runtime/modctl.py" "$termux_dir/runtime/modctl.py"
        install -m 0700 "$script_dir/runtime/moddetect-aarch64" "$termux_dir/runtime/moddetect-aarch64"
        install -m 0700 "$script_dir/runtime/rish/rish" "$termux_dir/rish/rish"
        install -m 0600 "$script_dir/runtime/rish/rish_shizuku.dex" "$termux_dir/rish/rish_shizuku.dex"
        install -m 0600 "$script_dir/runtime/rish/LICENSE" "$termux_dir/rish/LICENSE"
        install -m 0700 "$script_dir/pgr_gm_bundle.py" "$termux_dir/builder/pgr_gm_bundle.py"
        install -m 0600 "$script_dir/pgr_bundles.py" "$termux_dir/builder/pgr_bundles.py"
        # The whole wheelhouse, replaced rather than merged so no stale wheel from an older release is left behind.
        rm -rf -- "$termux_dir/builder/wheels"
        mkdir -p "$termux_dir/builder/wheels"
        install -m 0600 "$script_dir"/runtime/wheels/*.whl "$termux_dir/builder/wheels/"
        install -m 0600 "$script_dir/runtime/wheels/UnityPy-LICENSE" "$termux_dir/builder/wheels/UnityPy-LICENSE"
        install -m 0600 "$script_dir/runtime/requirements.lock" "$termux_dir/builder/requirements.lock"
        mkdir -p "$termux_dir/Mods"
        for managed_mod in core gm-menu ascnet-menu; do
            if [[ -d $script_dir/Mods/$managed_mod ]]; then
                rm -rf -- "$termux_dir/Mods/$managed_mod"
                mkdir -p "$termux_dir/Mods/$managed_mod"
                cp -R "$script_dir/Mods/$managed_mod/." "$termux_dir/Mods/$managed_mod/"
            fi
        done
        phase 'Preparing Termux' running
        use_official_termux_repo
        # The MOD tools run on Termux's own Python.
        for tool in proot-distro:proot-distro python3:python; do
            command -v "${tool%%:*}" >/dev/null && continue
            mirror=$(termux_mirror)
            [[ -z $mirror ]] || need_network 'Termux packages' "$mirror"
            pkg install -y "${tool##*:}"
        done
        ensure_distro
        payload=$(realpath -- "$2")
        proot-distro login "$distro" \
            --bind "$payload:/tmp/server-arm64.tar.gz" \
            --bind "$termux_dir/builder:/mnt/mod-builder" \
            --bind "$script_dir/runtime/debs:/mnt/guest-debs" \
            -- /bin/bash -s -- --guest install /tmp/server-arm64.tar.gz < "$0" 8>&-
        ;;
    start)
        command -v proot-distro >/dev/null || die 'Run install first.'
        mkdir -p "$control" /sdcard/Download/InfiniteLoop
        proot-distro login "$distro" --bind "$control:/mnt/infinite-loop-control" \
            --bind /sdcard/Download/InfiniteLoop:/mnt/infinite-loop-logs \
            -- /bin/bash -s -- --guest start < "$0" 8>&-
        ;;
    relay-only)
        [[ $# -le 2 ]] || die 'Usage: bash setup.sh relay-only [http://host:port]'
        command -v proot-distro >/dev/null || die 'Run install first.'
        mkdir -p "$control" /sdcard/Download/InfiniteLoop
        proot-distro login "$distro" --bind "$control:/mnt/infinite-loop-control" \
            --bind /sdcard/Download/InfiniteLoop:/mnt/infinite-loop-logs \
            -- /bin/bash -s -- --guest relay-only "${2:-}" < "$0" 8>&-
        ;;
    stop)
        [[ -d $control ]] || die 'Run install first.'
        : > "$control/stop"
        ;;
    status)
        failed=0
        for port in 27017 8080 2335 18084; do
            if listening "$port"; then
                printf '127.0.0.1:%s online\n' "$port"
            else
                printf '127.0.0.1:%s offline\n' "$port"
                failed=1
            fi
        done
        exit "$failed"
        ;;
    mod-probe)
        [[ $# == 2 ]] || die 'Usage: bash setup.sh mod-probe <package>'
        mkdir -p /sdcard/Download/InfiniteLoop
        python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
            probe --package "$2"
        ;;
    client-log)
        [[ $# == 2 ]] || die 'Usage: bash setup.sh client-log <package>'
        mkdir -p /sdcard/Download/InfiniteLoop
        python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
            logcat --package "$2"
        ;;
    mod-install|mod-remove)
        [[ $# == 2 || $# == 3 ]] || die "Usage: bash setup.sh ${1} <package> [bundle-name]"
        mkdir -p /sdcard/Download/InfiniteLoop
        action=${1#mod-}
        bundle_args=()
        [[ $# == 3 ]] && bundle_args=(--bundle "$3")
        python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
            "$action" --package "$2" "${bundle_args[@]}"
        ;;
    mod-apply)
        [[ $# == 4 && $3 =~ ^[01]$ && $4 =~ ^[01]$ ]] \
            || die 'Usage: bash setup.sh mod-apply <package> <gm:0|1> <lua:0|1>'
        apply_mods "$2" "$3" "$4"
        ;;
    shizuku-status)
        # "running": rish reaches Shizuku. "stopped": Shizuku says its server is not running.
        # "unknown": anything else, such as Termux not being allowed in Shizuku. Always exits 0.
        if [[ ! -x $termux_dir/rish/rish ]]; then
            echo stopped
        elif output=$(RISH_APPLICATION_ID=com.termux timeout 20 "$termux_dir/rish/rish" -c true 2>&1); then
            echo running
        elif [[ $output == *"Server is not running"* ]]; then
            echo stopped
        else
            echo unknown
        fi
        ;;
    *) die 'Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|status|mod-probe <package>|mod-install|mod-remove <package> [bundle-name]|mod-apply <package> <gm:0|1> <lua:0|1>|shizuku-status}' ;;
esac
