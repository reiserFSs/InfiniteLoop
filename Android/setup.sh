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

install_python_runtime() {
    local venv=$1
    python3 -c 'import platform, sys; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"'
    [[ -s /mnt/mod-builder/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl ]] || die 'UnityPy ARM64 wheel is missing.'
    [[ -s /mnt/mod-builder/requirements.lock ]] || die 'Python dependency lock is missing.'
    python3 -m venv "$venv" || die "Could not create the Python environment."
    # Every wheel is in the release: nothing is downloaded, so this works where the guest cannot resolve names.
    "$venv/bin/python" -m pip install --disable-pip-version-check --no-index --find-links /mnt/mod-builder/wheels \
        --progress-bar off --require-hashes -r /mnt/mod-builder/requirements.lock
}

verify_runtime() {
    local target=$1 venv=${2:-$1/.venv}
    [[ -s $target/AscNet.dll && -f $target/relay.py && -d $target/Configs && -d $target/table ]] \
        || die 'Server runtime is incomplete.'
    [[ -x $target/mongo/usr/bin/mongod ]] || die 'MongoDB runtime is missing.'
    "$target/mongo/usr/bin/mongod" --version >/dev/null || die "MongoDB cannot run."
    "$venv/bin/python" -c 'import platform, sys, importlib.metadata; import Crypto, UnityPy, mitmproxy; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"; assert importlib.metadata.version("UnityPy") == "1.25.2", "Incorrect UnityPy version"' \
        || die "Python runtime verification failed."
    "$venv/bin/python" -m pip check || die "Python dependencies are incomplete."
    dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 8\.' || die '.NET 8 ASP.NET runtime is missing.'
}

# The .NET runtime, Python with venv and MongoDB's libraries come from the release (runtime/debs, bound at /mnt/guest-debs),
# installed through a local apt repository: apt never talks to the network, so nothing depends on the guest's DNS.
install_guest_packages() (
    local check_only=${1:-0} repo=/mnt/guest-debs state rows name version file installed verification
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
        (( ! check_only )) || return 42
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
            || [[ -n $(awk '$1 == "missing" && $2 ~ "^/usr/share/(doc|man)(/|$)" { next } $2 != "c" { print }' <<< "$verification") ]]; then
            repairs+=("$repo/$file")
        fi
    done <<< "$rows"
    if (( ${#repairs[@]} )); then
        (( ! check_only )) || return 42
        phase 'Installing system packages' running
        apt-get "${apt[@]}" update
        DEBIAN_FRONTEND=noninteractive apt-get "${apt[@]}" install -y --reinstall --allow-downgrades --no-install-recommends "${repairs[@]}"
        while IFS=$'\t' read -r name version file; do
            [[ $(dpkg-query -W -f='${Status} ${Version}' "$name") == "install ok installed $version" ]] \
                || die "Package was not installed at the release version: $name"
            verification=$(dpkg --verify "$name") || die "Package verification failed: $name: $verification"
            verification=$(awk '$1 == "missing" && $2 ~ "^/usr/share/(doc|man)(/|$)" { next } $2 != "c" { print }' <<< "$verification")
            [[ -z $verification ]] || die "Package verification failed: $name: $verification"
        done <<< "$rows"
    else
        phase 'System packages already installed' running
    fi
)

guest_install() (
    local payload=$1 previous=$2 stage new_venv=
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'The server is running or being installed.'
    stage=/mnt/infinite-loop-stage
    cleanup_guest_install() {
        local code=$?
        if (( code != 0 )) && [[ -n $new_venv ]]; then rm -rf -- "$new_venv"; fi
        exit "$code"
    }
    trap cleanup_guest_install EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM
    trap 'exit 129' HUP
    install_guest_packages "${3:-0}"

    local mongo deb expected version
    # `setup.sh install` has normally unpacked the server and MongoDB already, from Termux and not under proot (which
    # traces every system call): the marker says so. Otherwise they are unpacked here.
    if [[ -e $stage/.unpacked && -s $stage/server/AscNet.dll ]]; then
        rm -f -- "$stage/.unpacked"
    else
        rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"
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
    fi
    # The Python runtime depends only on the dependency lock (it holds the hash of every bundled wheel): an update that
    # did not change it keeps the existing runtime instead of reinstalling it.
    local lock_hash old_venv=
    lock_hash=$(sha256sum < /mnt/mod-builder/requirements.lock | cut -d' ' -f1)
    old_venv=$(readlink -f -- "$previous/.venv" 2>/dev/null || true)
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
    printf '%s\n' verified > "$stage/server/.runtime-verified"

)

enable_client_debug() {
    "$app/.venv/bin/python" - "$1" <<'PY'
import json, os, stat, sys, tempfile
from pathlib import Path

path = Path(sys.argv[1]).resolve()
with open(path, encoding='utf-8-sig') as source:
    config = json.load(source)
client = config.setdefault('Client', {})
if client.get('Debug') is not True:
    client['Debug'] = True
    target = tempfile.NamedTemporaryFile(mode='w', dir=path.parent, encoding='utf-8', newline='\n', delete=False)
    try:
        with target:
            json.dump(config, target, indent=2)
            target.flush()
            os.chmod(target.name, stat.S_IMODE(path.stat().st_mode))
            os.fsync(target.fileno())
        os.replace(target.name, path)
    finally:
        Path(target.name).unlink(missing_ok=True)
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

runtime_control() {
    control=/mnt/infinite-loop-control
    logs=/mnt/infinite-loop-logs
    [[ -d $logs ]] || logs=$base
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    flock -n 9 || die 'Already running.'
    rm -f -- "$control/runtime-state" "$control/account-recovered"
    if [[ -s $app/.runtime-verified ]]; then
        # Verified when it was installed (the imports, pip check and runtime listing take seconds on every start).
        [[ -s $app/AscNet.dll && -f $app/relay.py && -d $app/Configs && -d $app/table && -x $app/mongo/usr/bin/mongod \
            && -x $app/.venv/bin/python ]] || die 'Server runtime is incomplete.'
    else
        verify_runtime "$app"
    fi
}

publish_runtime() {
    local state
    state=$(mktemp "$control/.state.XXXXXXXX")
    printf '%s\n' "$@" > "$state"
    mv -Tf -- "$state" "$control/runtime-state"
}

start_database() {
    local mongod=$app/mongo/usr/bin/mongod
    local passfile=$control/db-password
    if [[ -s $passfile ]]; then
        local credential_bytes
        credential_bytes=$(od -An -v -tx1 "$passfile" | tr -d ' \n') || die 'Could not read the MongoDB credential.'
        if [[ ! $credential_bytes =~ ^(3[0-9]|6[1-6]){64}(0a)*$ ]]; then
            local invalid_credential marker=$control/db-initialized
            rm -f -- "$marker"
            invalid_credential=$(mktemp "$control/.db-password-invalid.XXXXXXXX")
            mv -T -- "$passfile" "$invalid_credential"
            chmod 600 "$invalid_credential"
        fi
    fi
    mkdir -p "$base/db"
    phase 'Starting MongoDB' running
    if [[ ! -s $control/db-initialized || ! -s $passfile ]]; then
        # The initial user is installed over a filesystem socket in Termux's private data directory.
        # Never expose an unauthenticated TCP port while upgrading an existing database.
        local socket=$control/bootstrap.sock
        rm -f -- "$socket"
        if [[ ! -s $passfile ]]; then
            (umask 077; head -c 32 /dev/urandom | od -An -v -tx1 | tr -d ' \n' > "$passfile.tmp")
            mv -T -- "$passfile.tmp" "$passfile"
        fi
        "$mongod" --bind_ip "$socket" --nounixsocket --dbpath "$base/db" 3>&- 8>&- 9>&- > "$logs/mongodb.log" 2>&1 &
        db_pid=$!
        if ! "$app/.venv/bin/python" - "$socket" "$passfile" "$db_pid" <<'MONGO_BOOTSTRAP'
import os
import socket
import struct
import sys
import time
from pathlib import Path

def i32(value):
    return struct.pack("<i", value)

def document(*elements):
    body = b"".join(elements) + b"\0"
    return i32(len(body) + 4) + body

def field(kind, name, value):
    return bytes([kind]) + name.encode() + b"\0" + value

def string(name, value):
    raw = value.encode() + b"\0"
    return field(2, name, i32(len(raw)) + raw)

def command(sock, body):
    message = i32(0) + b"\0" + body
    sock.sendall(struct.pack("<4i", len(message) + 16, 1, 0, 2013) + message)
    source = sock.makefile("rb")
    size, _, _, opcode = struct.unpack("<4i", source.read(16))
    if opcode != 2013 or not 17 <= size <= 1048576:
        raise RuntimeError("Invalid MongoDB bootstrap reply")
    reply = source.read(size - 16)[5:]
    # MongoDB returns ok as a BSON double.
    return b"\x01ok\0" + struct.pack("<d", 1.0) in reply[4:]

password = Path(sys.argv[2]).read_text().strip()
if len(password) != 64 or any(character not in "0123456789abcdef" for character in password):
    raise SystemExit("Invalid Android database credential")
roles = document(string("0", "readWrite"), string("1", "dbAdmin"))
deadline = time.monotonic() + 30

def write_user(operation):
    request = document(string(operation, "cradle_local"), string("pwd", password),
                       field(4, "roles", roles), string("$db", "asc_net"))
    # The socket path can appear before MongoDB starts accepting connections.
    while time.monotonic() < deadline:
        with socket.socket(socket.AF_UNIX) as sock:
            sock.settimeout(15)
            try:
                sock.connect(sys.argv[1])
            except (FileNotFoundError, ConnectionRefusedError):
                pass
            else:
                return command(sock, request)
        try:
            os.kill(int(sys.argv[3]), 0)
        except ProcessLookupError:
            raise SystemExit("MongoDB exited before its private socket was ready")
        time.sleep(0.25)
    raise SystemExit("Timed out waiting for the private MongoDB socket")

# Retrying after an interrupted bootstrap uses the same credential and safely updates an existing user.
if not write_user("updateUser") and not write_user("createUser"):
    raise SystemExit("MongoDB could not configure the Android database user")
MONGO_BOOTSTRAP
        then
            process_alive "$db_pid" || service_exited MongoDB "$db_pid"
            die "MongoDB authentication setup failed. See $logs/mongodb.log."
        fi
        kill -TERM "$db_pid" 2>/dev/null || true
        local stop_deadline=$((SECONDS + 30))
        while process_alive "$db_pid"; do
            (( SECONDS < stop_deadline )) || die 'MongoDB authentication setup did not stop cleanly.'
            sleep .2
        done
        if ! wait "$db_pid"; then
            db_pid=
            die 'MongoDB authentication setup did not stop cleanly.'
        fi
        db_pid=
        rm -f -- "$socket"
        printf "ready\n" > "$control/db-initialized"
    fi
    # One player's data is tiny: the default cache (half the phone's RAM) only invites Android to kill Termux under memory
    # pressure, and the diagnostic data collector is a thread that writes to the flash for nothing.
    "$mongod" --auth --bind_ip 127.0.0.1 --port 27017 --wiredTigerCacheSizeGB 0.25 \
        --setParameter diagnosticDataCollectionEnabled=false \
        --dbpath "$base/db" --nounixsocket 3>&- 8>&- 9>&- > "$logs/mongodb.log" 2>&1 &
    db_pid=$!
    for _ in {1..100}; do
        if listening 27017; then break; fi
        process_alive "$db_pid" || service_exited MongoDB "$db_pid"
        sleep 0.2
    done
    listening 27017 || die "MongoDB did not start. See $logs/mongodb.log."
    phase 'MongoDB online'
}

# The relay does not need MongoDB, so guest_start spawns it first and only waits for it after the database and the account
# check, instead of starting it afterwards. Ports are polled every 0.2 s: a service that is up is noticed at once.
relay_spawn() {
    CRADLE_PUBLIC_SERVER=$1 CRADLE_RELAY_MODE=$2 "$app/.venv/bin/mitmdump" --quiet --mode regular --listen-host 127.0.0.1 --listen-port 18084         --ignore-hosts '.*' --scripts "$app/relay.py" 3>&- 8>&- 9>&- > "$logs/relay.log" 2>&1 &
    relay_pid=$!
}

relay_wait() {
    for _ in {1..100}; do
        if listening 18084; then break; fi
        process_alive "$relay_pid" || service_exited Relay "$relay_pid"
        sleep 0.2
    done
    listening 18084 || die "Relay did not start. See $logs/relay.log."
    process_alive "$relay_pid" || service_exited Relay "$relay_pid"
    phase 'Relay online'
}

relay_start() {
    relay_spawn "$1" "$2"
    relay_wait
}

cleanup_services() {
    local result=$?
    trap - EXIT INT TERM HUP
    trap '' INT TERM HUP
    rm -f -- "$control/runtime-state" || true
    if [[ -n $game_pid ]] && process_alive "$game_pid"; then
        timeout 1 bash -c 'printf "shutdown\n"' >&3 || true
        wait_until_stopped "$game_pid" 5 || true
    fi
    stop_child AscNet "$game_pid"
    stop_child Relay "$relay_pid"
    stop_child MongoDB "$db_pid"
    if [[ -n $fifo ]]; then
        exec 3>&-
        rm -f -- "$fifo/commands" || true
        rmdir "$fifo" || true
    fi
    rm -f -- "$control/stop" || true
    exit "$result"
}

supervise_services() {
    db_pid= game_pid= relay_pid= fifo=
    trap cleanup_services EXIT
    trap 'exit 0' INT TERM HUP
}

guest_start() {
    runtime_control
    [[ ! -e $control/stop ]] || return 0
    for port in 27017 8080 2335 18084; do
        if listening "$port"; then die "Port $port is already in use."; fi
    done
    supervise_services
    fifo=$(mktemp -d "$base/.run.XXXXXXXX")
    mkfifo -m 600 "$fifo/commands"
    exec 3<> "$fifo/commands"
    relay_spawn "" local
    start_database
    export DOTNET_ROLL_FORWARD=Major ASCNET_GAME_BIND_ADDRESS=127.0.0.1 ASCNET_MANAGED_STDIN=1
    export ASCNET_ANDROID_MONGO_PASSWORD_FILE="$control/db-password"
    local deletion_status=0 recovery_deadline=$((SECONDS + 900))
    (cd "$app" && dotnet ./AscNet.dll --android-check-account-deletions) || deletion_status=$?
    if (( deletion_status == 10 )); then
        publish_runtime recovery
        while [[ ! -f $control/account-recovered ]]; do
            [[ ! -e $control/stop ]] || return 0
            (( SECONDS < recovery_deadline )) || die 'Pending account deletion recovery timed out.'
            process_alive "$db_pid" || service_exited MongoDB "$db_pid"
            sleep .5
        done
        (cd "$app" && dotnet ./AscNet.dll --android-check-account-deletions) || die 'Pending account deletion was not completed.'
    elif (( deletion_status != 0 )); then
        die 'Could not check for pending account deletions.'
    fi
    phase 'Starting relay' running
    relay_wait
    export ASCNET_GATE_FALLBACK_USERNAME='player' ASCNET_ANDROID_LOCAL_MODE=1 ASCNET_PUBLIC_HTTP_ORIGIN=http://127.0.0.1:8080
    enable_client_debug "$app/Configs/config.json"
    cd "$app"
    phase 'Starting AscNet' running
    dotnet ./AscNet.dll --urls http://127.0.0.1:8080 <&3 3>&- 8>&- 9>&- &
    game_pid=$!
    for _ in {1..150}; do
        if listening 8080 && listening 2335; then break; fi
        process_alive "$game_pid" || service_exited AscNet "$game_pid"
        sleep 0.2
    done
    listening 8080 && listening 2335 || die 'AscNet did not start. See start-cradle.log.'
    phase 'AscNet online'
    publish_runtime local
    local tick=0
    while [[ ! -e $control/stop ]]; do
        for service in "MongoDB:$db_pid:27017" "Relay:$relay_pid:18084" "AscNet:$game_pid:8080"; do
            IFS=: read -r name pid port <<< "$service"
            # The server idles here for hours. kill -0 is a builtin; process_alive also runs ps (a process of its own, and
            # a slow one under proot) to rule out a zombie, so that stricter check only runs every 5 seconds.
            kill -0 "$pid" 2>/dev/null || service_exited "$name" "$pid"
            (( tick % 10 )) || process_alive "$pid" || service_exited "$name" "$pid"
            # Each port check is a connection the server logs, so check them every 10 seconds, not every half second.
            (( tick % 20 )) || listening "$port" || die "$name port $port stopped listening."
        done
        (( tick % 20 )) || listening 2335 || die 'AscNet port 2335 stopped listening.'
        tick=$((tick + 1))
        sleep .5
    done
}

guest_relay_only() (
    local target=${1%/}
    [[ -n $target ]] || die 'Invalid public server address.'
    runtime_control
    [[ ! -e $control/stop ]] || return 0
    "$app/.venv/bin/python" - "$target" <<'URL_CHECK'
import re
import sys
from ipaddress import IPv6Address
from urllib.parse import urlsplit

try:
    target = sys.argv[1]
    parsed = urlsplit(target)
    assert parsed.scheme in ("http", "https") and parsed.netloc and not parsed.path
    assert not parsed.query and not parsed.fragment and parsed.username is None
    assert re.fullmatch(r"https?://(?:[A-Za-z0-9.-]+|\[[0-9A-Fa-f:.]+\])(?::[0-9]{1,5})?", target)
    assert parsed.port is None or 1 <= parsed.port <= 65535
    if ":" in parsed.hostname:
        IPv6Address(parsed.hostname)
except (AssertionError, ValueError):
    raise SystemExit("Invalid public server address")
URL_CHECK
    listening 18084 && die 'Port 18084 is already in use.'
    supervise_services
    relay_start "$target" remote
    publish_runtime remote "$target"
    local tick=0
    while [[ ! -e $control/stop ]]; do
        kill -0 "$relay_pid" 2>/dev/null || service_exited Relay "$relay_pid"
        (( tick % 10 )) || process_alive "$relay_pid" || service_exited Relay "$relay_pid"
        tick=$((tick + 1))
        sleep .5
    done
)

guest_maintenance() (
    runtime_control
    for port in 27017 8080 2335 18084; do
        if listening "$port"; then die "Port $port is already in use."; fi
    done
    supervise_services
    start_database
    publish_runtime maintenance
    local deadline=$((SECONDS + 900))
    local tick=0
    while [[ ! -e $control/stop ]] && (( SECONDS < deadline )); do
        kill -0 "$db_pid" 2>/dev/null || service_exited MongoDB "$db_pid"
        (( tick % 10 )) || process_alive "$db_pid" || service_exited MongoDB "$db_pid"
        tick=$((tick + 1))
        sleep .5
    done
)

if [[ ${1:-} == --guest ]]; then
    shift
    base="$HOME/.local/share/infinite-loop"
    app=${INFINITE_LOOP_APP:-$base/server}
    case "$1" in
        install) shift; guest_install "$@" ;;
        verify) verify_runtime "$app" ;;
        account-create)
            [[ -s /mnt/infinite-loop-control/db-initialized ]] || die 'Start the local database first.'
            export ASCNET_ANDROID_MONGO_PASSWORD_FILE=/mnt/infinite-loop-control/db-password DOTNET_ROLL_FORWARD=Major
            cd "$app"
            dotnet ./AscNet.dll --android-create-account "${2:-}"
            ;;
        packages-check) install_guest_packages 1 ;;
        prune-python)
            target=$(readlink -f -- "$app/.venv") || exit
            [[ -x $target/bin/python ]] || exit 1
            for old in "$base/venvs"/runtime.*; do
                [[ ! -d $old || $old -ef $target ]] || rm -rf -- "$old"
            done
            ;;
        snapshot-system)
            # dpkg modifies /usr, /etc and /var. Preserve the previous system view as a single generation.
            cp -a /usr /etc /var /mnt/infinite-loop-snapshot/
            ;;
        start) guest_start ;;
        relay-only) guest_relay_only "${2:-}" ;;
        maintenance) guest_maintenance ;;
        *) die 'Unknown container command.' ;;
    esac
    exit
fi

distro=infinite-loop
termux_dir="$HOME/.local/share/infinite-loop"
control="$termux_dir/control"
release="$termux_dir/current"
active=$termux_dir
guest_app=/root/.local/share/infinite-loop/server
release_bind=()
system_bind=()
system_paths=(usr etc var)
bind_system() {
    local directory=$1 name
    for name in "${system_paths[@]}"; do
        system_bind+=(--bind "$directory/$name:/$name")
    done
}
mod_operation_lock() {
    local mod_lock=$1
    command -v flock >/dev/null || die 'MOD operation lock is unavailable.'
    mkdir -p -- "${mod_lock%/*}"
    if [[ ! /proc/$$/fd/6 -ef $mod_lock ]]; then exec 6>"$mod_lock"; fi
    flock -n 6 || die 'Another MOD operation is active.'
}
case ${1:-} in
    install|start|relay-only|maintenance)
        command -v flock >/dev/null || pkg install -y util-linux
        lock="$HOME/.cache/infinite-loop-runtime.lock"
        mkdir -p -- "${lock%/*}"
        if [[ ! /proc/$$/fd/8 -ef $lock ]]; then
            exec 8>"$lock"
        fi
        flock -w 10 8 || die 'Another runtime operation is active.'
        ;;
esac

case ${1:-} in
    mod-probe|mod-install|mod-remove|mod-apply)
        mod_operation_lock "$HOME/.cache/infinite-loop-mod.lock"
        ;;
esac

# MOD commands may run alongside the server. Hold their release files in place while they use them.
case ${1:-} in
    install|mod-probe|mod-install|mod-remove|mod-apply|client-log|shizuku-status|status|account-create)
        if command -v flock >/dev/null; then
            component_lock="$HOME/.cache/infinite-loop-components.lock"
            mkdir -p "${component_lock%/*}"
            if [[ ! /proc/$$/fd/7 -ef $component_lock ]]; then exec 7>"$component_lock"; fi
            mode=-s
            [[ $1 != install ]] || mode=-x
            flock "$mode" -w 10 7 || die 'Another operation is using the runtime files.'
        fi
        ;;
esac

if [[ -d $release/server ]]; then
    active=$release
    guest_app=/mnt/infinite-loop-release/server
    release_bind=(--bind "$active:/mnt/infinite-loop-release")
    if [[ -d $active/system ]]; then
        bind_system "$(realpath "$active/system")"
    fi
fi

if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then
    case ${1:-} in
        install|start|relay-only|maintenance|client-log|mod-probe|mod-install|mod-remove|mod-apply)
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
            # An idle server writes nothing: copying an unchanged log to shared storage every 15 seconds only wears the flash.
            ( while sleep 15; do [[ $work_log -nt $share/$log_name.log.tmp ]] && publish "$log_name.log.tmp"; done ) 6>&- 7>&- 8>&- >/dev/null 2>&1 </dev/null &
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
    local package=$1 gm=$2 lua=$3 gate_mode=${4:-off} gate_origin=${5:-} bundle detect_output gate_region=
    gate_origin=${gate_origin%/}
    case "$package" in
        com.kurogame.haru.hero|com.kurogame.haru.kuro) gate_region=cn ;;
        com.herogame.gplay.punishing.grayraven.tw|com.kurogame.punishing.grayraven.tw) gate_region=tw ;;
        com.herogame.gplay.punishing.grayraven.kr|com.kurogame.punishing.grayraven.kr) gate_region=kr ;;
        com.herogame.gplay.punishing.grayraven.jp|com.kurogame.punishing.grayraven.jp) gate_region=jp ;;
        com.kurogame.gplay.punishing.grayraven.en|com.kurogame.punishing.grayraven.en) gate_region=en ;;
    esac
    mkdir -p /sdcard/Download/InfiniteLoop/mod-staging/{source,bundles}
    phase 'Detecting client Lua bundle' running
    local stop_output
    if ! stop_output=$(python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
        stop --package "$package"); then
        printf '%s\n' "$stop_output" >&2
        return 1
    fi
    if ! detect_output=$(python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        discover --plain --package "$package"); then
        printf '%s\n' "$detect_output" >&2
        return 1
    fi
    bundle=$detect_output
    if [[ $gate_mode != off ]]; then
        [[ -n $gate_region ]] || die 'Unsupported client package.'
        [[ $gate_mode == local && $gate_origin == http://127.0.0.1:8080 || $gate_mode == remote ]] || die 'Invalid gate mode.'
        python3 - "$gate_origin" <<'GATE_URL_CHECK'
import re
import sys
from urllib.parse import urlsplit
from ipaddress import IPv6Address

try:
    target = sys.argv[1]
    parsed = urlsplit(target)
    assert parsed.scheme in ("http", "https") and parsed.netloc and not parsed.path
    assert not parsed.query and not parsed.fragment and parsed.username is None
    assert re.fullmatch(r"https?://(?:[A-Za-z0-9.-]+|\[[0-9A-Fa-f:.]+\])(?::[0-9]{1,5})?", target)
    assert parsed.port is None or 1 <= parsed.port <= 65535
    if ":" in parsed.hostname:
        IPv6Address(parsed.hostname)
except (AssertionError, ValueError):
    raise SystemExit("Invalid gate address")
GATE_URL_CHECK
    fi
    if [[ $gm == 0 && $lua == 0 && $gate_mode == off ]]; then
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
            remove --package "$package" --bundle "$bundle"
        return
    fi
    phase 'Staging original Lua bundle' running
    python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        stage --package "$package" --bundle "$bundle"
    phase 'Building selected MODs' running
    local managed=()
    if [[ $active != "$termux_dir" ]]; then
        for mod_dir in "$active"/Mods/*; do
            [[ -d $mod_dir && -f $mod_dir/mod.json ]] || continue
            name=${mod_dir##*/}
            [[ $name != _* ]] || continue
            managed+=(--bind "$mod_dir:/mnt/mods/$name")
        done
    fi
    proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
        --bind "$active/builder:/mnt/mod-builder" \
        --bind "$termux_dir/Mods:/mnt/mods" "${managed[@]}" \
        --bind "/sdcard/Download/InfiniteLoop/mod-staging:/mnt/mod-staging" \
        -- env INFINITE_LOOP_APP="$guest_app" ASCNET_MOD_GM="$gm" ASCNET_MOD_LUA="$lua" ASCNET_MOD_BUNDLE="$bundle" ASCNET_GATE_REGION="$gate_region" ASCNET_GATE_MODE="$gate_mode" ASCNET_GATE_ORIGIN="$gate_origin" /bin/bash -lc '
            python=$INFINITE_LOOP_APP/.venv/bin/python
            [[ -x $python ]] || { echo "Start the server once before applying MODs." >&2; exit 1; }
            "$python" -c "import UnityPy, Crypto"
            options=()
            [[ $ASCNET_GATE_MODE == off ]] || options+=(--gate-origin "$ASCNET_GATE_ORIGIN" --gate-region "$ASCNET_GATE_REGION")
            "$python" /mnt/mod-builder/pgr_gm_bundle.py \
                "/mnt/mod-staging/source/$ASCNET_MOD_BUNDLE" \
                "/mnt/mod-staging/bundles/$ASCNET_MOD_BUNDLE" \
                --mods /mnt/mods --gm "$ASCNET_MOD_GM" --lua "$ASCNET_MOD_LUA" "${options[@]}"
        '
    phase 'Installing selected MODs' running
    python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        install --package "$package" --bundle "$bundle"
}

prune_releases() {
    local retired component
    for retired in "$termux_dir/releases"/runtime.*; do
        [[ -d $retired && ! $retired -ef $release ]] || continue
        if [[ $retired/system -ef $release/system && ! -L $retired/system ]]; then
            for component in server builder runtime rish Mods setup.sh version; do
                rm -rf -- "$retired/$component" || true
            done
        else
            rm -rf -- "$retired" || true
        fi
    done
}

case ${1:-} in
    install)
        [[ ( $# == 2 || $# == 3 ) && -f $2 ]] || die 'Usage: bash setup.sh install <server-arm64.tar.gz>'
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
        mkdir -p "$control" "$termux_dir/releases" "$termux_dir/Mods"
        prune_releases
        stage=$(mktemp -d "$termux_dir/releases/runtime.XXXXXXXX")
        next="$termux_dir/.next.${stage##*.}"
        install_cleanup() {
            local code=$?
            rm -f -- "$next"
            if [[ ! $stage -ef $release ]]; then
                rm -rf -- "$stage"
                if [[ $active != "$termux_dir" ]]; then phase 'Runtime rolled back'; fi
            fi
            exit "$code"
        }
        trap install_cleanup EXIT
        trap 'exit 130' INT
        trap 'exit 143' TERM
        trap 'exit 129' HUP
        mkdir -p "$stage/runtime" "$stage/rish" "$stage/builder/wheels" "$stage/Mods"
        install -m 0700 "$0" "$stage/setup.sh"
        install -m 0700 "$script_dir/runtime/"{modctl.py,moddetect-aarch64} "$stage/runtime/"
        install -m 0700 "$script_dir/runtime/rish/rish" "$stage/rish/"
        install -m 0600 "$script_dir/runtime/rish/"{rish_shizuku.dex,LICENSE} "$stage/rish/"
        install -m 0700 "$script_dir/pgr_gm_bundle.py" "$stage/builder/"
        install -m 0600 "$script_dir/pgr_bundles.py" "$stage/builder/"
        install -m 0600 "$script_dir"/runtime/wheels/*.whl "$stage/builder/wheels/"
        install -m 0600 "$script_dir/runtime/wheels/UnityPy-LICENSE" "$stage/builder/wheels/"
        install -m 0600 "$script_dir/runtime/requirements.lock" "$stage/builder/"
        for managed_mod in "$script_dir"/Mods/*; do
            [[ -d $managed_mod && -f $managed_mod/mod.json ]] || continue
            [[ ${managed_mod##*/} != _* ]] || continue
            cp -R -- "$managed_mod" "$stage/Mods/"
        done
        phase 'Preparing Termux' running
        packages=()
        command -v proot-distro >/dev/null || packages+=(proot-distro)
        command -v python3 >/dev/null || packages+=(python)
        if (( ${#packages[@]} )); then pkg install -y "${packages[@]}"; fi
        ensure_distro
        payload=$(realpath -- "$2")
        # The server and MongoDB are unpacked here, as ordinary Termux processes: under proot every system call is traced and
        # unpacking thousands of files takes several times longer. If anything fails, the guest unpacks them as before.
        unpack_payloads() {
            local mongo deb expected version
            mongo=$(python3 -c 'import json, sys; p = json.load(open(sys.argv[1]))["mongodb"]; print(p["file"], p["sha256"], p["version"], sep="\t")' "$script_dir/runtime/debs/MANIFEST.json") || return 1
            IFS=$'\t' read -r deb expected version <<< "$mongo"
            [[ $deb == mongodb-org-server_*_arm64.deb && $deb != */* ]] || return 1
            deb=$script_dir/runtime/debs/$deb
            [[ -f $deb && $(sha256sum < "$deb" | cut -d' ' -f1) == "$expected" ]] || return 1
            command -v dpkg-deb >/dev/null || return 1
            mkdir "$stage/server" "$stage/mongo" || return 1
            dpkg-deb -x "$deb" "$stage/mongo" || return 1
            tar -xzpf "$payload" --no-same-owner -C "$stage/server" || return 1
            [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table \
                && -x $stage/mongo/usr/bin/mongod ]] || return 1
            mv "$stage/mongo" "$stage/server/mongo" || return 1
            : > "$stage/.unpacked"
        }
        if ! unpack_payloads 2>/dev/null; then rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"; fi
        debs=(--bind "$script_dir/runtime/debs:/mnt/guest-debs")
        check_only=0
        if [[ -d $active/system ]] && proot-distro login "$distro" "${system_bind[@]}" "${debs[@]}" \
            -- /bin/bash -s -- --guest packages-check < "$0" 8>&-; then
            ln -s "$(realpath "$active/system")" "$stage/system"
            check_only=1
        else
            mkdir "$stage/system"
            # Copied from outside the guest when that works (the same files, without proot tracing every one of them).
            rootfs=${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/installed-rootfs/$distro
            if [[ -d $rootfs/usr && -d $rootfs/etc && -d $rootfs/var ]] \
                && cp -a -- "$rootfs/usr" "$rootfs/etc" "$rootfs/var" "$stage/system/" 2>/dev/null; then
                :
            else
                rm -rf -- "$stage/system"
                mkdir "$stage/system"
                proot-distro login "$distro" "${system_bind[@]}" --bind "$stage/system:/mnt/infinite-loop-snapshot" \
                    -- /bin/bash -s -- --guest snapshot-system < "$0" 8>&-
            fi
        fi
        system_bind=()
        bind_system "$(realpath "$stage/system")"
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
            --bind "$stage:/mnt/infinite-loop-stage" \
            --bind "$payload:/tmp/server-arm64.tar.gz" \
            --bind "$stage/builder:/mnt/mod-builder" \
            "${debs[@]}" \
            -- /bin/bash -s -- --guest install /tmp/server-arm64.tar.gz "$guest_app" "$check_only" < "$0" 8>&-
        [[ -s $stage/server/.runtime-verified ]] || die 'Staged runtime verification did not complete.'
        version=${3:-unknown}
        if [[ $# == 2 && -s $script_dir/runtime-version.txt ]]; then read -r version < "$script_dir/runtime-version.txt"; fi
        [[ $version =~ ^[A-Za-z0-9.]+$ ]] || die 'Invalid runtime version.'
        printf '%s\n' "$version" > "$stage/version"
        if [[ $active != "$termux_dir" || ! -e $termux_dir/setup.sh ]]; then
            ln -s current/setup.sh "$next"
            mv -Tf -- "$next" "$termux_dir/setup.sh"
        fi
        ln -s "releases/${stage##*/}" "$next"
        # Both the guest and Termux now refer to this release through the same atomic pointer.
        mv -Tf -- "$next" "$release"
        if [[ ! -L $termux_dir/setup.sh ]]; then
            ln -s current/setup.sh "$next"
            mv -Tf -- "$next" "$termux_dir/setup.sh"
        fi
        phase 'Setup complete'
        prune_releases
        timeout -k 2 20 proot-distro login "$distro" "${system_bind[@]}" --bind "$release:/mnt/infinite-loop-release" \
            -- env INFINITE_LOOP_APP=/mnt/infinite-loop-release/server /bin/bash -s -- --guest prune-python < "$0" 8>&- \
            || true
        ;;

    start|relay-only|maintenance)
        command -v proot-distro >/dev/null || die 'Run install first.'
        [[ $# == 1 || ( $1 == relay-only && $# == 2 ) ]] || die 'Invalid runtime arguments.'
        mkdir -p "$control"
        log_dir=/sdcard/Download/InfiniteLoop
        if ! mkdir -p "$log_dir" 2>/dev/null || ! probe=$(mktemp "$log_dir/.write.XXXXXXXX" 2>/dev/null); then
            log_dir=$HOME/.cache/infinite-loop-logs
            mkdir -p "$log_dir"
        else
            rm -f -- "$probe"
        fi
        rm -f -- "$control/stop"
        runtime_command=$1
        shift
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" --bind "$control:/mnt/infinite-loop-control" \
            --bind "$log_dir:/mnt/infinite-loop-logs" \
            -- env INFINITE_LOOP_APP="$guest_app" /bin/bash -s -- --guest "$runtime_command" "$@" < "$0" 8>&-
        ;;
    stop)
        [[ -d $control ]] || die 'Run install first.'
        : > "$control/stop"
        ;;
    account-recovered)
        [[ -f $control/runtime-state && $(head -n 1 "$control/runtime-state") == recovery ]] || exit 1
        : > "$control/account-recovered"
        ;;
    account-create)
        [[ $# == 2 ]] || die 'Usage: setup.sh account-create <username>'
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" --bind "$control:/mnt/infinite-loop-control" \
            -- env INFINITE_LOOP_APP="$guest_app" /bin/bash -s -- --guest account-create "$2" < "$0"
        ;;
    runtime-state)
        lock="$HOME/.cache/infinite-loop-runtime.lock"
        if [[ ! -e $lock ]] || flock -n "$lock" true || [[ ! -s $control/runtime-state ]]; then
            printf 'stopped\n'
        else
            mode=$(head -n 1 "$control/runtime-state" 2>/dev/null) || exit 1
            cat "$control/runtime-state"
            if [[ $mode == local || $mode == maintenance || $mode == recovery ]]; then
                [[ ! -s $control/db-password ]] || printf 'db-credential=%s\n' "$(cat "$control/db-password")"
            fi
        fi
        ;;
    status)
        if [[ ${2:-} == --json ]]; then
            version=unknown
            if [[ $active != "$termux_dir" ]]; then
                [[ -s $active/server/.runtime-verified ]] || { printf '{"installed":false}\n'; exit; }
                read -r version < "$active/version"
            fi
            [[ $version =~ ^[A-Za-z0-9.]+$ ]] || version=unknown
            if command -v proot-distro >/dev/null && timeout -k 5 25 \
                proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" -- env INFINITE_LOOP_APP="$guest_app" \
                /bin/bash -s -- --guest verify < "$0" >/dev/null 2>&1; then
                printf '{"installed":true,"version":"%s"}\n' "$version"
            else
                printf '{"installed":false}\n'
            fi
            exit
        fi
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
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
            probe --package "$2"
        ;;
    client-log)
        [[ $# == 2 || $# == 3 ]] || die 'Usage: bash setup.sh client-log <package> [capture-id]'
        mkdir -p /sdcard/Download/InfiniteLoop
        capture_args=()
        [[ $# == 2 ]] || capture_args=(--capture-id "$3")
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
            logcat --package "$2" "${capture_args[@]}"
        ;;
    mod-install|mod-remove)
        [[ $# == 2 || $# == 3 ]] || die "Usage: bash setup.sh ${1} <package> [bundle-name]"
        mkdir -p /sdcard/Download/InfiniteLoop
        action=${1#mod-}
        bundle_args=()
        [[ $# == 3 ]] && bundle_args=(--bundle "$3")
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
            "$action" --package "$2" "${bundle_args[@]}"
        ;;
    mod-apply)
        [[ ( $# == 4 || $# == 6 ) && $3 =~ ^[01]$ && $4 =~ ^[01]$ && ( $# == 4 || $5 == local || $5 == remote ) ]] \
            || die 'Usage: bash setup.sh mod-apply <package> <gm:0|1> <lua:0|1>'
        apply_mods "$2" "$3" "$4" "${5:-off}" "${6:-}"
        ;;
    shizuku-status)
        # "running": rish reaches Shizuku (`id` reports the shell user). "stopped": Shizuku says its server is not running.
        # "unknown": anything else, such as Termux not being allowed in Shizuku. A failed check is tried three times, as the
        # service can need a moment right after Shizuku starts. Always exits 0.
        if [[ ! -x $active/rish/rish ]]; then
            echo stopped
        else
            state=unknown
            for attempt in 1 2 3; do
                output=$(RISH_APPLICATION_ID=com.termux timeout 8 "$active/rish/rish" -c id 2>&1) || true
                if [[ $output == *"uid=2000("* || $output == *"uid=0("* ]]; then state=running; break; fi
                if [[ $output == *"Server is not running"* ]]; then state=stopped; else state=unknown; fi
                (( attempt == 3 )) || sleep 1.5
            done
            echo "$state"
        fi
        ;;
    *) die 'Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|status|mod-probe <package>|mod-install|mod-remove <package> [bundle-name]|mod-apply <package> <gm:0|1> <lua:0|1>|shizuku-status}' ;;
esac
