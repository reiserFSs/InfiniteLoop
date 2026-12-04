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
    state=$(ps -o stat= -p "$1" 2>/dev/null | awk '{print $1}')
    [[ -n $state && $state != Z* ]]
}
service_exited() {
    local name=$1 pid=$2 code=0
    wait "$pid" || code=$?
    die "$name exited unexpectedly (exit $code)."
}
phase() { current_phase=$1; printf 'phase=%s status=%s\n' "$1" "${2:-ok}"; }
trap 'code=$?; failure "$code" "$LINENO" "$BASH_COMMAND"' ERR
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)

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
    "$venv/bin/python" -m pip install --progress-bar off --require-hashes -r /mnt/mod-builder/requirements.lock
}

verify_runtime() {
    local target=$1 venv=${2:-$1/.venv}
    [[ -s $target/AscNet.dll && -f $target/relay.py && -d $target/Configs && -d $target/table ]] \
        || die 'Server runtime is incomplete.'
    [[ -x $target/mongo/usr/bin/mongod ]] || die 'MongoDB runtime is missing.'
    "$target/mongo/usr/bin/mongod" --version >/dev/null
    "$venv/bin/python" -c 'import platform, sys, importlib.metadata; import Crypto, UnityPy, mitmproxy; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"; assert importlib.metadata.version("UnityPy") == "1.25.2", "Incorrect UnityPy version"'
    "$venv/bin/python" -m pip check
    dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 10\.' || die '.NET 10 ASP.NET runtime is missing.'
}

guest_install() {
    local payload=$1 stage= new_venv= replaced_app=
    mkdir -p "$base"
    # An update finds these already installed: skip apt, which is slow in proot and needs the network.
    if dpkg -s curl ca-certificates gnupg aspnetcore-runtime-10.0 python3 python3-venv >/dev/null 2>&1; then
        phase 'System packages already installed' running
    else
        phase 'Updating package lists' running
        apt-get -o Acquire::Retries=3 update
        phase 'Installing system packages' running
        DEBIAN_FRONTEND=noninteractive apt-get -o Acquire::Retries=3 install -y --no-install-recommends \
            curl ca-certificates gnupg aspnetcore-runtime-10.0 python3 python3-venv
    fi
    stage=$(mktemp -d "$base/.setup.XXXXXXXX")
    cleanup_guest_install() {
        local code=$?
        set +e
        [[ -z $new_venv ]] || rm -rf -- "$new_venv"
        if [[ -n $replaced_app && -e $replaced_app && ! -e $app ]]; then
            mv -T "$replaced_app" "$app"
        fi
        [[ -z $stage ]] || rm -rf -- "$stage"
        return "$code"
    }
    trap cleanup_guest_install EXIT

    if [[ -x $app/mongo/usr/bin/mongod ]]; then
        cp -a "$app/mongo" "$stage/mongo"
    else
        curl --retry 3 --retry-all-errors -fsSL https://pgp.mongodb.com/server-7.0.asc \
            | gpg --batch --dearmor > "$stage/mongodb-7.gpg"
        install -m 0644 "$stage/mongodb-7.gpg" /usr/share/keyrings/infinite-loop-mongodb-7.gpg
        printf '%s\n' 'deb [arch=arm64 signed-by=/usr/share/keyrings/infinite-loop-mongodb-7.gpg] https://repo.mongodb.org/apt/ubuntu jammy/mongodb-org/7.0 multiverse' \
            > /etc/apt/sources.list.d/infinite-loop-mongodb-7.list
        apt-get -o Acquire::Retries=3 update

        local version deb dependencies
        version=$(apt-cache policy mongodb-org-server | awk '/Candidate:/ { print $2 }')
        [[ $version == 7.0.* ]] || die 'MongoDB 7 package unavailable.'
        (cd "$stage" && apt-get download "mongodb-org-server=$version")
        local -a packages=("$stage"/mongodb-org-server_*_arm64.deb)
        deb=${packages[0]}
        [[ -f $deb ]] || die 'MongoDB ARM64 package missing.'
        dependencies=$(dpkg-deb -f "$deb" Depends)
        if [[ -n $dependencies ]]; then
            DEBIAN_FRONTEND=noninteractive apt-get satisfy -y "$dependencies"
        fi
        dpkg-deb -x "$deb" "$stage/mongo"
    fi
    mkdir "$stage/server"
    tar -xzf "$payload" --no-same-owner -C "$stage/server"
    [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table ]] \
        || die 'Server build is incomplete.'
    mv "$stage/mongo" "$stage/server/mongo"
    # The Python runtime depends only on the dependency lock and the bundled wheel: an update that did not change them
    # keeps the existing one instead of downloading everything again (minutes on a slow connection).
    local lock_hash old_venv=
    lock_hash=$(cat /mnt/mod-builder/requirements.lock /mnt/mod-builder/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl | sha256sum | cut -d' ' -f1)
    old_venv=$(readlink -f -- "$app/.venv" 2>/dev/null || true)
    # Only a runtime kept under venvs/ is reusable (one inside the old app folder goes away with it), and verify_runtime
    # may call die (exit), so it runs in a subshell.
    if [[ $old_venv == "$base"/venvs/* && -x $old_venv/bin/python && $(cat "$old_venv/.runtime-lock" 2>/dev/null) == "$lock_hash" ]] \
        && (verify_runtime "$stage/server" "$old_venv") >/dev/null 2>&1; then
        phase 'Reusing Python runtime' running
        ln -s "$old_venv" "$stage/server/.venv"
    else
        phase 'Building Python runtime' running
        mkdir -p "$base/venvs"
        new_venv=$(mktemp -d "$base/venvs/runtime.XXXXXXXX")
        if ! (install_python_runtime "$new_venv" && verify_runtime "$stage/server" "$new_venv"); then
            die 'Could not build the Python runtime.'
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
    [[ -z $replaced_app ]] || rm -rf -- "$replaced_app"
    replaced_app=
    new_venv=
    cleanup_runtime_venvs "$app/.venv"
    phase 'Setup complete'
}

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

guest_start() {
    control=/mnt/infinite-loop-control
    logs=/mnt/infinite-loop-logs
    [[ -d $logs ]] || logs=$base
    [[ -f $app/AscNet.dll ]] || die 'Run install first.'
    verify_runtime "$app"
    mkdir -p "$base/db"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'Already running.'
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
        if [[ -n $game_pid ]] && kill -0 "$game_pid" 2>/dev/null; then
            printf 'shutdown\n' >&3
            wait "$game_pid" || true
        fi
        if [[ -n $db_pid ]]; then
            kill -TERM "$db_pid" 2>/dev/null || true
            wait "$db_pid" || true
        fi
        if [[ -n $relay_pid ]]; then
            kill -TERM "$relay_pid" 2>/dev/null || true
            wait "$relay_pid" || true
        fi
        exec 3>&-
        unlink "$fifo/commands"
        rmdir "$fifo"
        if [[ -e $control/stop ]]; then unlink "$control/stop"; fi
    }
    trap cleanup EXIT
    trap 'exit 0' INT TERM HUP

    phase 'Starting MongoDB' running
    "$app/mongo/usr/bin/mongod" --bind_ip 127.0.0.1 --port 27017 \
        --dbpath "$base/db" --nounixsocket 3>&- 9>&- > "$logs/mongodb.log" 2>&1 &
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
        --ignore-hosts '.*' --scripts "$app/relay.py" 3>&- 9>&- > "$logs/relay.log" 2>&1 &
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
    dotnet ./AscNet.dll --urls http://127.0.0.1:8080 <&3 3>&- 9>&- &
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

if [[ ${1:-} == --guest ]]; then
    shift
    base="$HOME/.local/share/infinite-loop"
    app="$base/server"
    case "$1" in
        install) shift; guest_install "$@" ;;
        start) guest_start ;;
        *) die 'Unknown container command.' ;;
    esac
    exit
fi

distro=infinite-loop
termux_dir="$HOME/.local/share/infinite-loop"
control="$termux_dir/control"

if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then
    case ${1:-} in
        install|start|client-log|mod-probe|mod-install|mod-remove|mod-apply)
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
            ( while sleep 3; do publish "$log_name.log.tmp"; done ) >/dev/null 2>&1 </dev/null &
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
    for port in 27017 8080 2335 18084; do
        listening "$port" || die 'Start Infinite Loop Server and VPN before applying MODs.'
    done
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
        install -m 0600 "$script_dir/runtime/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl" \
            "$termux_dir/builder/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl"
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
        command -v proot-distro >/dev/null || pkg install -y proot-distro
        ensure_distro
        payload=$(realpath -- "$2")
        proot-distro login "$distro" \
            --bind "$payload:/tmp/server-arm64.tar.gz" \
            --bind "$termux_dir/builder:/mnt/mod-builder" \
            -- /bin/bash -s -- --guest install /tmp/server-arm64.tar.gz < "$0"
        ;;
    start)
        command -v proot-distro >/dev/null || die 'Run install first.'
        mkdir -p "$control" /sdcard/Download/InfiniteLoop
        proot-distro login "$distro" --bind "$control:/mnt/infinite-loop-control" \
            --bind /sdcard/Download/InfiniteLoop:/mnt/infinite-loop-logs \
            -- /bin/bash -s -- --guest start < "$0"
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
    *) die 'Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|status|mod-probe <package>|mod-install|mod-remove <package> [bundle-name]|mod-apply <package> <gm:0|1> <lua:0|1>}' ;;
esac
