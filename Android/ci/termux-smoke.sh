#!/usr/bin/env bash
# What the app does on a phone, end to end, inside termux/termux-docker with no network: the release candidate (/pkg, as
# update-runtime.sh unpacks it) is installed with setup.sh, and one part of its life is checked. The parts are
# independent, so android-release.yml runs each on a machine of its own:
#   lifecycle  start, relay dying, a player account, stop, start again, install over the existing install
#   online     online play switched on, dying, switched off, across restarts
#   killed     Android killing the Termux session while the server runs
#   idle       what an idle server costs in processes and CPU time (numbers to read, it does not judge them)
# No pipefail: "setup.sh runtime-state | head -n 1" ends the writer early on purpose.
set -eu
part=${1:?which part}
cp -a /pkg "$HOME/pkg"
mkdir -p "$HOME/p2p"; cp /ci/p2p_smoke.py "$HOME/p2p/"
read -r version < "$HOME/pkg/runtime-version.txt"
logs=$HOME/.cache/infinite-loop-logs
il=$HOME/.local/share/infinite-loop/setup.sh

show_logs() {
  for f in "$HOME"/install.log "$HOME"/start.log "$logs"/*.log; do
    [[ -f $f ]] || continue
    echo "::group::$f"; tail -n 200 "$f"; echo "::endgroup::"
  done
}
trap show_logs EXIT
fail() { echo "$*"; exit 1; }

install_package() {
  local begin=$SECONDS
  timeout 3000 bash "$HOME/pkg/setup.sh" install "$HOME/pkg/server-arm64.tar.gz" "$version" > "$HOME/install.log" 2>&1 \
    || fail "$1 failed"
  echo "$1 seconds: $((SECONDS - begin))"
  bash "$il" status --json | tee "$HOME/status.json"
  grep -q '"installed":true' "$HOME/status.json"
}
start_server() {
  local begin=$SECONDS
  bash "$il" start >> "$HOME/start.log" 2>&1 &
  runner=$!
  state=
  for _ in $(seq 1 600); do
    state=$(bash "$il" runtime-state | head -n 1)
    [[ $state == local ]] && break
    kill -0 "$runner" 2>/dev/null || fail "start ended before the server was online ($1)"
    sleep 1
  done
  [[ $state == local ]] || fail "server not online after 10 minutes ($1): $state"
  kill -0 "$runner" 2>/dev/null || fail "start ended although the server is online ($1)"
  echo "start seconds ($1): $((SECONDS - begin))"
}
stop_server() {
  bash "$il" stop
  for _ in $(seq 1 240); do kill -0 "$runner" 2>/dev/null || break; sleep .5; done
  ! kill -0 "$runner" 2>/dev/null || fail "server still running 2 minutes after stop ($1)"
  [[ $(bash "$il" runtime-state | head -n 1) == stopped ]] || fail "the runtime is not stopped ($1)"
  ! bash "$il" status >/dev/null || fail "a service is still listening after stop ($1)"
}
# Runs "$1" with the process id and command line of every process.
each_process() {
  local entry command
  for entry in /proc/[0-9]*; do
    command=$(tr '\0' ' ' < "$entry/cmdline" 2>/dev/null) || continue
    [[ -z $command ]] || "$1" "${entry#/proc/}" "$command"
  done
}

lifecycle() {
  start_server first
  bash "$il" status
  # Online play is off unless the launcher asks for it.
  python3 "$HOME/p2p/p2p_smoke.py" absent
  # The relay is restarted when it dies while the server runs.
  relay=
  find_relay() { [[ $2 != *relay.py*18084* && $2 != *18084*relay.py* ]] || relay=$1; }
  each_process find_relay
  [[ -n $relay ]] || fail "relay process not found"
  kill -KILL "$relay"
  local begin=$SECONDS
  sleep 1
  for _ in $(seq 1 120); do timeout 1 bash -c ': </dev/tcp/127.0.0.1/18084' 2>/dev/null && break; sleep 1; done
  timeout 1 bash -c ': </dev/tcp/127.0.0.1/18084' 2>/dev/null || fail "relay not restarted"
  kill -0 "$runner" 2>/dev/null || fail "the server stopped when the relay died"
  echo "relay back after seconds: $((SECONDS - begin))"
  # Adding a player account, as the launcher does, while the server runs.
  begin=$SECONDS
  bash "$il" account-create smoketest > "$HOME/account.log" 2>&1 || { cat "$HOME/account.log"; fail "account-create failed"; }
  echo "account-create seconds: $((SECONDS - begin))"
  tail -n 3 "$HOME/account.log"
  stop_server first
  start_server again
  stop_server again
  install_package reinstall
  du -sm "$PREFIX" "$HOME" | sed 's/^/storage MB: /'
}

online() {
  local identity
  export INFINITE_LOOP_ONLINE=1
  start_server "with online play"
  identity=$(python3 "$HOME/p2p/p2p_smoke.py" identity)
  echo "online play answers with no network: ${identity:0:8}"
  # The program ends: it comes back by itself, with the same identity, and the server goes on.
  kill_program() { [[ $2 != *"ascnet-p2p-aarch64 --port 2336"* ]] || kill -KILL "$1" 2>/dev/null || true; }
  each_process kill_program
  sleep 2
  [[ $(python3 "$HOME/p2p/p2p_smoke.py" identity) == "$identity" ]] || fail "online play did not come back as the same player"
  # Switched off while the server runs.
  bash "$il" offline
  sleep 3
  python3 "$HOME/p2p/p2p_smoke.py" absent
  kill -0 "$runner" 2>/dev/null || fail "the server stopped with online play"
  bash "$il" status
  stop_server "with online play"
  start_server "with online play again"
  [[ $(python3 "$HOME/p2p/p2p_smoke.py" identity) == "$identity" ]] || fail "the online identity changed with a restart"
  stop_server "with online play again"
  unset INFINITE_LOOP_ONLINE
  start_server "without online play"
  python3 "$HOME/p2p/p2p_smoke.py" absent
  stop_server "without online play"
}

killed() {
  # Android can kill the Termux session while the server runs; the next start must clear what was left behind.
  start_server "before the session is killed"
  # Everything on the Termux side goes (the shells and the log pipe); what runs under proot is left behind.
  kill_session() {
    case $2 in *"setup.sh start"*|"tee "*start-cradle.log*) kill -KILL "$1" 2>/dev/null || true ;; esac
  }
  each_process kill_session
  sleep 2
  [[ $(bash "$il" runtime-state | head -n 1) == stopped ]] || fail "the closed session still holds the runtime"
  start_server "after the session was killed"
  stop_server "after the session was killed"
  grep -Eq "closed Termux session|left from an earlier run" "$HOME/start.log" || fail "the next start did not clear what was left behind"
}

idle() {
  start_server first
  # Android 12 and later stop the child processes of an app beyond 32 (the phantom process limit); count ours.
  local count=0 before after
  proot_pid= guest_pid=
  look() {
    count=$((count + 1))
    echo "${2:0:160}"
    case $2 in
      *"/usr/bin/proot "*) proot_pid=$1 ;;
      "/bin/bash -s -- --guest start"*) guest_pid=$1 ;;
    esac
  }
  echo "::group::processes while the server runs"
  each_process look
  echo "::endgroup::"
  echo "processes while the server runs (the shells of this test included): $count"
  # The CPU time of proot (which traces every guest process) and of the guest supervisor with the processes it started
  # and reaped, over one idle minute, in clock ticks of 10 ms.
  cpu_ticks() {
    local stat
    stat=$(< "/proc/$1/stat")
    set -- ${stat##*) }
    echo $(( ${12} + ${13} + ${14} + ${15} ))
  }
  before=$(( $(cpu_ticks "$proot_pid") + $(cpu_ticks "$guest_pid") ))
  sleep 60
  after=$(( $(cpu_ticks "$proot_pid") + $(cpu_ticks "$guest_pid") ))
  echo "idle CPU ticks in one minute (proot and the guest supervisor): $((after - before))"
  stop_server first
}

case $part in lifecycle|online|killed|idle) ;; *) fail "unknown part $part" ;; esac
install_package install
"$part"
echo "termux smoke passed: $part"
