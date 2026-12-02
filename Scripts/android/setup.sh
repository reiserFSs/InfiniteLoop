#!/usr/bin/env bash
set -Eeuo pipefail

die() { printf '%s\n' "$*" >&2; exit 1; }
listening() { timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1" 2>/dev/null; }
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)

guest_install() {
    local payload=$1
    [[ ! -e "$app" ]] || die 'Already installed.'
    mkdir -p "$base"
    stage=$(mktemp -d "$base/.setup.XXXXXXXX")
    trap 'rm -rf -- "$stage"' EXIT

    apt-get update
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        curl ca-certificates gnupg aspnetcore-runtime-10.0 python3 python3-venv
    curl -fsSL https://pgp.mongodb.com/server-7.0.asc | gpg --batch --dearmor > "$stage/mongodb-7.gpg"
    install -m 0644 "$stage/mongodb-7.gpg" /usr/share/keyrings/infinite-loop-mongodb-7.gpg
    printf '%s\n' 'deb [arch=arm64 signed-by=/usr/share/keyrings/infinite-loop-mongodb-7.gpg] https://repo.mongodb.org/apt/ubuntu jammy/mongodb-org/7.0 multiverse' \
        > /etc/apt/sources.list.d/infinite-loop-mongodb-7.list
    apt-get update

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
    "$stage/mongo/usr/bin/mongod" --version >/dev/null

    mkdir "$stage/server"
    tar -xzf "$payload" --no-same-owner -C "$stage/server"
    [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table ]] \
        || die 'Server build is incomplete.'
    mv "$stage/mongo" "$stage/server/mongo"
    mv -T "$stage/server" "$app"
    echo 'Installed.'
}

guest_start() {
    local control=/mnt/infinite-loop-control
    [[ -f $app/AscNet.dll ]] || die 'Run install first.'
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

    "$app/mongo/usr/bin/mongod" --bind_ip 127.0.0.1 --port 27017 \
        --dbpath "$base/db" --nounixsocket 3>&- 9>&- >> "$base/mongodb.log" 2>&1 &
    db_pid=$!
    for _ in {1..20}; do
        if listening 27017; then break; fi
        kill -0 "$db_pid" 2>/dev/null || break
        sleep 1
    done
    listening 27017 || die "MongoDB did not start. See $base/mongodb.log."
    if [[ ! -x $app/.venv/bin/mitmdump ]]; then
        python3 -m venv "$app/.venv"
        "$app/.venv/bin/python" -m pip install --upgrade pip
        "$app/.venv/bin/python" -m pip install mitmproxy
    fi
    "$app/.venv/bin/mitmdump" --quiet --mode regular --listen-host 127.0.0.1 --listen-port 18084 \
        --ignore-hosts '.*' --scripts "$app/relay.py" 3>&- 9>&- >> "$base/relay.log" 2>&1 &
    relay_pid=$!
    for _ in {1..20}; do
        if listening 18084; then break; fi
        kill -0 "$relay_pid" 2>/dev/null || break
        sleep 1
    done
    listening 18084 || die "Relay did not start. See $base/relay.log."
    export DOTNET_ROLL_FORWARD=Major ASCNET_GAME_BIND_ADDRESS=127.0.0.1 ASCNET_MANAGED_STDIN=1
    export ASCNET_GATE_FALLBACK_USERNAME='infinite-loop' ASCNET_PUBLIC_HTTP_ORIGIN=http://127.0.0.1:8080
    cd "$app"
    dotnet ./AscNet.dll --urls http://127.0.0.1:8080 <&3 3>&- 9>&- &
    game_pid=$!
    while kill -0 "$game_pid" 2>/dev/null && [[ ! -e $control/stop ]]; do sleep .5; done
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
case ${1:-} in
    install)
        [[ $# == 2 && -f $2 ]] || die 'Usage: bash setup.sh install <server-arm64.tar.gz>'
        [[ $(uname -m) == aarch64 ]] || die 'Install requires an ARM64 device.'
        command -v pkg >/dev/null || die 'Run this in Termux.'
        [[ -f $script_dir/runtime/modctl.py && -f $script_dir/runtime/rish/rish \
            && -f $script_dir/runtime/rish/rish_shizuku.dex ]] || die 'Android runtime files are missing.'
        command -v proot-distro >/dev/null || pkg install -y proot-distro
        if ! proot-distro login "$distro" -- /usr/bin/true 2>/dev/null; then
            proot-distro install ubuntu:24.04 --name "$distro"
        fi
        payload=$(realpath -- "$2")
        proot-distro login "$distro" --bind "$payload:/tmp/server-arm64.tar.gz" \
            -- /bin/bash -s -- --guest install /tmp/server-arm64.tar.gz < "$0"
        mkdir -p "$control"
        install -m 0700 "$0" "$termux_dir/setup.sh"
        mkdir -p "$termux_dir/runtime" "$termux_dir/rish"
        install -m 0700 "$script_dir/runtime/modctl.py" "$termux_dir/runtime/modctl.py"
        install -m 0700 "$script_dir/runtime/rish/rish" "$termux_dir/rish/rish"
        install -m 0600 "$script_dir/runtime/rish/rish_shizuku.dex" "$termux_dir/rish/rish_shizuku.dex"
        install -m 0600 "$script_dir/runtime/rish/LICENSE" "$termux_dir/rish/LICENSE"
        ;;
    start)
        command -v proot-distro >/dev/null || die 'Run install first.'
        mkdir -p "$control" /sdcard/Download/InfiniteLoop
        proot-distro login "$distro" --bind "$control:/mnt/infinite-loop-control" \
            -- /bin/bash -s -- --guest start < "$0" >> /sdcard/Download/InfiniteLoop/start-cradle.log 2>&1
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
            probe --package "$2" | tee /sdcard/Download/InfiniteLoop/mod-probe.log
        ;;
    mod-install|mod-remove)
        [[ $# == 2 ]] || die "Usage: bash setup.sh ${1} <package>"
        mkdir -p /sdcard/Download/InfiniteLoop
        action=${1#mod-}
        python3 "$termux_dir/runtime/modctl.py" --rish "$termux_dir/rish/rish" \
            "$action" --package "$2" | tee "/sdcard/Download/InfiniteLoop/${1}.log"
        ;;
    *) die 'Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|status|mod-probe|mod-install|mod-remove <package>}' ;;
esac
