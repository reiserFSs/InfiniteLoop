#!/usr/bin/env bash
set -Eeuo pipefail

current_phase=initializing
failure() {
    local command=$3
    # A program run through timed fails the call to timed, whose last command is its return.
    [[ $command != 'return "$code"' || -z ${timed_failed:-} ]] || command=$timed_failed
    crash_report "$1" "$2" "$command"
    failure_reported=1
    printf 'phase=%s status=failed exit=%s line=%s command=%s\n' \
        "$current_phase" "$1" "$2" "$command" >&2
}
die() { crash_report 1 "${BASH_LINENO[0]}" die "$*"; printf '%s\n' "$*" >&2; failure 1 "${BASH_LINENO[0]}" die; exit 1; }
# --- diagnostics: begin ---
# Timestamped lines for the exported logs, so that a failure on a phone can be understood from the log alone. They are written
# only while a logged command runs (trace_on), to stderr: the logged run keeps them in its log file, and trace_filter leaves them
# out of the output the launcher reads, whose last lines pick the error hint. Nothing here may fail the script or change what it
# prints, and what the supervisor calls while it idles reads /proc with builtins only: it starts no process.
trace_requested=${INFINITE_LOOP_TRACE:-}
unset INFINITE_LOOP_TRACE
trace_on=0
[[ $trace_requested != 1 ]] || trace_on=1
# modctl.py writes its own diagnostic lines, in this format, only into a logged command's log.
export CRADLE_MODCTL_TRACE=$trace_on
trace_side=termux
trace_pattern='^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}[^ ]* \[[A-Za-z0-9._:/-]+\] '
trace_s=0 trace_us=0 elapsed_ms=0 exit_text= signal= redacted= timed_failed= crash_reported=
# The time now, as seconds (trace_s) and microseconds (trace_us) since the epoch, without starting `date`.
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
trace_began=$trace_us step_began=$trace_us step_previous=start
# trace TOPIC MESSAGE...: one line, "2026-01-31T12:34:56.789+0900 [termux/TOPIC] MESSAGE".
trace() {
    [[ ${trace_on:-0} == 1 ]] || return 0
    local topic=$1 stamp zone message
    shift
    message=$*
    message=${message//$'\r'/}
    message=${message//$'\n'/ | }
    trace_clock
    printf -v stamp '%(%Y-%m-%dT%H:%M:%S)T' "$trace_s"
    printf -v zone '%(%z)T' "$trace_s"
    printf '%s.%03d%s [%s/%s] %s\n' "$stamp" $(( trace_us / 1000 % 1000 )) "$zone" "$trace_side" "$topic" "$message" >&2 2>/dev/null \
        || true
    return 0
}
# Sets elapsed_ms to the milliseconds since $1, a trace_us value.
elapsed_since() { trace_clock; elapsed_ms=$(( (trace_us - $1) / 1000 )); }
signal_name() {
    case $1 in
        1) signal=SIGHUP ;; 2) signal=SIGINT ;; 3) signal=SIGQUIT ;; 4) signal=SIGILL ;; 5) signal=SIGTRAP ;; 6) signal=SIGABRT ;;
        7) signal=SIGBUS ;; 8) signal=SIGFPE ;; 9) signal=SIGKILL ;; 10) signal=SIGUSR1 ;; 11) signal=SIGSEGV ;; 12) signal=SIGUSR2 ;;
        13) signal=SIGPIPE ;; 14) signal=SIGALRM ;; 15) signal=SIGTERM ;; 24) signal=SIGXCPU ;; 25) signal=SIGXFSZ ;; 31) signal=SIGSYS ;;
        *) signal="signal $1" ;;
    esac
}
# Sets exit_text to "exit N" and what N usually means.
describe_exit() {
    exit_text="exit $1"
    case $1 in
        124) exit_text+=' (timed out)' ;;
        125) exit_text+=' (timeout itself failed)' ;;
        126) exit_text+=' (found but could not be run)' ;;
        127) exit_text+=' (program not found, or the process was already reaped)' ;;
        137) exit_text+=' (SIGKILL: often Android killing it for memory, or for the phantom process limit)' ;;
        129|1[3-9][0-9]|2[0-4][0-9]|25[0-5]) signal_name $(( $1 - 128 )); exit_text+=" (killed by $signal)" ;;
    esac
    return 0
}
# Sets redacted to $1 without the user and password of a URL, its query and its fragment.
redact_url() {
    redacted=$1
    if [[ $redacted == *://*@* ]]; then
        local scheme=${redacted%%://*} rest=${redacted#*://}
        [[ ${rest%%/*} != *@* ]] || redacted="$scheme://<user>@${rest#*@}"
    fi
    [[ $redacted != *[?#]* ]] || redacted="${redacted%%[?#]*}?<removed>"
    return 0
}
# Proxy, server and socket addresses can tell who the user is or which network and servers they use, and the logs are shared
# for support. So the logs say only what kind of address it was: its scheme, its port and one of loopback, private (RFC 1918,
# carrier-grade NAT, link-local, IPv6 unique-local), any (the unspecified address), public (any other IP), hostname (a name,
# which is not looked up) or none. Builtins only.
# Sets category to that kind for the host $1 (an IPv4 or IPv6 address, or a name).
address_category() {
    local host=${1,,} first second
    category=hostname
    if [[ -z $host ]]; then
        category=none
    elif [[ $host == localhost || $host == localhost. ]]; then
        category=loopback
    elif [[ $host =~ ^([0-9]{1,3})\.([0-9]{1,3})\.[0-9]{1,3}\.[0-9]{1,3}$ ]]; then
        first=$(( 10#${BASH_REMATCH[1]} )) second=$(( 10#${BASH_REMATCH[2]} ))
        if (( first == 127 )); then category=loopback
        elif (( first == 0 )); then category=any
        elif (( first == 10 || (first == 172 && second >= 16 && second <= 31) || (first == 192 && second == 168) \
            || (first == 169 && second == 254) || (first == 100 && second >= 64 && second <= 127) )); then category=private
        else category=public; fi
    elif [[ $host == *:* ]]; then
        if [[ $host =~ ^::ffff:([0-9.]+)$ ]]; then address_category "${BASH_REMATCH[1]}"
        elif [[ $host == ::1 || $host == 0:0:0:0:0:0:0:1 ]]; then category=loopback
        elif [[ $host == :: || $host == 0:0:0:0:0:0:0:0 ]]; then category=any
        elif [[ $host =~ ^f[cd][0-9a-f]{2}: || $host =~ ^fe[89ab][0-9a-f]: ]]; then category=private
        elif [[ $host =~ ^[0-9a-f:.]+$ ]]; then category=public
        else category=invalid; fi
    fi
    return 0
}
# Sets described to "SCHEME://KIND:PORT" for a URL, "KIND:PORT" for HOST:PORT and "KIND" for a bare host, without the user,
# password, host, path or query.
describe_address() {
    local value=$1 scheme= host port=
    if [[ $value == *://* ]]; then
        scheme=${value%%://*}
        [[ $scheme =~ ^[A-Za-z][A-Za-z0-9+.-]{0,15}$ ]] || scheme='?'
        scheme+=:// value=${value#*://}
    fi
    value=${value%%[/?#]*}
    value=${value##*@}
    if [[ $value =~ ^\[([^]]*)\](:([0-9]{1,5}))?$ ]]; then host=${BASH_REMATCH[1]} port=${BASH_REMATCH[3]}
    elif [[ $value =~ ^([^:]*):([0-9]{1,5})$ ]]; then host=${BASH_REMATCH[1]} port=${BASH_REMATCH[2]}
    else host=$value; fi
    address_category "$host"
    described=$scheme$category${port:+:$port}
    return 0
}
# Sets described to "KIND:PORT" for an address of /proc/net/tcp or tcp6, such as 0100007F:4E21: the IP in hex, as 32-bit
# words in the kernel's (little-endian) byte order, then the port in hex.
describe_proc_address() {
    local hex=${1%:*} port=${1##*:} host= word
    hex=${hex^^}
    if [[ $port =~ ^[0-9A-Fa-f]{1,4}$ ]]; then port=$(( 16#$port )); else port=?; fi
    if [[ $hex =~ ^[0-9A-F]{8}$ ]]; then
        host=$(( 16#${hex:6:2} )).$(( 16#${hex:4:2} )).$(( 16#${hex:2:2} )).$(( 16#${hex:0:2} ))
    elif [[ $hex =~ ^[0-9A-F]{32}$ ]]; then
        if [[ ${hex:0:24} == 0000000000000000FFFF0000 ]]; then
            word=${hex:24:8}
            host=$(( 16#${word:6:2} )).$(( 16#${word:4:2} )).$(( 16#${word:2:2} )).$(( 16#${word:0:2} ))
        elif [[ $hex == 00000000000000000000000001000000 ]]; then host=::1
        elif [[ $hex == 00000000000000000000000000000000 ]]; then host=::
        else word=${hex:0:8} host=${word:6:2}${word:4:2}:${word:2:2}${word:0:2}::; fi
    fi
    address_category "$host"
    described=$category:$port
    return 0
}
# timed LABEL PROGRAM ARGS...: runs a program (never a shell function: inside `||` set -e would not apply to it) and logs when it
# started, how long it ran and how it ended. Its exit status is returned unchanged.
timed() {
    local label=$1 started code=0 text
    shift
    text=$*
    trace run "$label: started: ${text:0:400}"
    trace_clock
    started=$trace_us
    "$@" || code=$?
    elapsed_since "$started"
    describe_exit "$code"
    trace run "$label: $exit_text after $elapsed_ms ms"
    (( code == 0 )) || timed_failed="$label: ${text:0:400}"
    return "$code"
}
# Sets p_state, p_age and p_cpu (seconds), p_threads, p_rss, p_peak and p_swap (kB) and p_fds for process $1 from /proc, "?" for
# what cannot be read. USER_HZ, the unit of /proc times, is 100 on ARM64 and x86 Linux.
proc_info() {
    local pid=$1 stat key value up
    local -a field fds
    p_state=gone p_age=? p_cpu=? p_threads=? p_rss=? p_peak=? p_swap=? p_fds=?
    [[ $pid =~ ^[0-9]+$ ]] || return 0
    { read -r stat < "/proc/$pid/stat"; } 2>/dev/null || return 0
    read -r -a field <<< "${stat##*) }"
    p_state=${field[0]:-?}
    p_threads=${field[17]:-?}
    if [[ ${field[11]:-} =~ ^[0-9]+$ && ${field[12]:-} =~ ^[0-9]+$ ]]; then
        printf -v p_cpu '%d.%02d' $(( (field[11] + field[12]) / 100 )) $(( (field[11] + field[12]) % 100 ))
    fi
    if [[ ${field[19]:-} =~ ^[0-9]+$ ]] && { read -r up _ < /proc/uptime; } 2>/dev/null && [[ $up =~ ^([0-9]+)\.([0-9]{2}) ]]; then
        p_age=$(( (BASH_REMATCH[1] * 100 + 10#${BASH_REMATCH[2]} - field[19]) / 100 ))
    fi
    { while read -r key value _; do
        case $key in VmRSS:) p_rss=$value ;; VmHWM:) p_peak=$value ;; VmSwap:) p_swap=$value ;; esac
    done < "/proc/$pid/status"; } 2>/dev/null || true
    fds=("/proc/$pid/fd/"[0-9]*)
    [[ ! -e ${fds[0]} && ! -L ${fds[0]} ]] || p_fds=${#fds[@]}
    return 0
}
mem_info() {
    local key value
    mem_total=? mem_available=? swap_total=? swap_free=?
    { while read -r key value _; do
        case $key in
            MemTotal:) mem_total=$value ;; MemAvailable:) mem_available=$value ;;
            SwapTotal:) swap_total=$value ;; SwapFree:) swap_free=$value ;;
        esac
    done < /proc/meminfo; } 2>/dev/null || true
}
# The processes this user can see. On Android that is Termux and everything it started, which Android 12 and later stop beyond
# 32 (the phantom process limit).
count_processes() { local -a all=(/proc/[0-9]*); process_count=${#all[@]}; }
service_line() {
    proc_info "$3"
    trace "$1" "$2 pid $3: state $p_state, up ${p_age}s, cpu ${p_cpu}s, rss $p_rss kB (peak $p_peak kB, swap $p_swap kB)," \
        "threads $p_threads, open files $p_fds"
}
services_snapshot() {
    local entry name pid
    for entry in "MongoDB:${db_pid:-}" "AscNet:${game_pid:-}" "Relay:${relay_pid:-}" "Outbound proxy:${outbound_pid:-}" \
        "Online play:${p2p_pid:-}"; do
        name=${entry%%:*} pid=${entry#*:}
        [[ -z $pid ]] || service_line "$1" "$name" "$pid"
    done
}
# One line on the machine and one per service. Called by the supervisor every 10 minutes: builtins and /proc only. Each line
# written to start-cradle.log makes the wrapper copy the whole log to shared storage again, so the lines are written only
# when what they report has changed (a service's pid, whether it still runs or is stopped or a zombie, the relay restarts)
# or an hour after the last ones; the first call always writes them. The service logs are checked against their cap each time.
health_quiet=3600
health_report() {
    local load1=? load5=? load15=? tasks=? pid stat state signature=
    health_due=$(( SECONDS + 600 ))
    cap_service_logs
    for pid in "${db_pid:-}" "${game_pid:-}" "${relay_pid:-}" "${outbound_pid:-}" "${p2p_pid:-}"; do
        [[ -n $pid ]] || continue
        state=gone stat=
        { read -r stat < "/proc/$pid/stat"; } 2>/dev/null || true
        [[ -z $stat ]] || state=${stat##*) } state=${state:0:1}
        # Running, sleeping and waiting on I/O flip from one moment to the next: all of them are "up".
        case $state in [RSDI]) state=up ;; esac
        signature+=" $pid:$state"
    done
    signature+=" restarts ${relay_restarts_total:-0}"
    if [[ $signature == "${health_signature:-}" ]] && (( SECONDS < ${health_quiet_until:-0} )); then
        return 0
    fi
    health_signature=$signature health_quiet_until=$(( SECONDS + health_quiet ))
    mem_info
    count_processes
    { read -r load1 load5 load15 tasks _ < /proc/loadavg; } 2>/dev/null || true
    trace health "supervisor up ${SECONDS}s; load $load1 $load5 $load15 (running/all $tasks); MemAvailable $mem_available kB of" \
        "$mem_total kB; swap free $swap_free of $swap_total kB; $process_count processes visible; relay restarts" \
        "${relay_restarts_total:-0}"
    services_snapshot health
    service_line health supervisor "$BASHPID"
    return 0
}
# Logs that are appended to across starts (the services' logs) move to NAME.1, the one copy kept, once over 5 MiB.
rotate_log() {
    local file=$1 limit=${2:-5242880} size
    [[ -f $file ]] || return 0
    size=$(stat -c %s -- "$file" 2>/dev/null || wc -c < "$file" 2>/dev/null) || return 0
    size=${size//[!0-9]/}
    [[ -n $size ]] && (( size > limit )) || return 0
    mv -f -- "$file" "$file.1" 2>/dev/null || return 0
    trace log "${file##*/} had grown to $(( size >> 10 )) KiB: moved to ${file##*/}.1"
}
# While the server runs a service log also stays under 16 MiB: past that its content moves to NAME.1 and the log starts again.
# The size is the write offset of the service's output in /proc/PID/fdinfo/1, so no program runs unless a log is that large.
service_log_cap=$(( 16 << 20 ))
declare -A log_capped_at=()
cap_service_logs() {
    local entry pid file key value position
    [[ -n ${logs:-} ]] || return 0
    for entry in "${db_pid:-}:mongodb.log" "${relay_pid:-}:relay.log" "${outbound_pid:-}:outbound-proxy.log" \
        "${p2p_pid:-}:p2p.log"; do
        pid=${entry%%:*} file=$logs/${entry#*:}
        [[ -n $pid ]] || continue
        position=
        { while read -r key value; do [[ $key != pos: ]] || position=$value; done < "/proc/$pid/fdinfo/1"; } 2>/dev/null || true
        [[ $position =~ ^[0-9]+$ ]] && (( position > service_log_cap )) || continue
        # A service that wrote nothing since the last cut still shows the old offset: its log is already short.
        [[ ${log_capped_at[$pid]:-} != "$position" ]] || continue
        log_capped_at[$pid]=$position
        if cp -f -- "$file" "$file.1" 2>/dev/null && : > "$file"; then
            trace log "${file##*/} reached $(( position >> 20 )) MiB while running: moved to ${file##*/}.1 and started again"
        fi
    done
    return 0
}
# Whether each server port answers now, in one program start with a 3 second limit.
port_report() {
    local states
    states=$(timeout 3 bash -c 'for p; do if : 2>/dev/null </dev/tcp/127.0.0.1/$p; then printf "%s:open " "$p"; else printf "%s:closed " "$p"; fi; done' \
        _ 27017 8080 2335 18084 18087 2336 2>/dev/null) || true
    trace "$1" "ports on 127.0.0.1: ${states:-none answered within 3 s}"
}
# The end of each service log: 40 lines and 6 KiB at most from each, 16 KiB in all, with URL queries, URL passwords and
# secret-looking values taken out.
log_tails() {
    local file line budget=16384 left
    [[ -n ${logs:-} ]] || return 0
    for file in "$logs/relay.log" "$logs/mongodb.log" "$logs/outbound-proxy.log" "$logs/p2p.log"; do
        [[ -s $file ]] && (( budget > 0 )) || continue
        left=6144
        trace tail "end of ${file##*/}:"
        while IFS= read -r line; do
            line=${line:0:400}
            (( left > 0 && budget > 0 )) || break
            left=$(( left - ${#line} - 1 )) budget=$(( budget - ${#line} - 1 ))
            trace tail "  ${file##*/}| $line"
        done < <(tail -n 40 -- "$file" 2>/dev/null | sed -E \
            -e 's%(://)[^/@[:space:]"]+@%\1<user>@%g' \
            -e 's%((https?|wss?)://[^[:space:]"?#]*)[?#][^[:space:]"]*%\1?<removed>%g' \
            -e 's%((pass(word)?|pwd|token|secret|cookie|authori[sz]ation|credential|session|signature|sig|key)"?[[:space:]]*[:=][[:space:]]*"?)[^"[:space:],;&}]+%\1<redacted>%Ig' 2>/dev/null)
    done
    return 0
}
# What a failure leaves in the log: where it happened (the function stack), what ran, how long the command had been running,
# each service and port, and the end of each service log. Once per process, in a subshell without the ERR trap and set -e, so
# nothing in it can stop the script early or report the failure twice.
crash_report() {
    [[ ${trace_on:-0} == 1 && -z ${crash_reported:-} ]] || return 0
    crash_reported=1
    ( trap - ERR; set +eu; crash_details "$@" ) || true
}
crash_details() {
    local index frames=
    describe_exit "$1"
    elapsed_since "$trace_began"
    trace fail "$exit_text at line $2 during step '$current_phase', ${elapsed_ms} ms into the command: ${3:0:400}${4:+ (${4:0:400})}"
    for (( index = 2; index < ${#FUNCNAME[@]}; index++ )); do
        frames+=" < ${FUNCNAME[index]} (called at line ${BASH_LINENO[index]})"
    done
    trace fail "functions:${frames:- none} | shell pid $$, process $BASHPID, parent $PPID"
    mem_info
    trace fail "MemAvailable $mem_available kB of $mem_total kB, swap free $swap_free of $swap_total kB"
    if [[ -n ${db_pid:-}${game_pid:-}${relay_pid:-}${outbound_pid:-} ]]; then
        services_snapshot fail
        port_report fail
    fi
    log_tails
}
# Who holds a TCP port that should be free: the matching sockets in /proc/net/tcp and tcp6 with their state and uid, where Android
# lets this user read them. Each socket's address is given only as its kind (loopback, private, any, ...) and port.
port_owner() {
    local hex file local_address state uid found=
    printf -v hex '%04X' "$1"
    for file in /proc/net/tcp /proc/net/tcp6; do
        { while read -r _ local_address _ state _ _ _ uid _; do
            [[ $local_address == *:"$hex" ]] || continue
            describe_proc_address "$local_address"
            found+=" ${file##*/} $described state $state uid $uid;"
        done < "$file"; } 2>/dev/null || true
    done
    trace port "port $1 is in use:${found:- no socket for it visible in /proc/net (Android can hide the sockets of other apps)};" \
        "this user is uid $EUID"
}
# Called on every supervisor tick: notes when the loop did not run for a while (Android froze or starved Termux, or the phone was
# in deep idle) and writes the health lines every 10 minutes. Builtins only.
supervisor_tick() {
    if (( SECONDS - ${tick_seen:-SECONDS} > 10 )); then
        trace svc "the supervisor did not run for $(( SECONDS - tick_seen )) s (Termux frozen or starved by Android, or deep idle)"
    fi
    tick_seen=$SECONDS
    (( SECONDS < ${health_due:-0} )) || health_report || true
}
# --- diagnostics: end ---
listening() { timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1" 2>/dev/null; }
# Sets silent_port to the first of the given ports that does not accept a connection, or to nothing when all of them do. The
# supervisor checks its ports every 10 seconds for hours, and under proot each program start is slow and costs the phone CPU
# time, so all the ports share one start instead of two programs each. The three seconds cover them all, so a connect that hangs
# (a full backlog) still cannot hold the supervisor up for longer. Each port that answers prints a dot, so the port that
# refused, or was still connecting when the time ran out, is the one after those dots. Three seconds, not one, because a slow phone
# can spend most of a second just starting bash under proot, and a port reported silent stops the whole server.
find_silent_port() {
    local answered started
    trace_clock
    started=$trace_us
    answered=$(timeout 3 bash -c 'for p; do : </dev/tcp/127.0.0.1/$p || exit; printf .; done' _ "$@" 2>/dev/null) || true
    silent_port=
    (( ${#answered} == $# )) || silent_port=${@:${#answered}+1:1}
    elapsed_since "$started"
    if [[ -n $silent_port ]]; then
        trace port "port check of $*: $silent_port did not answer ($elapsed_ms ms; ${#answered} answered before it)"
    elif (( elapsed_ms >= 1500 )); then
        trace port "port check of $* took $elapsed_ms ms"
    fi
}
# Sets busy_port to the first of the given ports that already accepts a connection, or to nothing. Checked before a start, under
# proot, where each program start is slow: one program checks them all. Only a connection that was made counts. When that program
# runs out of time (a connect that hangs, or a phone so slow that bash itself took that long), the ports it did not get to are
# checked one by one.
find_busy_port() {
    local answered port
    local -a seen
    busy_port=
    answered=$(timeout 3 bash -c 'for p; do if : </dev/tcp/127.0.0.1/$p; then printf "%s " "$p"; exit; fi; printf ". "; done; printf done' \
        _ "$@" 2>/dev/null) || true
    read -r -a seen <<< "$answered" || true
    if (( ${#seen[@]} )); then
        case ${seen[-1]} in
            done) return 0 ;;
            .) ;;
            *) busy_port=${seen[-1]}; return 0 ;;
        esac
    fi
    for port in "${@:${#seen[@]}+1}"; do
        if listening "$port"; then busy_port=$port; return 0; fi
    done
}
# A child that died stays a zombie until bash reaps it, and kill -0 still succeeds on it. The Ubuntu guest has no ps (procps is
# not installed), so the state comes from /proc: without it a crashed service looked alive until its wait ran out.
process_alive() {
    local stat
    kill -0 "$1" 2>/dev/null || return 1
    read -r stat < "/proc/$1/stat" 2>/dev/null || return 0
    [[ ${stat##*) } != Z* ]]
}
service_exited() {
    local name=$1 pid=$2 code=0 hint=
    # Read while it is still a zombie: once reaped, its /proc entry and how long it ran are gone.
    proc_info "$pid"
    wait "$pid" || code=$?
    describe_exit "$code"
    if [[ $name == MongoDB ]]; then
        case $code in
            2) hint='; MongoDB: invalid option' ;; 4) hint='; MongoDB: version incompatibility' ;;
            14) hint='; MongoDB: unrecoverable error (often storage full or damaged data files)' ;;
            45) hint='; MongoDB: could not open a file' ;; 48) hint='; MongoDB: network error, usually the port is in use' ;;
            62) hint='; MongoDB: data files from an incompatible version' ;;
            100) hint='; MongoDB: uncaught exception (often a database folder it cannot lock or write)' ;;
        esac
    elif [[ $name == AscNet ]] && (( code > 128 )); then
        printf -v hint '; for .NET this can also be host error 0x800080%02x' "$(( code & 255 ))"
    fi
    trace svc "$name (pid $pid) ended after ${p_age}s, state $p_state: $exit_text$hint"
    die "$name exited unexpectedly (exit $code)."
}
# Sets ports_up to how many of the given ports, from the first on, accept a connection. Under proot every program start is slow
# and takes CPU time from the services that are starting, so one program checks them every 0.05 s for up to $1 seconds, until
# they all answer, process $2 ends or a stop is asked for. Its timeout also ends a connect that hangs (a full backlog). Without
# the nap pipe there is no way to wait inside it without starting a program: it then checks once.
poll_ports() {
    local window=$1 pid=$2 answered
    shift 2
    [[ -n ${nap_fd:-} ]] || window=0
    answered=$(timeout $(( window + 2 )) bash -c '
        window=$1 pid=$2 stop=$3 fd=$4
        shift 4
        now=${EPOCHREALTIME/[^0-9]/}
        end=$(( now + window * 1000000 )) up=0
        while :; do
            while (( up < $# )); do
                : </dev/tcp/127.0.0.1/${@:up+1:1} || break
                up=$((up + 1))
                printf .
            done
            (( up < $# )) || exit 0
            kill -0 "$pid" && { read -r state < "/proc/$pid/stat" || state=; } && [[ ${state##*) } != Z* ]] || exit 0
            [[ -z $stop || ! -e $stop ]] || exit 0
            now=${EPOCHREALTIME/[^0-9]/}
            (( now < end )) || exit 0
            read -r -t 0.05 -u "$fd" _
        done' _ "$window" "$pid" "${control:+$control/stop}" "${nap_fd:-0}" "$@" 2>/dev/null) || true
    ports_up=${#answered}
}
# Waits while the service's process lives until all its ports answer (see poll_ports). A service that dies is reported at
# once, so the limit only catches one that hangs: a slow phone, or MongoDB recovering after Android killed it, is given time.
wait_listening() {
    local name=$1 pid=$2 limit=$3 deadline=$((SECONDS + $3)) started checks=0 ready=0 up
    shift 3
    local -a ports=("$@")
    trace_clock
    started=$trace_us
    trace svc "$name (pid $pid): waiting up to ${limit}s for port $*"
    while :; do
        poll_ports 1 "$pid" "${ports[@]:ready}"
        up=$ports_up
        if (( up )); then elapsed_since "$started"; fi
        for (( ; up > 0; up-- )); do
            trace svc "$name (pid $pid): port ${ports[ready]} answered after $elapsed_ms ms ($checks checks before)"
            ready=$((ready + 1))
        done
        (( ready < ${#ports[@]} )) || return 0
        process_alive "$pid" || service_exited "$name" "$pid"
        # A stop asked for meanwhile (the launcher gave up on a slow start) ends the start now, through the exit trap,
        # instead of after the wait: until then the runtime lock stays held and the next start fails as busy.
        if [[ -n ${control:-} && -e $control/stop ]]; then
            trace stop "$name (pid $pid): a stop was requested while waiting for port ${ports[ready]}: stopping the start"
            exit 0
        fi
        if (( SECONDS >= deadline )); then
            proc_info "$pid"
            elapsed_since "$started"
            trace svc "$name (pid $pid): port ${ports[ready]} still silent after $elapsed_ms ms and $checks checks; state $p_state," \
                "rss $p_rss kB, cpu ${p_cpu}s, threads $p_threads"
            return 1
        fi
        checks=$((checks + 1))
        [[ -n ${nap_fd:-} ]] || nap 0.2
    done
}
# Waits $1 seconds without starting a process. The supervisor checks its services twice a second for hours, and under proot
# every new process (sleep included) is slow to start and costs the phone CPU time, so once open_nap has run the wait is a
# read, with a timeout, from a pipe that nobody writes to. Before that, or where the pipe could not be made, it is sleep.
nap() {
    if [[ -n ${nap_fd:-} ]]; then
        read -r -t "$1" -u "$nap_fd" _ || true
    else
        sleep "$1"
    fi
}
open_nap() {
    local dir
    nap_fd=
    dir=$(mktemp -d "$base/.nap.XXXXXXXX") || return 0
    if mkfifo -m 600 "$dir/nap" 2>/dev/null; then exec {nap_fd}<> "$dir/nap" || nap_fd=; fi
    rm -rf -- "$dir"
}
phase() {
    local step_ms
    current_phase=$1
    printf 'phase=%s status=%s\n' "$1" "${2:-ok}"
    elapsed_since "$step_began"
    step_ms=$elapsed_ms step_began=$trace_us
    elapsed_since "$trace_began"
    trace step "begins: $1 (${2:-ok}); '$step_previous' took $step_ms ms; $elapsed_ms ms since the command started"
    step_previous=$1
}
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
    trace_clock
    local started=$trace_us
    curl -sS --connect-timeout 5 --max-time 10 -o /dev/null -I "$url" 2>/dev/null || code=$?
    elapsed_since "$started"
    trace net "$what: HEAD $host -> curl exit $code after $elapsed_ms ms (0 ok, 6 name not resolved, 7 no connection," \
        "28 timed out, 35 TLS failed, 60 certificate rejected)"
    case $code in
        6) die "Network check failed: could not resolve host $host ($what). Connect to the internet and try again." ;;
        5|7) die "Network check failed: failed to connect to $host ($what). Connect to the internet and try again." ;;
        28) die "Network check failed: timed out connecting to $host ($what). Connect to the internet and try again." ;;
    esac
}

# Termux packages from the release (runtime/termux, a flat apt repository): nothing is downloaded, so a first install works
# offline and behind a broken mirror. A package that is already installed at the same or a newer version is left alone;
# an older dependency is brought up to the bundled one. If the bundle is missing or apt refuses, `pkg` is tried as before.
termux_install() {
    local repo=$script_dir/runtime/termux state status=0 started apt_code=0
    trace_clock
    started=$trace_us
    trace pkg "Termux packages wanted: $*; bundled repository: $( [[ -s $repo/Packages ]] && echo present || echo absent )"
    if [[ -s $repo/Packages ]] && command -v apt-get >/dev/null && state=$(mktemp -d); then
        printf 'deb [trusted=yes] file:%s ./\n' "$repo" > "$state/sources.list"
        mkdir -p "$state/lists/partial"
        local -a apt=(-o Dir::Etc::sourcelist="$state/sources.list" -o Dir::Etc::sourceparts=- -o Dir::State::lists="$state/lists"
            -o Acquire::Languages=none -o APT::Get::List-Cleanup=false)
        # Termux closed during an earlier install leaves dpkg half done, and apt then refuses everything until
        # `dpkg --configure -a` has run: finish that first (it does nothing when there is nothing to finish).
        dpkg_finish
        if apt-get "${apt[@]}" update >/dev/null 2>&1 \
            && DEBIAN_FRONTEND=noninteractive apt-get "${apt[@]}" install -y --no-install-recommends \
                -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold "$@"; then
            elapsed_since "$started"
            trace pkg "installed from the bundled repository in $elapsed_ms ms: $*"
            rm -rf -- "$state"
            return 0
        else
            apt_code=$?
        fi
        elapsed_since "$started"
        trace pkg "bundled install failed (apt-get exit $apt_code) after $elapsed_ms ms; falling back to pkg"
        rm -rf -- "$state"
        printf '%s\n' 'Bundled Termux packages could not be installed; downloading them instead.' >&2
    fi
    pkg install -y "$@" || status=$?
    elapsed_since "$started"
    trace pkg "pkg install $*: exit $status after $elapsed_ms ms"
    return "$status"
}

# Packages left unpacked but not configured by an install that was cut off (Termux swiped away, the phone restarted) are
# configured now, with the configuration files kept as they are. Used in Termux and in the guest alike.
dpkg_finish() {
    local audit
    audit=$(dpkg --audit 2>/dev/null) || true
    [[ -n $audit ]] || return 0
    trace pkg "dpkg reports an interrupted install: ${audit:0:600}"
    printf '%s\n' 'Finishing a package install that was interrupted.' >&2
    DEBIAN_FRONTEND=noninteractive timed 'dpkg --configure -a' dpkg --force-confdef --force-confold --configure -a
}

# The release carries the Ubuntu 24.04 image (an OCI archive, the one the guest packages were resolved against), which
# proot-distro 5 installs from a local path: no Docker Hub, no network, no pull limit. Its SHA-256 is checked first; a missing
# or damaged image, or a proot-distro that refuses it, falls back to pulling ubuntu:24.04 as before.
install_ubuntu() {
    local image=$script_dir/runtime/termux/rootfs/ubuntu-24.04.oci.tar.gz digest
    if [[ -s $image && -s $image.sha256 ]]; then
        digest=$(sha256sum < "$image" | cut -d' ' -f1)
        trace distro "bundled Ubuntu image sha256 $digest, expected $(cut -d' ' -f1 < "$image.sha256" 2>/dev/null || true)"
        if [[ $digest == "$(cut -d' ' -f1 < "$image.sha256")" ]]; then
            # A failed install leaves nothing under the name (proot-distro builds in a staging folder and renames it).
            timed 'proot-distro install (bundled image)' proot-distro install "$image" --name "$distro" && return 0
            printf '%s\n' 'The bundled Ubuntu image could not be installed; downloading it instead.' >&2
        else
            printf '%s\n' 'The bundled Ubuntu image is damaged; downloading it instead.' >&2
        fi
    fi
    trace distro "bundled Ubuntu image: $( [[ -s $image ]] && echo present || echo missing ), checksum file: $( [[ -s $image.sha256 ]] && echo present || echo missing )"
    need_network 'Ubuntu image' https://registry-1.docker.io/v2/
    timed 'proot-distro install (download)' proot-distro install ubuntu:24.04 --name "$distro"
}

ensure_distro() {
    local login_error listing started
    trace_clock
    started=$trace_us
    if login_error=$(proot-distro login "$distro" -- /usr/bin/true 2>&1); then
        elapsed_since "$started"
        trace distro "$distro: a test login worked in $elapsed_ms ms"
        return 0
    fi
    elapsed_since "$started"
    trace distro "$distro: a test login failed after $elapsed_ms ms: ${login_error:0:800}"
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
    # proot-distro 4 (a shell script, on phones that installed it long ago) has neither image installs nor --name: bring
    # it up to the bundled version 5 first, which also takes over containers it installed.
    head -n 1 "$(command -v proot-distro)" 2>/dev/null | grep -q python || termux_install proot-distro
    install_ubuntu
}

install_python_runtime() {
    local venv=$1
    python3 -c 'import platform, sys; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"'
    [[ -s /mnt/mod-builder/wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl ]] || die 'UnityPy ARM64 wheel is missing.'
    [[ -s /mnt/mod-builder/requirements.lock ]] || die 'Python dependency lock is missing.'
    timed 'python3 -m venv' python3 -m venv "$venv" || die "Could not create the Python environment."
    # Every wheel is in the release: nothing is downloaded, so this works where the guest cannot resolve names.
    timed 'pip install (bundled wheels)' "$venv/bin/python" -m pip install --disable-pip-version-check --no-index --find-links /mnt/mod-builder/wheels \
        --progress-bar off --require-hashes -r /mnt/mod-builder/requirements.lock
}

verify_runtime() {
    local target=$1 venv=${2:-$1/.venv}
    [[ -s $target/AscNet.dll && -f $target/relay.py && -d $target/Configs && -d $target/table ]] \
        || die 'Server runtime is incomplete.'
    [[ -x $target/mongo/usr/bin/mongod ]] || die 'MongoDB runtime is missing.'
    timed 'mongod --version' "$target/mongo/usr/bin/mongod" --version >/dev/null || die "MongoDB cannot run."
    timed 'python runtime check' "$venv/bin/python" -c 'import platform, sys, importlib.metadata; import Crypto, UnityPy, mitmproxy; assert sys.version_info[:2] == (3, 12) and platform.machine() in ("aarch64", "arm64"), "Python 3.12 ARM64 is required"; assert importlib.metadata.version("UnityPy") == "1.25.2", "Incorrect UnityPy version"' \
        || die "Python runtime verification failed."
    timed 'pip check' "$venv/bin/python" -m pip check || die "Python dependencies are incomplete."
    timed 'dotnet --list-runtimes' dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 8\.' || die '.NET 8 ASP.NET runtime is missing.'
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
    local started
    trace_clock
    started=$trace_us
    trace pkg "guest system packages: check_only=$check_only"
    mkdir -p "$state/lists/partial"
    printf 'deb [trusted=yes] file:%s ./\n' "$repo" > "$state/sources.list"
    local -a apt=(-o Dir::Etc::sourcelist="$state/sources.list" -o Dir::Etc::sourceparts=- -o Dir::State::lists="$state/lists"
        -o Acquire::AllowInsecureRepositories=true -o Acquire::Languages=none -o APT::Sandbox::User=root -o Acquire::Retries=0)
    if ! python3 -c 'import hashlib, json' 2>/dev/null; then
        trace pkg "python3 with hashlib and json is missing in the guest: the release packages are installed first"
        (( ! check_only )) || return 42
        phase 'Installing system packages' running
        dpkg_finish
        timed 'apt-get update (release packages)' apt-get "${apt[@]}" update
        read -r -a roots < "$repo/install-roots.txt"
        DEBIAN_FRONTEND=noninteractive timed 'apt-get install (release roots)' apt-get "${apt[@]}" install -y --reinstall --no-install-recommends "${roots[@]}"
        hash -r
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
    elapsed_since "$started"
    trace pkg "release manifest and package files checked, $elapsed_ms ms so far"
    while IFS=$'\t' read -r name version file; do
        installed=$(dpkg-query -W -f='${Status} ${Version}' "$name" 2>/dev/null) || installed=
        if [[ $installed != "install ok installed $version" ]] \
            || ! verification=$(dpkg --verify "$name") \
            || [[ -n $(awk '$1 == "missing" && $2 ~ "^/usr/share/(doc|man)(/|$)" { next } $2 != "c" { print }' <<< "$verification") ]]; then
            repairs+=("$repo/$file")
            trace pkg "needs repair: $name (want $version, have ${installed:-nothing})"
        fi
    done <<< "$rows"
    elapsed_since "$started"
    trace pkg "installed packages verified against the manifest in $elapsed_ms ms: ${#repairs[@]} to repair"
    if (( ${#repairs[@]} )); then
        (( ! check_only )) || return 42
        phase 'Installing system packages' running
        dpkg_finish
        timed 'apt-get update (release packages)' apt-get "${apt[@]}" update
        DEBIAN_FRONTEND=noninteractive timed 'apt-get install (repairs)' apt-get "${apt[@]}" install -y --reinstall --allow-downgrades --no-install-recommends "${repairs[@]}"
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
    if ! flock -n 9; then
        # A concurrent install or start cannot get here (the Termux side holds the runtime lock), so the holder is a server
        # whose Termux session was closed: without this, every update would end as "busy" until the phone restarts.
        control=/mnt/infinite-loop-control
        [[ -d $control ]] || die 'The server is running or being installed.'
        take_over_run_lock 'The server is running or being installed.'
        rm -f -- "$control/runtime-state"
    fi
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
        trace unpack "the server and MongoDB were unpacked in Termux already"
        rm -f -- "$stage/.unpacked"
    else
        trace unpack "unpacking the server and MongoDB in the guest (the Termux side did not)"
        rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"
        mongo=$(python3 -c 'import json, sys; p = json.load(open(sys.argv[1]))["mongodb"]; print(p["file"], p["sha256"], p["version"], sep="\t")' /mnt/guest-debs/MANIFEST.json)
        IFS=$'\t' read -r deb expected version <<< "$mongo"
        [[ $deb == mongodb-org-server_*_arm64.deb && $deb != */* ]] || die 'Invalid MongoDB package filename.'
        deb=/mnt/guest-debs/$deb
        [[ -f $deb ]] || die 'MongoDB package is missing from the release.'
        [[ $(sha256sum < "$deb" | cut -d' ' -f1) == "$expected" && $(dpkg-deb -f "$deb" Version) == "$version" ]] \
            || die 'MongoDB package does not match the release manifest.'
        timed 'dpkg-deb -x (MongoDB)' dpkg-deb -x "$deb" "$stage/mongo"
        mkdir "$stage/server"
        timed 'tar -x (server)' tar -xzf "$payload" --no-same-owner -C "$stage/server"
        [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table ]] \
            || die 'Server build is incomplete.'
        mv "$stage/mongo" "$stage/server/mongo"
    fi
    [[ ! -f $stage/server/ascnet-p2p-aarch64 ]] || chmod 0700 "$stage/server/ascnet-p2p-aarch64"
    # The Python runtime depends only on the dependency lock (it holds the hash of every bundled wheel): an update that
    # did not change it keeps the existing runtime instead of reinstalling it.
    local lock_hash old_venv=
    lock_hash=$(sha256sum < /mnt/mod-builder/requirements.lock | cut -d' ' -f1)
    old_venv=$(readlink -f -- "$previous/.venv" 2>/dev/null || true)
    trace python "dependency lock sha256 $lock_hash; previous runtime ${old_venv:-none} (its lock" \
        "$(cat "$old_venv/.runtime-lock" 2>/dev/null || echo unknown))"
    # Only a runtime kept under venvs/ is reusable (one inside the old app folder goes away with it), and verify_runtime
    # may call die (exit), so it runs in a subshell.
    if [[ $old_venv == "$base"/venvs/* && -x $old_venv/bin/python && $(cat "$old_venv/.runtime-lock" 2>/dev/null) == "$lock_hash" ]] \
        && (verify_runtime "$stage/server" "$old_venv") >/dev/null 2>&1; then
        phase 'Reusing Python runtime' running
        trace python "reusing $old_venv"
        ln -s "$old_venv" "$stage/server/.venv"
    else
        phase 'Installing Python packages' running
        mkdir -p "$base/venvs"
        new_venv=$(mktemp -d "$base/venvs/runtime.XXXXXXXX")
        trace python "installing a new runtime in $new_venv"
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

# Sets stopped_code to the exit status of the process it waited for.
# Waits up to $2 seconds for process $1 to end. Each check is builtins only, so with the nap pipe it looks every 0.05 s: a stop
# (the player's, a restart's or an update's) waits for each service in turn, and most end within moments of SIGTERM.
wait_until_stopped() {
    local pid=$1 deadline=$((SECONDS + $2))
    stopped_code=
    while process_alive "$pid"; do
        (( SECONDS < deadline )) || return 1
        if [[ -n ${nap_fd:-} ]]; then nap .05; else nap .2; fi
    done
    stopped_code=0
    wait "$pid" || stopped_code=$?
}

stop_child() {
    local name=$1 pid=$2 started how=SIGTERM
    [[ -n $pid ]] || return 0
    trace_clock
    started=$trace_us
    stopped_code=
    if process_alive "$pid"; then
        service_line stop "$name, before stopping it:" "$pid"
        kill -TERM "$pid" 2>/dev/null || true
        if ! wait_until_stopped "$pid" 5; then
            how='SIGTERM, then SIGKILL after 5 s'
            trace stop "$name (pid $pid) still runs 5 s after SIGTERM: sending SIGKILL"
            kill -KILL "$pid" 2>/dev/null || true
            wait_until_stopped "$pid" 2 || printf 'Could not stop %s (PID %s)\n' "$name" "$pid" >&2 || true
        fi
    else
        how='nothing (it had already ended)'
        stopped_code=0
        wait "$pid" || stopped_code=$?
    fi
    elapsed_since "$started"
    if [[ -z $stopped_code ]]; then
        trace stop "$name (pid $pid) could not be stopped ($how; $elapsed_ms ms)"
    else
        describe_exit "$stopped_code"
        trace stop "$name (pid $pid) stopped in $elapsed_ms ms; sent $how; $exit_text"
    fi
}

# Called with run.lock open on fd 9 and held by someone else. Install, start, relay-only and maintenance each take the
# Termux-side runtime lock before entering the guest, and only one of them runs at a time, so a server still holding
# run.lock was left behind when Android closed its Termux session. Ask it to stop and take over; $1 is the refusal if it
# does not let go in time.
take_over_run_lock() {
    printf 'Stopping the server left running by a closed Termux session.\n' >&2
    trace_clock
    local takeover_began=$trace_us request=
    trace stop "run.lock is held by an earlier server (a closed Termux session): asking it to stop (takeover)"
    printf 'takeover\n' > "$control/stop"
    flock -w "${INFINITE_LOOP_TAKEOVER_SECONDS:-60}" 9 || die "$1"
    elapsed_since "$takeover_began"
    # A stop the player asked for meanwhile empties the file: it stays, and a start then ends at once. The old server
    # usually removes the file as it exits, so it may be gone (and reading a missing file would end this command).
    [[ ! -s $control/stop ]] || read -r request < "$control/stop" || true
    trace stop "the earlier server let go of run.lock after $elapsed_ms ms; stop request now:" \
        "$( [[ -e $control/stop ]] && echo "present (${request:-empty: the player asked to stop})" || echo absent)"
    [[ $request != takeover ]] || rm -f -- "$control/stop"
}

runtime_control() {
    control=/mnt/infinite-loop-control
    logs=/mnt/infinite-loop-logs
    [[ -d $logs ]] || logs=$base
    mkdir -p "$base"
    exec 9>"$base/run.lock"
    if ! flock -n 9; then take_over_run_lock 'Already running.'; fi
    rm -f -- "$control/runtime-state" "$control/account-recovered"
    trace guest "app $app ($( [[ -s $app/.runtime-verified ]] && echo verified at install || echo not verified yet));" \
        "logs in $logs$( [[ $logs == "$base" ]] && echo ' (shared folder not mounted)' || true)"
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
    trace state "runtime state published: $1"
}

start_database() {
    local mongod=$app/mongo/usr/bin/mongod
    local passfile=$control/db-password
    if [[ -s $passfile ]]; then
        local credential_bytes
        credential_bytes=$(od -An -v -tx1 "$passfile" | tr -d ' \n') || die 'Could not read the MongoDB credential.'
        if [[ ! $credential_bytes =~ ^(3[0-9]|6[1-6]){64}(0a)*$ ]]; then
            trace db "the database credential file is malformed ($(( ${#credential_bytes} / 2 )) bytes, not 64 hex digits):" \
                "it is set aside and the database user is set up again"
            local invalid_credential marker=$control/db-initialized
            rm -f -- "$marker"
            invalid_credential=$(mktemp "$control/.db-password-invalid.XXXXXXXX")
            mv -T -- "$passfile" "$invalid_credential"
            chmod 600 "$invalid_credential"
        fi
    fi
    mkdir -p "$base/db"
    phase 'Starting MongoDB' running
    trace db "credential file: $( [[ -s $passfile ]] && echo present || echo absent); database user set up:" \
        "$( [[ -s $control/db-initialized ]] && echo yes || echo no)"
    if [[ ! -s $control/db-initialized || ! -s $passfile ]]; then
        # The initial user is installed over a filesystem socket in Termux's private data directory.
        # Never expose an unauthenticated TCP port while upgrading an existing database.
        local socket=$control/bootstrap.sock
        rm -f -- "$socket"
        if [[ ! -s $passfile ]]; then
            (umask 077; head -c 32 /dev/urandom | od -An -v -tx1 | tr -d ' \n' > "$passfile.tmp")
            mv -T -- "$passfile.tmp" "$passfile"
        fi
        "$mongod" --bind_ip "$socket" --nounixsocket --dbpath "$base/db" 3>&- 8>&- 9>&- >> "$logs/mongodb.log" 2>&1 &
        db_pid=$!
        trace_clock
        local bootstrap_began=$trace_us
        trace db "MongoDB started on its private socket to set up the database user: pid $db_pid"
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
            elapsed_since "$bootstrap_began"
            trace db "setting up the database user failed after $elapsed_ms ms"
            process_alive "$db_pid" || service_exited MongoDB "$db_pid"
            die "MongoDB authentication setup failed. See $logs/mongodb.log."
        fi
        elapsed_since "$bootstrap_began"
        trace db "database user set up in $elapsed_ms ms; stopping the private MongoDB"
        kill -TERM "$db_pid" 2>/dev/null || true
        local stop_deadline=$((SECONDS + 30))
        while process_alive "$db_pid"; do
            (( SECONDS < stop_deadline )) || die 'MongoDB authentication setup did not stop cleanly.'
            nap .2
        done
        if ! wait "$db_pid"; then
            db_pid=
            die 'MongoDB authentication setup did not stop cleanly.'
        fi
        db_pid=
        elapsed_since "$bootstrap_began"
        trace db "the private MongoDB stopped; set-up took $elapsed_ms ms in all"
        rm -f -- "$socket"
        printf "ready\n" > "$control/db-initialized"
    fi
    # One player's data is tiny: the default cache (half the phone's RAM) only invites Android to kill Termux under memory
    # pressure, and the diagnostic data collector is a thread that writes to the flash for nothing.
    "$mongod" --auth --bind_ip 127.0.0.1 --port 27017 --wiredTigerCacheSizeGB 0.25 \
        --setParameter diagnosticDataCollectionEnabled=false \
        --dbpath "$base/db" --nounixsocket 3>&- 8>&- 9>&- >> "$logs/mongodb.log" 2>&1 &
    db_pid=$!
    trace svc "MongoDB started: pid $db_pid (127.0.0.1:27017, cache 0.25 GB, log ${logs##*/}/mongodb.log)"
    wait_listening MongoDB "$db_pid" 180 27017 \
        || die "MongoDB did not start. See $logs/mongodb.log."
    phase 'MongoDB online'
}

# The relay does not need MongoDB, so guest_start spawns it first and only waits for it after the database and the account
# check, instead of starting it afterwards. Ports are polled every 0.2 s: a service that is up is noticed at once.
relay_spawn() {
    local mode=regular helper
    if [[ -n ${outbound_proxy:-} ]]; then
        helper=${app%/*}/runtime/outbound_proxy.py
        [[ -f $helper ]] || helper=$app/outbound_proxy.py
        [[ -f $helper ]] || die 'Update the server before enabling the outbound proxy.'
        outbound_port=18087
        listening "$outbound_port" && die "Port $outbound_port is already in use."
        "$app/.venv/bin/python" "$helper" "$outbound_proxy" "$outbound_port" 3>&- 8>&- 9>&- >> "$logs/outbound-proxy.log" 2>&1 &
        outbound_pid=$!
        describe_address "$outbound_proxy"
        trace svc "Outbound proxy started: pid $outbound_pid (port $outbound_port, upstream $described, helper ${helper#"${app%/*}"/})"
        wait_listening 'Outbound proxy' "$outbound_pid" 60 "$outbound_port" || die 'Outbound proxy did not start.'
        process_alive "$outbound_pid" || service_exited 'Outbound proxy' "$outbound_pid"
        mode="upstream:http://127.0.0.1:$outbound_port"
    fi
    relay_args=("$1" "$2" "$mode")
    relay_launch
}

relay_launch() {
    local -a tls_args=(--ignore-hosts '.*')
    local relay_https=${CRADLE_RELAY_HTTPS:-0}
    if [[ $relay_https == 1 ]]; then
        # Requires a rooted Android device with the mitmproxy CA installed in the system trust store.
        tls_args=(--allow-hosts '^(prod-zspns-txcdn\.kurogame\.com|prod-zspns-volccdn\.kurogame\.com|prod-zspnsalicdn\.kurogame\.com|sdkapi\.kurogame\.com|sdkapi\.kurogame\.xyz)(:443)?$')
    fi
    CRADLE_PUBLIC_SERVER=${relay_args[0]} CRADLE_RELAY_MODE=${relay_args[1]} CRADLE_RELAY_HTTPS=$relay_https \
        "$app/.venv/bin/mitmdump" --quiet \
        --mode "${relay_args[2]}" --listen-host 127.0.0.1 --listen-port 18084 "${tls_args[@]}" --scripts "$app/relay.py" \
        3>&- 8>&- 9>&- >> "$logs/relay.log" 2>&1 &
    relay_pid=$!
    trace svc "Relay started: pid $relay_pid (mitmdump on 127.0.0.1:18084, ${relay_args[1]} mode, ${relay_args[2]}, https=$relay_https)"
}

# The relay is only a forwarder with no state, so when it exits or stops listening it is started again (three times at most,
# counted afresh after ten quiet minutes) instead of taking the database and the game server down with it. Its port is checked
# by the loop's find_silent_port, together with the others.
relay_check() {
    local tick=$1 code=0 reason='its process ended'
    if kill -0 "$relay_pid" 2>/dev/null && { (( tick % 10 )) || process_alive "$relay_pid"; } \
        && [[ ${silent_port:-} != 18084 ]]; then
        return 0
    fi
    if process_alive "$relay_pid"; then
        reason='its port 18084 stopped answering'
        stop_child Relay "$relay_pid"
    else
        proc_info "$relay_pid"
        reason+=" after ${p_age}s"
        wait "$relay_pid" 2>/dev/null || code=$?
    fi
    relay_restarts_total=$(( ${relay_restarts_total:-0} + 1 ))
    describe_exit "$code"
    trace svc "Relay (pid $relay_pid) failed: $reason, $exit_text; restarts in the last 10 minutes before this one:" \
        "${relay_restarts:-0} (limit 3); since the server started: $relay_restarts_total"
    (( SECONDS - relay_restarted_at < 600 )) || relay_restarts=0
    (( relay_restarts < 3 )) || die "Relay exited unexpectedly (exit $code) and did not stay up after 3 restarts. See $logs/relay.log."
    relay_restarts=$((relay_restarts + 1))
    relay_restarted_at=$SECONDS
    printf 'Relay stopped (exit %s); starting it again (%s of 3).\n' "$code" "$relay_restarts" >&2
    relay_launch
    relay_wait
}

relay_wait() {
    wait_listening Relay "$relay_pid" 60 18084 || die "Relay did not start. See $logs/relay.log."
    # The port can belong to something else: the relay itself must still be running.
    process_alive "$relay_pid" || service_exited Relay "$relay_pid"
    phase 'Relay online'
}

relay_start() {
    relay_spawn "$1" "$2"
    relay_wait
}

# Online play: AscNet.P2P carries chat, friends, rankings and the guild dorm to other players. It runs only while the launcher's
# Online switch is on, and it is never needed to play: whatever goes wrong with it is logged and the game goes on offline.
p2p_port=2336
p2p_spawn() {
    p2p_helper=$app/ascnet-p2p-aarch64
    [[ -x $p2p_helper ]] || p2p_helper=${app%/*}/runtime/ascnet-p2p-aarch64
    if [[ ! -x $p2p_helper ]]; then
        printf 'Online play is not in this runtime: playing offline.\n' >&2
        return 0
    fi
    if listening "$p2p_port"; then
        port_owner "$p2p_port"
        printf 'Online play is off: port %s is in use.\n' "$p2p_port" >&2
        return 0
    fi
    # The identity friends know this player by lives beside the database, where updates leave it alone.
    if ! (umask 077; mkdir -p "$base/p2p"); then
        printf 'Online play is off: its folder could not be made.\n' >&2
        return 0
    fi
    p2p_wanted=1
    p2p_launch
}

p2p_launch() {
    NO_COLOR=1 "$p2p_helper" --port "$p2p_port" --data-dir "$base/p2p" 3>&- 8>&- 9>&- >> "$logs/p2p.log" 2>&1 &
    p2p_pid=$!
    p2p_started_at=$SECONDS
    trace svc "Online play started: pid $p2p_pid (127.0.0.1:$p2p_port, log ${logs##*/}/p2p.log)"
}

# Every supervisor tick. An ended process is started again, after 5 seconds the first three times and then every 10 minutes.
p2p_check() {
    [[ ${p2p_wanted:-0} == 1 ]] || return 0
    if [[ -e $control/offline ]]; then
        p2p_wanted=0
        stop_child 'Online play' "$p2p_pid"
        p2p_pid=
        rm -f -- "$control/offline" || true
        trace svc "Online play was switched off; the server goes on offline"
        return 0
    fi
    if [[ -n $p2p_pid ]]; then
        if kill -0 "$p2p_pid" 2>/dev/null && { (( $1 % 10 )) || process_alive "$p2p_pid"; }; then return 0; fi
        local code=0
        wait "$p2p_pid" 2>/dev/null || code=$?
        (( SECONDS - p2p_started_at < 600 )) || p2p_failures=0
        p2p_failures=$((p2p_failures + 1))
        p2p_retry_at=$(( SECONDS + (p2p_failures > 3 ? 600 : 5) ))
        describe_exit "$code"
        trace svc "Online play (pid $p2p_pid) ended after $(( SECONDS - p2p_started_at ))s: $exit_text; failure $p2p_failures, next start in" \
            "$(( p2p_retry_at - SECONDS ))s; the server goes on"
        p2p_pid=
    fi
    (( SECONDS < p2p_retry_at )) || p2p_launch
}

# Stopping the services comes first: the lines on why and how come after it, so that nothing in them can keep a service
# running. (SIGPIPE is ignored, see supervise_services, so a log line whose reader has gone fails quietly.)
cleanup_services() {
    local result=$?
    trap - EXIT INT TERM HUP
    trap '' INT TERM HUP PIPE
    local began request= reason console= stopping_at=$SECONDS
    trace_clock
    began=$trace_us
    if [[ -n ${stop_signal:-} ]]; then
        reason="the supervisor received $stop_signal"
    elif [[ -e $control/stop ]]; then
        { read -r request < "$control/stop"; } 2>/dev/null || true
        if [[ $request == takeover ]]; then reason='a new start took over (stop file: takeover)'
        else reason='a stop was requested (setup.sh stop, from the launcher)'; fi
    elif (( result != 0 )); then
        reason='a failure'
    else
        reason='the command ended'
    fi
    describe_exit "$result"
    rm -f -- "$control/runtime-state" || true
    if [[ -n $game_pid ]] && process_alive "$game_pid"; then
        console="; AscNet (pid $game_pid) was asked to shut down through its console"
        if ! timeout 1 bash -c 'printf "shutdown\n"' >&3; then console+=', which did not take the command'
        elif ! wait_until_stopped "$game_pid" 5; then console+=' and did not shut down within 5 s'
        else console+=' and shut down'; fi
    fi
    stop_child AscNet "$game_pid"
    stop_child 'Online play' "${p2p_pid:-}"
    stop_child Relay "$relay_pid"
    stop_child 'Outbound proxy' "$outbound_pid"
    stop_child MongoDB "$db_pid"
    trace stop "shut down after ${stopping_at}s because of $reason; supervisor $exit_text$console"
    if [[ -n $fifo ]]; then
        exec 3>&-
        rm -f -- "$fifo/commands" || true
        rmdir "$fifo" || true
    fi
    rm -f -- "$control/stop" || true
    elapsed_since "$began"
    trace stop "all services stopped in $elapsed_ms ms"
    exit "$result"
}

supervise_services() {
    db_pid= game_pid= relay_pid= outbound_pid= p2p_pid= fifo= relay_restarts=0 relay_restarted_at=0
    p2p_wanted=0 p2p_failures=0 p2p_started_at=0 p2p_retry_at=0
    relay_args=()
    relay_restarts_total=0 stop_signal= health_due=$(( SECONDS + 600 ))
    trap cleanup_services EXIT
    # The supervisor's output and log lines go through a pipe (tee, then the launcher's reader). If the far end of it goes
    # away, a write would kill the supervisor with SIGPIPE, without its EXIT trap, and leave the services running with
    # nobody to stop them. Ignored, the write just fails. The services inherit this, which changes nothing for them:
    # MongoDB, .NET and Python ignore SIGPIPE themselves.
    trap '' PIPE
    trap 'stop_signal=SIGINT; exit 0' INT
    trap 'stop_signal=SIGTERM; exit 0' TERM
    trap 'stop_signal=SIGHUP; exit 0' HUP
    open_nap
    trace guest "supervisor pid $BASHPID; waits $( [[ -n $nap_fd ]] && echo 'by a timed read (no process per wait)' || echo 'by running sleep')"
}

# A supervisor that was killed (Termux swiped away or stopped by Android) can leave its services running and holding the
# ports, and every later start would stop at "port in use" until the phone restarts. run.lock is held now, and the services
# never inherit it, so any process still running this runtime's database, game server, relay or proxy is such an orphan:
# it is stopped the way the supervisor would have stopped it. Nothing else is touched.
# It runs before every start, through every process this app can see, and under proot each program start is slow: the
# command lines are read with builtins (one NUL-separated argument per element), so the scan starts no program.
reclaim_orphans() {
    local entry pid command environment stat kind argument found=() kinds=()
    local -a arguments
    for entry in /proc/[0-9]*; do
        pid=${entry#/proc/}
        [[ $pid != "$$" && $pid != "$BASHPID" ]] || continue
        { mapfile -d '' -t arguments < "$entry/cmdline"; } 2>/dev/null || continue
        command=$'\n'
        for argument in "${arguments[@]}"; do command+=$argument$'\n'; done
        case $command in
            *$'\n--dbpath\n'"$base/db"$'\n'*) kind=MongoDB ;;
            *$'\n--listen-port\n18084\n'*relay.py*) kind=Relay ;;
            *outbound_proxy.py$'\n'*$'\n18087'*) kind='Outbound proxy' ;;
            *ascnet-p2p-aarch64$'\n--port\n2336\n--data-dir\n'"$base/p2p"$'\n'*) kind='Online play' ;;
            *$'\n./AscNet.dll\n--urls\nhttp://127.0.0.1:8080'*)
                { mapfile -d '' -t arguments < "$entry/environ"; } 2>/dev/null || continue
                environment=$'\n'
                for argument in "${arguments[@]}"; do environment+=$argument$'\n'; done
                [[ $environment == *$'\n'ASCNET_ANDROID_LOCAL_MODE=1$'\n'* ]] || continue
                kind=AscNet ;;
            *) continue ;;
        esac
        found+=("$pid")
        kinds+=("$kind")
    done
    (( ${#found[@]} )) || return 0
    printf 'Stopping %s service process(es) left from an earlier run.\n' "${#found[@]}" >&2
    local index
    for index in "${!found[@]}"; do service_line orphan "${kinds[index]} left from an earlier run:" "${found[index]}"; done
    kill -TERM "${found[@]}" 2>/dev/null || true
    local deadline=$((SECONDS + 10))
    for index in "${!found[@]}"; do
        pid=${found[index]}
        # A process that has exited but not been reaped yet (state Z) no longer holds anything.
        while (( SECONDS < deadline )) && { read -r stat < "/proc/$pid/stat"; } 2>/dev/null && [[ ${stat##*) } != Z* ]]; do
            sleep .2
        done
        if kill -KILL "$pid" 2>/dev/null; then
            trace orphan "${kinds[index]} (pid $pid) was still there after SIGTERM: sent SIGKILL"
        else
            trace orphan "${kinds[index]} (pid $pid) ended after SIGTERM"
        fi
    done
}

# Each start makes $base/.run.XXXXXXXX for the game server's command pipe, and cleanup_services removes it. A supervisor that
# was killed runs no cleanup, and its folder stayed: run.lock is held now, so every such folder is one of those.
remove_stale_fifos() {
    local stale
    for stale in "$base"/.run.????????; do
        [[ -d $stale && ! -L $stale ]] || continue
        rm -rf -- "$stale" 2>/dev/null || true
    done
}

# MongoDB stops when the storage fills up under it, and the game then loses its server mid-session: starting needs some room,
# and a phone that has none is told so (with the figures) before anything starts.
need_free_space() {
    local free_mb minimum=${INFINITE_LOOP_START_FREE_MB:-256}
    free_mb=$(df -Pk "$base" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print int($4 / 1024) }') || true
    trace space "free space where the database lives: ${free_mb:-unknown} MB (at least $minimum MB needed to start)"
    [[ $free_mb =~ ^[0-9]+$ ]] || return 0
    (( free_mb >= minimum )) || die "No space left on device: ${free_mb} MB free, ${minimum} MB needed to start the server."
}

guest_start() {
    runtime_control
    [[ ! -e $control/stop ]] || { trace stop "a stop was requested before the server started: nothing is started"; return 0; }
    reclaim_orphans
    remove_stale_fifos
    need_free_space
    find_busy_port 27017 8080 2335 18084
    if [[ -n $busy_port ]]; then port_owner "$busy_port"; die "Port $busy_port is already in use."; fi
    supervise_services
    fifo=$(mktemp -d "$base/.run.XXXXXXXX")
    mkfifo -m 600 "$fifo/commands"
    exec 3<> "$fifo/commands"
    [[ $logs != "$base" ]] || rotate_log "$logs/relay.log"
    relay_spawn "" local
    start_database
    export DOTNET_ROLL_FORWARD=Major ASCNET_GAME_BIND_ADDRESS=127.0.0.1 ASCNET_MANAGED_STDIN=1
    export ASCNET_ANDROID_MONGO_PASSWORD_FILE="$control/db-password"
    # Database backups and the database tool's token live beside the database, outside the server folder an update replaces.
    export ASCNET_DB_TOOL_DIR="$base/dbtool"
    local deletion_status=0 recovery_deadline=$((SECONDS + 900)) check_began
    trace_clock
    check_began=$trace_us
    (cd "$app" && dotnet ./AscNet.dll --android-check-account-deletions) || deletion_status=$?
    elapsed_since "$check_began"
    describe_exit "$deletion_status"
    trace db "pending account deletion check (AscNet): $exit_text after $elapsed_ms ms (10 means one is waiting for recovery)"
    if (( deletion_status == 10 )); then
        publish_runtime recovery
        while [[ ! -f $control/account-recovered ]]; do
            [[ ! -e $control/stop ]] || return 0
            (( SECONDS < recovery_deadline )) || die 'Pending account deletion recovery timed out.'
            process_alive "$db_pid" || service_exited MongoDB "$db_pid"
            nap .5
        done
        trace db "the launcher finished the account recovery; checking again"
        (cd "$app" && dotnet ./AscNet.dll --android-check-account-deletions) || die 'Pending account deletion was not completed.'
    elif (( deletion_status != 0 )); then
        die 'Could not check for pending account deletions.'
    fi
    phase 'Starting relay' running
    relay_wait
    if [[ $online == 1 ]]; then p2p_spawn; fi
    # The server looks for other players only while there is something to carry them.
    export ASCNET_P2P_ENABLED=$p2p_wanted
    export ASCNET_GATE_FALLBACK_USERNAME='player' ASCNET_ANDROID_LOCAL_MODE=1 ASCNET_PUBLIC_HTTP_ORIGIN=http://127.0.0.1:8080
    enable_client_debug "$app/Configs/config.json"
    cd "$app"
    phase 'Starting AscNet' running
    dotnet ./AscNet.dll --urls http://127.0.0.1:8080 <&3 3>&- 8>&- 9>&- &
    game_pid=$!
    trace svc "AscNet started: pid $game_pid (game 127.0.0.1:2335, HTTP 127.0.0.1:8080)"
    wait_listening AscNet "$game_pid" 120 8080 2335 || die 'AscNet did not start. See start-cradle.log.'
    phase 'AscNet online'
    publish_runtime local
    health_report || true
    local tick=0
    while [[ ! -e $control/stop ]]; do
        # Each port check is a connection the server logs, so check them every 10 seconds, not every half second. The relay
        # comes last: it is restarted rather than fatal, so when it is the silent one every other port has answered.
        silent_port=
        (( tick % 20 )) || find_silent_port 27017 8080 2335 ${outbound_pid:+"$outbound_port"} 18084
        relay_check "$tick"
        for service in "MongoDB:$db_pid:27017" "AscNet:$game_pid:8080"; do
            IFS=: read -r name pid port <<< "$service"
            # The server idles here for hours. kill -0 is a builtin; process_alive also reads /proc to rule out a zombie,
            # so that stricter check only runs every 5 seconds.
            kill -0 "$pid" 2>/dev/null || service_exited "$name" "$pid"
            (( tick % 10 )) || process_alive "$pid" || service_exited "$name" "$pid"
            [[ $silent_port != "$port" ]] || die "$name port $port stopped listening."
        done
        if [[ -n $outbound_pid ]]; then
            kill -0 "$outbound_pid" 2>/dev/null || service_exited 'Outbound proxy' "$outbound_pid"
            (( tick % 10 )) || process_alive "$outbound_pid" || service_exited 'Outbound proxy' "$outbound_pid"
            [[ $silent_port != "$outbound_port" ]] || die 'Outbound proxy stopped listening.'
        fi
        [[ $silent_port != 2335 ]] || die 'AscNet port 2335 stopped listening.'
        p2p_check "$tick"
        supervisor_tick
        tick=$((tick + 1))
        nap .5
    done
    trace stop "the stop request was seen after $tick supervisor ticks"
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
    reclaim_orphans
    listening 18084 && { port_owner 18084; die 'Port 18084 is already in use.'; }
    supervise_services
    [[ $logs != "${base:-}" ]] || rotate_log "$logs/relay.log"
    relay_start "$target" remote
    publish_runtime remote "$target"
    health_report || true
    local tick=0
    while [[ ! -e $control/stop ]]; do
        silent_port=
        (( tick % 20 )) || find_silent_port ${outbound_pid:+"$outbound_port"} 18084
        relay_check "$tick"
        if [[ -n $outbound_pid ]]; then
            kill -0 "$outbound_pid" 2>/dev/null || service_exited 'Outbound proxy' "$outbound_pid"
            (( tick % 10 )) || process_alive "$outbound_pid" || service_exited 'Outbound proxy' "$outbound_pid"
            [[ $silent_port != "$outbound_port" ]] || die 'Outbound proxy stopped listening.'
        fi
        supervisor_tick
        tick=$((tick + 1))
        nap .5
    done
    trace stop "the stop request was seen after $tick supervisor ticks"
)

guest_maintenance() (
    runtime_control
    reclaim_orphans
    need_free_space
    find_busy_port 27017 8080 2335 18084
    if [[ -n $busy_port ]]; then port_owner "$busy_port"; die "Port $busy_port is already in use."; fi
    supervise_services
    [[ $logs != "$base" ]] || rotate_log "$logs/mongodb.log"
    start_database
    publish_runtime maintenance
    health_report || true
    local deadline=$((SECONDS + 900))
    local tick=0
    while [[ ! -e $control/stop ]] && (( SECONDS < deadline )); do
        kill -0 "$db_pid" 2>/dev/null || service_exited MongoDB "$db_pid"
        (( tick % 10 )) || process_alive "$db_pid" || service_exited MongoDB "$db_pid"
        supervisor_tick
        tick=$((tick + 1))
        nap .5
    done
    if [[ -e $control/stop ]]; then trace stop "maintenance ended by a stop request after $tick ticks"
    else trace stop "the 15 minute maintenance window ran out"; fi
)

# The environment a logged command runs in, at its start, for the exported log: what a failure on a phone may depend on. Run
# once per command and outside the supervisor loop, so it may start programs; anything it cannot read is left out.
termux_banner() {
    local arg args=() revision value line key name props= wanted cpus=0 hardware= parts= frequency file zone kind level text
    local -a processes
    for arg; do
        if [[ $arg == *://* ]]; then describe_address "$arg"; args+=("$described"); else redact_url "$arg"; args+=("$redacted"); fi
    done
    revision=$(sha256sum -- "$0" 2>/dev/null) || revision=unknown
    trace env "setup.sh ${args[*]} (pid $$, parent $PPID, bash $BASH_VERSION, euid $EUID, script $0 sha256 ${revision:0:16})"
    text=
    [[ ! -r $active/version ]] || { read -r value < "$active/version"; text+=" installed runtime $value;"; } 2>/dev/null
    [[ ! -r $script_dir/runtime-version.txt ]] || { read -r value < "$script_dir/runtime-version.txt"; text+=" this package $value;"; } 2>/dev/null
    [[ ! -r $active/server/server-revision ]] || { read -r value < "$active/server/server-revision"; text+=" server revision $value;"; } 2>/dev/null
    trace env "release:${text:- none installed}; active ${active/#"$HOME"/~}; script folder ${script_dir/#"$HOME"/~}${lock_waits:+; lock waits$lock_waits}"
    if command -v getprop >/dev/null 2>&1; then props=$(getprop 2>/dev/null) || props=
    elif [[ -x /system/bin/getprop ]]; then props=$(/system/bin/getprop 2>/dev/null) || props=; fi
    wanted=' ro.build.version.release ro.build.version.sdk ro.build.version.security_patch ro.build.fingerprint ro.build.type
        ro.product.manufacturer ro.product.brand ro.product.model ro.product.device ro.product.cpu.abilist ro.soc.manufacturer
        ro.soc.model ro.hardware ro.board.platform ro.config.low_ram persist.sys.timezone persist.sys.locale ro.miui.ui.version.name
        ro.build.version.emui ro.build.version.oneui ro.build.version.opporom ro.vivo.os.version ro.build.version.magic
        persist.sys.fflag.override.settings_enable_monitor_phantom_procs '
    wanted=${wanted//$'\n'/ }
    text=
    while IFS= read -r line; do
        [[ $line =~ ^\[([^]]+)\]:\ \[(.*)\]$ ]] || continue
        [[ $wanted == *" ${BASH_REMATCH[1]} "* ]] && text+=" ${BASH_REMATCH[1]}=${BASH_REMATCH[2]};"
    done <<< "$props"
    trace env "Android:${text:- getprop unavailable (not Android, or no access)}"
    text=
    for name in $(compgen -e); do
        [[ $name == TERMUX* && $name != *KEY* && $name != *TOKEN* && $name != *SECRET* && $name != *PASS* && $name != *AUTH* ]] \
            && text+=" $name=${!name};"
    done
    trace env "Termux:${text:- no TERMUX_ variables}; PREFIX=${PREFIX:-unset}; HOME=$HOME"
    text=$(dpkg-query -W -f='${Package}=${Version} ' bash coreutils proot proot-distro curl apt dpkg python grep sed gawk tar \
        util-linux termux-tools termux-exec unzip openssl 2>/dev/null) || true
    trace env "Termux packages: ${text:-unknown}"
    for file in "${PREFIX:-/nonexistent}/etc/apt/sources.list" "${PREFIX:-/nonexistent}/etc/resolv.conf"; do
        [[ -r $file ]] || continue
        text=
        while read -r key value _; do
            case $key in
                deb) redact_url "$value"; text+=" deb $redacted;" ;;
                nameserver) describe_address "$value"; text+=" nameserver $described;" ;;
            esac
        done < "$file"
        trace env "${file##*/}:${text:- nothing}"
    done
    text=$(uname -a 2>/dev/null) || text=unknown
    trace env "kernel: $text"
    { while IFS=: read -r key value; do
        key=${key%"${key##*[![:space:]]}"} value=${value# }
        case $key in
            processor) cpus=$((cpus + 1)) ;;
            Hardware|'model name') [[ $hardware == *"$value"* ]] || hardware+=" $value;" ;;
            'CPU part') [[ $parts == *"$value"* ]] || parts+=" $value" ;;
        esac
    done < /proc/cpuinfo; } 2>/dev/null || true
    { read -r value < /sys/devices/system/cpu/online; } 2>/dev/null || value=?
    text=
    for file in /sys/devices/system/cpu/cpufreq/policy*/cpuinfo_max_freq; do
        { read -r frequency < "$file"; } 2>/dev/null && text+=" $(( frequency / 1000 ))"
    done
    trace env "CPU: $cpus processors (online $value);${hardware:- no model name;} parts${parts:- ?}; max MHz per cluster${text:- ?}"
    mem_info
    count_processes
    { read -r value _ < /proc/uptime; } 2>/dev/null || value=?
    { read -r text < /proc/loadavg; } 2>/dev/null || text=?
    trace env "memory: MemTotal $mem_total kB, MemAvailable $mem_available kB, SwapTotal $swap_total kB, SwapFree $swap_free kB;" \
        "uptime ${value}s; load $text"
    text=
    for file in /proc/sys/kernel/pid_max /proc/sys/kernel/threads-max /proc/sys/vm/overcommit_memory /proc/sys/vm/swappiness \
        /proc/sys/vm/min_free_kbytes /proc/sys/fs/file-nr /sys/fs/selinux/enforce; do
        { read -r value < "$file"; } 2>/dev/null && text+=" ${file#/*/}=$value;"
    done
    trace env "kernel settings:${text:- none readable}"
    text=
    for file in capacity status health temp; do
        { read -r value < "/sys/class/power_supply/battery/$file"; } 2>/dev/null && text+=" $file=$value;"
    done
    for zone in /sys/class/thermal/thermal_zone{0..11}; do
        { read -r kind < "$zone/type" && read -r level < "$zone/temp"; } 2>/dev/null && text+=" $kind=$level;"
    done
    trace env "battery and temperatures:${text:- not readable (Android restricts them)}"
    # Shared storage is a FUSE mount that can be slow to answer, and this runs before every command starts: it gets its own
    # df, and each df at most 2 seconds, so a stuck /sdcard neither holds the start up nor hides the other two.
    text=$(timeout 2 df -Pk "$HOME" "${PREFIX:-/}" 2>/dev/null | awk 'NR > 1 { printf " %s: %d of %d MB free;", $6, $4 / 1024, $2 / 1024 }') || true
    value=$(timeout 2 df -Pk /sdcard/Download 2>/dev/null | awk 'NR > 1 { printf " %s: %d of %d MB free;", $6, $4 / 1024, $2 / 1024 }') || true
    text+=${value:- /sdcard/Download: no answer within 2 s;}
    trace env "storage:$text"
    text=
    processes=(/proc/[0-9]*)
    for file in "${processes[@]}"; do
        { read -r value < "$file/comm"; } 2>/dev/null && text+=" $value"
    done
    trace env "$process_count processes visible (Android 12+ stops an app's child processes beyond 32):${text:0:1500}"
    value=$(ulimit -a 2>/dev/null) || value=
    trace env "limits: ${value//$'\n'/; }"
    printf -v zone '%(%z %Z)T' -1
    trace env "PATH=$PATH; umask $(umask); LANG=${LANG:-} LC_ALL=${LC_ALL:-} TZ=${TZ:-} (zone $zone); proxy settings:" \
        "$( [[ -n ${https_proxy:-}${HTTPS_PROXY:-}${http_proxy:-}${HTTP_PROXY:-}${all_proxy:-}${ALL_PROXY:-} ]] && echo set || echo none)"
    [[ ! -e /proc/self/status ]] || { while read -r key value _; do [[ $key != TracerPid: ]] || trace env "traced by pid $value (0: not under proot)"; done < /proc/self/status; } 2>/dev/null
    text=
    for file in "${PREFIX:-/nonexistent}/var/lib/proot-distro/containers/${distro:-infinite-loop}/rootfs/etc/os-release" \
        "${PREFIX:-/nonexistent}/var/lib/proot-distro/installed-rootfs/${distro:-infinite-loop}/etc/os-release"; do
        [[ -r $file ]] || continue
        { while IFS='=' read -r key value; do [[ $key != PRETTY_NAME ]] || text="${value//\"/} (${file%%/rootfs*})"; done < "$file"; } 2>/dev/null || true
        break
    done
    trace env "guest distribution: ${text:-not installed (or not readable)}"
    return 0
}
# The same inside the guest, once per guest command: files and builtins only, as every program start is slow under proot.
guest_banner() {
    local arg args=() key value pretty=unknown version=? tracer=? kernel=? limits mask zone mounts= dir
    for arg; do
        if [[ $arg == *://* ]]; then describe_address "$arg"; args+=("$described"); else redact_url "$arg"; args+=("$redacted"); fi
    done
    { while IFS='=' read -r key value; do
        value=${value#\"} value=${value%\"}
        case $key in PRETTY_NAME) pretty=$value ;; VERSION_ID) version=$value ;; esac
    done < /etc/os-release; } 2>/dev/null || true
    { while read -r key value _; do [[ $key != TracerPid: ]] || tracer=$value; done < /proc/self/status; } 2>/dev/null || true
    { read -r kernel < /proc/sys/kernel/osrelease; } 2>/dev/null || true
    for dir in /mnt/infinite-loop-control /mnt/infinite-loop-logs /mnt/infinite-loop-release /mnt/infinite-loop-stage \
        /mnt/guest-debs /mnt/mod-builder /mnt/infinite-loop-snapshot; do
        [[ ! -d $dir ]] || mounts+=" ${dir#/mnt/}"
    done
    trace env "guest command: ${args[*]} (pid $$, bash $BASH_VERSION, euid $EUID); ${pretty} (VERSION_ID $version);" \
        "kernel $kernel; traced by pid $tracer (proot when not 0); bound:${mounts:- nothing}"
    limits=$(ulimit -a 2>/dev/null) || limits=
    mask=$(umask)
    printf -v zone '%(%z %Z)T' -1
    trace env "guest PATH=$PATH; umask $mask; LANG=${LANG:-} LC_ALL=${LC_ALL:-} TZ=${TZ:-} (zone $zone); HOME=$HOME; app $app" \
        "$( [[ -r $app/server-revision ]] && { read -r value < "$app/server-revision" && echo "(server revision $value)"; } )"
    trace env "guest limits: ${limits//$'\n'/; }"
    return 0
}
# Leaves the diagnostic lines out of the output the launcher reads: it keeps only the last lines, which say what failed.
trace_filter() {
    local flags=(-a -v --line-buffered -E "$trace_pattern") sample
    # Only a grep that passes an ordinary line through and drops a diagnostic one filters; anything else passes all output on.
    sample=$(printf 'phase=x\n2026-01-31T12:34:56.789+0900 [termux/x] y\n' | grep "${flags[@]}" 2>/dev/null) || sample=
    if [[ $sample != phase=x ]]; then
        unset 'flags[2]'
        sample=$(printf 'phase=x\n2026-01-31T12:34:56.789+0900 [termux/x] y\n' | grep "${flags[@]}" 2>/dev/null) || sample=
    fi
    if [[ $sample == phase=x ]]; then grep "${flags[@]}" || cat; else cat; fi
}
# A command log stays under 3 MiB, so the exported copy (4 MiB at most) holds all of it: past that, the log starts again with
# its first 64 KiB (the environment and the start of the command), and the whole of it is copied to NAME.1 first.
# The wrapper's tee keeps writing to the log meanwhile, so it is cut in place, never replaced. tee opened it with O_APPEND, and
# each of its writes goes to the end of the file as it is at that moment, so once `cat > LOG` has truncated it and written the
# new beginning, tee carries on after it. (A file moved into place with mv would be a new file: tee would go on writing to the
# old, deleted one, and nothing more would reach the log.) The new beginning is made in a separate file before the copy, so
# that only one quick cat runs between the end of the copy and the truncation: a line tee writes in that moment can be
# missing, and one written while cat writes can come just before the new beginning instead of after it.
command_log_cap=$(( 3 << 20 ))
cap_command_log() {
    local size cut=$work_log.cut
    size=$(stat -c %s -- "$work_log" 2>/dev/null) || return 0
    [[ $size =~ ^[0-9]+$ ]] && (( size > command_log_cap )) || return 0
    {
        head -c 65536 -- "$work_log"
        printf '\n'
        trace_on=1 trace log "this log reached $(( size >> 10 )) KiB and was trimmed: the lines after its first 64 KiB up to" \
            "here are in ${work_log##*/}.1 in Termux's cache" 2>&1
    } > "$cut" 2>/dev/null || { rm -f -- "$cut" 2>/dev/null; return 0; }
    if cp -f -- "$work_log" "$work_log.1" 2>/dev/null; then
        cat -- "$cut" > "$work_log" 2>/dev/null || true
    fi
    rm -f -- "$cut" 2>/dev/null || true
}

if [[ ${1:-} == --guest ]]; then
    shift
    # proot-distro adds Termux's bin directory to the guest PATH. Termux's own python3 cannot run inside Ubuntu,
    # and bash would remember its path before apt installs Ubuntu's, so the guest uses Ubuntu's directories only.
    export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
    base="$HOME/.local/share/infinite-loop"
    app=${INFINITE_LOOP_APP:-$base/server}
    trace_side=guest
    # These guest commands run only under a logged command, whose log takes their diagnostic lines.
    case $1 in
        install|start|relay-only|maintenance|packages-check|snapshot-system|prune-python)
            [[ $trace_requested == 0 ]] || trace_on=1
            guest_banner "$@" || true ;;
    esac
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
            timed 'copy /usr /etc /var (system snapshot)' cp -a /usr /etc /var /mnt/infinite-loop-snapshot/
            ;;
        start) outbound_proxy=${2:-}; online=${INFINITE_LOOP_ONLINE:-0}; guest_start ;;
        relay-only) outbound_proxy=${3:-}; guest_relay_only "${2:-}" ;;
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
# Sets mod_lock_holder_gone when the lock file names, as "PID START", a run that has ended: its PID is gone or now belongs to
# a process with another start time (field 22 of /proc/PID/stat). An empty or unreadable file says nothing (the client-files
# job and the uninstall steps take this lock without recording themselves), so it never counts as ended.
mod_lock_record() {
    local holder= started= stat=
    local -a fields
    mod_lock_holder_gone=0
    { read -r holder started < "$1"; } 2>/dev/null || true
    [[ $holder =~ ^[0-9]+$ && $started =~ ^[0-9]+$ ]] || return 0
    if { read -r stat < "/proc/$holder/stat"; } 2>/dev/null; then
        read -r -a fields <<< "${stat##*) }"
        [[ ${fields[19]:-} != "$started" ]] || return 0
    fi
    mod_lock_holder_gone=1
}
# Sets mod_lock_holder_overdue when the lock file $1 names a mod-apply that is still alive (as mod_lock_record reads it) and
# started more than INFINITE_LOOP_MOD_HUNG_SECONDS ago, by the boot clock: longer than the launcher waits for its answer
# (BusyDeadline.MOD_MS), so that answer reaches no one, and longer than its build may take (apply_mods' build_seconds), so
# it is hung. Only a mod-apply: another MOD-lock command (a client-files check, an older launcher's mod-install) is never
# stopped for its age.
mod_lock_overdue() {
    local holder= started= stat= uptime= ticks= arg hung=${INFINITE_LOOP_MOD_HUNG_SECONDS:-2100}
    local -a fields args
    mod_lock_holder_overdue=0
    { read -r holder started < "$1"; } 2>/dev/null || true
    [[ $holder =~ ^[0-9]+$ && $started =~ ^[0-9]+$ ]] || return 0
    { read -r stat < "/proc/$holder/stat"; } 2>/dev/null || return 0
    read -r -a fields <<< "${stat##*) }"
    [[ ${fields[19]:-} == "$started" && ${fields[0]:-} != Z ]] || return 0
    { read -r uptime _ < /proc/uptime; } 2>/dev/null || return 0
    uptime=${uptime%%.*}
    ticks=$(getconf CLK_TCK 2>/dev/null) || ticks=
    [[ $ticks =~ ^[1-9][0-9]*$ ]] || ticks=100
    [[ $uptime =~ ^[0-9]+$ ]] || return 0
    (( uptime - started / ticks >= hung )) || return 0
    args=()
    { mapfile -d '' -t args < "/proc/$holder/cmdline"; } 2>/dev/null || return 0
    for arg in "${args[@]}"; do
        if [[ $arg == mod-apply ]]; then mod_lock_holder_overdue=1; return 0; fi
    done
}
# Whether the MOD lock $1 may be taken over: the run it records has ended (mod_lock_record) or is a hung mod-apply
# (mod_lock_overdue).
mod_lock_takeable() {
    mod_lock_holder_overdue=0
    mod_lock_record "$1"
    (( ! mod_lock_holder_gone )) || return 0
    mod_lock_overdue "$1"
    (( mod_lock_holder_overdue ))
}
# What `setup.sh mod-alive` prints about the run recorded in the MOD lock $1 (see mod_lock_record), for a launcher whose
# answer never came (Termux was force-stopped or killed under the run). "mod-run=running": the recorded run is a mod-apply
# still alive (its PID with the same start time, not a zombie; one whose command line names no MOD command counts too).
# "mod-run=ended": it is gone, or it is another MOD-lock command, so the answer the launcher waits for will never come.
# "mod-run=none": nothing is recorded. Then, for the log only, the command found, the last step the MOD log $2 names and
# how long ago that log was written. Read only: it takes no lock, so it never delays or refuses a MOD command, and it starts
# nothing but grep, tail and stat.
mod_lock_alive() {
    local holder= started= stat= state=none command= line= phase= arg mtime= now= age=
    local -a fields args
    { read -r holder started < "$1"; } 2>/dev/null || true
    if [[ $holder =~ ^[0-9]+$ && $started =~ ^[0-9]+$ ]]; then
        state=ended
        if { read -r stat < "/proc/$holder/stat"; } 2>/dev/null; then
            read -r -a fields <<< "${stat##*) }"
            if [[ ${fields[19]:-} == "$started" && ${fields[0]:-} != Z ]]; then
                args=()
                { mapfile -d '' -t args < "/proc/$holder/cmdline"; } 2>/dev/null || args=()
                # Only another MOD-lock command named on its command line is not the awaited run; a command line that cannot
                # be read, or names none of them, leaves the live run with that start time taken as the one.
                command=unknown
                for arg in "${args[@]}"; do
                    case $arg in mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply) command=$arg; break ;; esac
                done
                [[ $command != mod-apply && $command != unknown ]] || state=running
            fi
        fi
    fi
    if [[ -f $2 ]]; then
        line=$(grep -a '^phase=' -- "$2" 2>/dev/null | tail -n 1) || line=
        phase=${line#phase=}
        phase=${phase%% status=*}
        mtime=$(stat -c %Y -- "$2" 2>/dev/null) || mtime=
        printf -v now '%(%s)T' -1
        [[ ! $mtime =~ ^[0-9]+$ ]] || age=$(( now - mtime ))
    fi
    printf 'mod-run=%s\n' "$state"
    [[ -z $command ]] || printf 'command=%s\n' "$command"
    [[ -z $phase ]] || printf 'phase=%.80s\n' "$phase"
    [[ -z $age ]] || printf 'log-age=%s\n' "$age"
}
# Sets lock_holders to the processes other than this one that hold the lock on $1: those whose open file shows the lock in
# its fdinfo. A process that only waits for the lock (another MOD command, a client-files job) has it open too, but holds
# nothing, and is left alone.
mod_lock_holders() {
    local link pid key
    lock_holders=()
    for link in /proc/[0-9]*/fd/*; do
        [[ $link -ef $1 ]] || continue
        pid=${link#/proc/}
        pid=${pid%%/*}
        [[ $pid != "$$" && $pid != "$BASHPID" && " ${lock_holders[*]} " != *" $pid "* ]] || continue
        while read -r key _; do
            [[ $key != lock: ]] || { lock_holders+=("$pid"); break; }
        done 2>/dev/null < "/proc/$pid/fdinfo/${link##*/}" || true
    done
}
# One MOD, game-files or uninstall operation at a time. A second one while the first still runs (a double tap, the launcher
# asking again after it was restarted) is refused at once. The kernel lets go of the lock when the run that took it ends; only
# programs that run started and that outlived it (its Termux session closed under it) can still hold it, and their results
# reach no one: they are stopped and the lock is taken over, so a killed run never blocks the next one. A mod-apply that hangs
# long past the launcher's wait (mod_lock_overdue) is stopped and taken over the same way.
mod_operation_lock() {
    local mod_lock=$1 signal stat= recorded= pid
    local -a fields
    command -v flock >/dev/null || die 'MOD operation lock is unavailable.'
    mkdir -p -- "${mod_lock%/*}"
    # Passed on by the command that took it (the logged wrapper): the same open lock, which that command records.
    if [[ /proc/$$/fd/6 -ef $mod_lock ]]; then
        flock -n 6 || die 'Another MOD operation is active.'
        return 0
    fi
    exec 6>>"$mod_lock"
    if ! flock -n 6; then
        mod_lock_takeable "$mod_lock" || die 'Another MOD operation is active.'
        # The run that took it has ended: what it started may be about to end too.
        if ! flock -w "${INFINITE_LOOP_MOD_LOCK_GRACE:-2}" 6; then
            mod_lock_takeable "$mod_lock" || die 'Another MOD operation is active.'
            if (( mod_lock_holder_overdue )); then
                printf 'Stopping an earlier MOD change that stopped responding.\n' >&2
            else
                printf 'Stopping the MOD change left behind by a closed Termux session.\n' >&2
            fi
            for signal in TERM KILL; do
                # Whatever took the lock once those programs let go (a client-files job, another MOD command) is no leftover.
                mod_lock_takeable "$mod_lock" || die 'Another MOD operation is active.'
                mod_lock_holders "$mod_lock"
                trace mod "the MOD lock is held by $( (( mod_lock_holder_overdue )) && echo 'a hung mod-apply' || echo 'what an ended run left behind') (pids: ${lock_holders[*]:-none}): sending SIG$signal"
                if [[ $signal == TERM ]] && (( mod_lock_holder_overdue )); then
                    # The hung run's logged wrapper ends by itself once its command has, closing its log and log copier.
                    { read -r recorded _ < "$mod_lock"; } 2>/dev/null || recorded=
                    for pid in "${!lock_holders[@]}"; do
                        [[ ${lock_holders[pid]} != "$recorded" ]] || unset 'lock_holders[pid]'
                    done
                fi
                (( ${#lock_holders[@]} == 0 )) || kill "-$signal" "${lock_holders[@]}" 2>/dev/null || true
                if flock -w "${INFINITE_LOOP_MOD_TAKEOVER_SECONDS:-5}" 6; then break; fi
            done
            flock -n 6 || die 'Another MOD operation is active.'
        fi
    fi
    { read -r stat < "/proc/$$/stat"; } 2>/dev/null || true
    read -r -a fields <<< "${stat##*) }"
    printf '%s %s\n' "$$" "${fields[19]:-}" > "$mod_lock" || true
}
# A MOD change uses the installed runtime files, which an update replaces: it does not start while an update runs, and an
# update started meanwhile waits for it (update-runtime.sh holds this lock exclusively from its start to its end).
mod_update_guard() {
    local update_lock=$1
    if [[ ! /proc/$$/fd/5 -ef $update_lock ]]; then exec 5>>"$update_lock"; fi
    flock -s -n 5 || die 'Another runtime update is still active.'
}
# Takes the runtime lock open on fd 8: within 10 seconds, or for as long as the run that holds it is a server stopping.
# The launcher's restart (and its update after a stop) sends the next command once the server's ports have closed, but the
# server lets go of the lock only after its last service has ended, its guest has exited and its log was copied: MongoDB
# alone may take 7 seconds after its port closed (SIGTERM, then SIGKILL), longer on a busy phone. While the stop request is
# there (the stopping server removes it last), the wait goes on, up to a minute, and 5 seconds more once it is gone.
wait_for_runtime_lock() {
    local waited=0 limit=${INFINITE_LOOP_RUNTIME_LOCK_SECONDS:-10}
    runtime_lock_stopping=
    until flock -w 1 8; do
        waited=$((waited + 1))
        if [[ -e $control/stop ]] && (( waited < 60 )); then
            runtime_lock_stopping=' (held by a server that was stopping)'
            (( limit >= waited + 5 )) || limit=$((waited + 5))
        fi
        (( waited < limit )) || return 1
    done
}
lock_waits=
case ${1:-} in
    install|start|relay-only|maintenance)
        command -v flock >/dev/null || termux_install util-linux
        lock="$HOME/.cache/infinite-loop-runtime.lock"
        mkdir -p -- "${lock%/*}"
        if [[ ! /proc/$$/fd/8 -ef $lock ]]; then
            exec 8>"$lock"
        fi
        trace_clock; lock_began=$trace_us
        wait_for_runtime_lock || die 'Another runtime operation is active.'
        elapsed_since "$lock_began"; lock_waits+=" runtime lock ${elapsed_ms} ms$runtime_lock_stopping"
        # Nothing else runs under this lock, so a runtime state left here belongs to a server whose session was closed:
        # it would show that server as online while this start is still taking over from it.
        [[ $1 == install ]] || rm -f -- "$control/runtime-state"
        ;;
esac

case ${1:-} in
    mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply)
        mod_operation_lock "$HOME/.cache/infinite-loop-mod.lock"
        case $1 in
            mod-install|mod-remove|mod-apply) mod_update_guard "$HOME/.cache/infinite-loop-update-serial.lock" ;;
        esac
        ;;
esac

# MOD commands may run alongside the server. Hold their release files in place while they use them.
case ${1:-} in
    install|mod-list|mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply|client-log|shizuku-status|status|account-create)
        if command -v flock >/dev/null; then
            component_lock="$HOME/.cache/infinite-loop-components.lock"
            mkdir -p "${component_lock%/*}"
            if [[ ! /proc/$$/fd/7 -ef $component_lock ]]; then exec 7>"$component_lock"; fi
            mode=-s
            [[ $1 != install ]] || mode=-x
            trace_clock; lock_began=$trace_us
            if ! flock "$mode" -w 10 7; then
                # status --json is the launcher's question whether a server is installed. An install holds these files for
                # minutes; no answer then reads to the launcher as a Termux whose setup is gone (its first steps come back).
                [[ $1 == status && ${2:-} == --json ]] || die 'Another operation is using the runtime files.'
                components_busy=1
            fi
            elapsed_since "$lock_began"; lock_waits+=" components lock ($mode) ${elapsed_ms} ms"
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

case ${1:-} in
    cdn-run)
        [[ $# -ge 4 && $2 =~ ^[0-9a-f]{32}$ && ( $3 == cdn-audit || $3 == cdn-apply ) ]] \
            || die 'Invalid CDN operation'
        export CRADLE_CDN_JOB=$2
        shift 2
        exec bash "$0" "$@"
        ;;
    cdn-progress)
        [[ $# == 2 && $2 =~ ^[0-9a-f]{32}$ ]] || die 'Invalid CDN progress request'
        status_file="$HOME/.cache/infinite-loop-logs/.cdn-$2.progress"
        [[ ! -s $status_file ]] || cat -- "$status_file"
        exit 0
        ;;
    mod-alive)
        # Asked by the launcher every minute or so while it waits for a MOD apply or restore (see mod_lock_alive).
        [[ $# == 1 ]] || die 'Usage: bash setup.sh mod-alive'
        mod_lock_alive "$HOME/.cache/infinite-loop-mod.lock" "$HOME/.cache/infinite-loop-logs/mod-apply.log"
        exit 0
        ;;
esac

if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then
    case ${1:-} in
        install|start|relay-only|maintenance|client-log|mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply)
            log_name=$1
            [[ $log_name != start ]] || log_name=start-cradle
            share=/sdcard/Download/InfiniteLoop
            mkdir -p "$share" 2>/dev/null || true
            # The log is written under Termux's own home, where writes cannot fail. Shared storage (a FUSE mount) can
            # return I/O errors mid-run; copying to it is best effort and must never stop the command or its pipe.
            mkdir -p "$HOME/.cache/infinite-loop-logs"
            work_log=$HOME/.cache/infinite-loop-logs/$log_name.log
            : > "$work_log"
            rm -f -- "$work_log.1" 2>/dev/null || true
            [[ $trace_requested == 0 ]] || trace_on=1
            trace_clock; wrapper_began=$trace_us
            termux_banner "$@" 2>> "$work_log" || true
            publish() { cap_command_log; cp -f -- "$work_log" "$share/$1" 2>/dev/null || true; }
            rm -f -- "$share/$log_name.log.tmp" 2>/dev/null || true
            # An idle server writes nothing: copying an unchanged log to shared storage every 15 seconds only wears the flash.
            # Android can kill this wrapper on its own (SIGKILL, so no kill below): once it is gone, so is the loop. Its parent
            # (field 4 of /proc/PID/stat) is then no longer this shell, whose PID may meanwhile belong to another process.
            ( while sleep 15; do { read -r syncer_stat < "/proc/$BASHPID/stat"; } 2>/dev/null && [[ ${syncer_stat##*) } =~ ^[A-Za-z]\ $$\  ]] || exit 0; [[ $work_log -nt $share/$log_name.log.tmp ]] && publish "$log_name.log.tmp"; done ) 5>&- 6>&- 7>&- 8>&- >/dev/null 2>&1 </dev/null &
            syncer=$!
            # The inner run reports its own failure. Without this, the ERR trap would report the pipeline's last command
            # (tee) as the one that failed, whichever side of the pipe really did.
            trap - ERR
            set +e
            # tee appends, so a log cut down by cap_command_log carries on at its new end. The launcher reads this output too,
            # without the diagnostic lines: they stay in the log.
            INFINITE_LOOP_LOGGED=1 INFINITE_LOOP_TRACE=${trace_requested:-1} bash "$0" "$@" 2>&1 | tee -a "$work_log" | trace_filter 6>&- 7>&- 8>&- 5>&-
            code=${PIPESTATUS[0]}
            set -e
            describe_exit "$code"
            # A start that failed may have met a broken runtime: the launcher's next status check runs in full.
            case $1 in
                start|relay-only|maintenance) (( code == 0 )) || rm -f -- "$control/status-verified" 2>/dev/null || true ;;
            esac
            elapsed_since "$wrapper_began"
            trace end "setup.sh $1 ended: $exit_text after ${elapsed_ms} ms" 2>> "$work_log" || true
            kill "$syncer" 2>/dev/null || true
            wait "$syncer" 2>/dev/null || true
            rm -f -- "$share/$log_name.log.tmp" 2>/dev/null || true
            if (( code == 0 )) && [[ $log_name != start-cradle && $log_name != cdn-audit && $log_name != cdn-apply ]]; then
                rm -f -- "$work_log" "$share/$log_name.log" 2>/dev/null || true
            else
                publish "$log_name.log"
            fi
            if [[ ${CRADLE_CDN_JOB:-} =~ ^[0-9a-f]{32}$ ]]; then
                rm -f -- "$HOME/.cache/infinite-loop-logs/.cdn-$CRADLE_CDN_JOB.progress" \
                    "$HOME/.cache/infinite-loop-logs/.cdn-$CRADLE_CDN_JOB.tmp"
            fi
            exit "$code"
            ;;
    esac
fi

mod_staging=/sdcard/Download/InfiniteLoop/mod-staging
# Room for a MOD change: $1 MB in the shared MOD working folder (the original bundle, the built one, and the copies made in
# the game's folder, on the same storage), and some in Termux's own home. Running out half-way ends in an I/O error from deep
# inside a copy: say how much is missing instead, before it starts.
mod_free_space() {
    local place need free
    for place in "$mod_staging" "$HOME"; do
        need=64
        [[ $place != "$mod_staging" ]] || need=$1
        free=$(df -Pk "$place" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print int($4 / 1024) }') || free=
        trace space "free space in ${place/#"$HOME"/~}: ${free:-unknown} MB (at least $need MB needed for the MOD change)"
        [[ $free =~ ^[0-9]+$ ]] || continue
        (( free >= need )) || die "No space left on device: ${free} MB free in ${place/#"$HOME"/Termux}, ${need} MB needed to change MODs."
    done
}
# What applying ($1 = apply) or restoring ($1 = restore) MODs needs, checked before the game is stopped or a file changes:
# an installed runtime with its MOD tools, a shared folder Termux can write to, and room.
mod_preflight() {
    local kind=$1 probe
    [[ -d $release/server || -f $active/runtime/modctl.py ]] || die 'Run install first.'
    [[ -f $active/runtime/modctl.py && -f $active/rish/rish && -f $active/rish/rish_shizuku.dex \
        && -f $active/runtime/moddetect-aarch64 ]] || die 'Server runtime is incomplete.'
    # Android 14 and later refuse a writable dex, and rish then prints a notice where a command's output is read. A runtime
    # installed before the dex was installed read-only is fixed here.
    [[ ! -w $active/rish/rish_shizuku.dex ]] || chmod 0400 -- "$active/rish/rish_shizuku.dex" 2>/dev/null || true
    # Shizuku's shell always belongs to Android user 0: Termux in a work profile, second space or dual app (another user) has
    # other shared storage, so what it stages is not what the shell finds, and the other way round.
    local uid dex_mode
    uid=$(id -u 2>/dev/null) || uid=
    dex_mode=$(stat -c %a -- "$active/rish/rish_shizuku.dex" 2>/dev/null) || dex_mode=
    # (Android's version and ABIs are in the log's opening lines.)
    trace mod "termux uid ${uid:-unknown} (Android user $(( ${uid:-0} / 100000 ))); rish dex mode ${dex_mode:-unknown};" \
        "runtime ${active/#"$HOME"/~}; MOD working folder $mod_staging"
    [[ ! $uid =~ ^[0-9]+$ ]] || (( uid < 100000 )) \
        || die "MODs can only be changed when Termux runs in the phone's main user (not a work profile, second space or dual app)."
    if [[ $kind == apply ]]; then
        [[ -f $active/builder/pgr_gm_bundle.py && -f $active/builder/pgr_bundles.py ]] || die 'Server runtime is incomplete.'
        # The builder runs in the server's Python environment, made when the server was installed.
        if [[ $active != "$termux_dir" ]]; then
            [[ -s $active/server/.runtime-verified && ( -L $active/server/.venv || -d $active/server/.venv ) ]] \
                || die 'Server runtime is incomplete.'
        fi
    fi
    command -v proot-distro >/dev/null || [[ $kind == restore ]] || die 'Run install first.'
    if ! mkdir -p -- "$mod_staging" 2>/dev/null || ! probe=$(mktemp "$mod_staging/.write.XXXXXXXX" 2>/dev/null); then
        die "Cannot write to ${mod_staging%/*}. Allow Termux to use storage, then try again."
    fi
    rm -f -- "$probe"
    if [[ $kind == apply ]]; then
        mod_free_space "${INFINITE_LOOP_MOD_FREE_MB:-256}"
    else
        mod_free_space "${INFINITE_LOOP_MOD_FREE_MB:-64}"
    fi
}
# On the way out of a MOD change that got as far as clearing the working folder: the copy of the original bundle always goes,
# and on a failure the built bundle too, so nothing partial stays behind (a request refused before that leaves the last
# good bundle where the MOD screen's folder shows it). A run stopped by a signal says so, on its last line, like any failure.
mod_finish() {
    local code=$?
    if [[ -n ${mod_staging_cleared:-} ]]; then
        rm -rf -- "$mod_staging/source" 2>/dev/null || true
        (( code == 0 )) || rm -rf -- "$mod_staging/bundles" 2>/dev/null || true
    fi
    if (( code != 0 )) && [[ -z ${failure_reported:-} ]]; then
        describe_exit "$code"
        printf 'The MOD change was interrupted (%s).\n' "$exit_text" >&2
        printf 'phase=%s status=failed exit=%s line=0 command=interrupted\n' "$current_phase" "$code" >&2
    fi
    exit "$code"
}

# The MOD folders a selection may name: the bundled ones of the installed release, then the player's own in Termux's Mods
# folder (a bundled MOD of the same name is bound over the player's in the build). A MOD id is also a folder name and
# travels in the launcher's Termux arguments, so it is one closed pattern without commas or a leading "_" or "." (see
# apply_mods; the same in modctl.py MOD_ID and the launcher's ModCatalog).
mod_folder() {
    if [[ $active != "$termux_dir" && -d $active/Mods/$1 && -f $active/Mods/$1/mod.json ]]; then printf '%s\n' "$active/Mods/$1"
    elif [[ -d $termux_dir/Mods/$1 && -f $termux_dir/Mods/$1/mod.json ]]; then printf '%s\n' "$termux_dir/Mods/$1"
    else return 1; fi
}

# apply_mods <package> mods <id,id,...|->: the MODs chosen one by one ("-" restores the original game).
# apply_mods <package> <gm:0|1> <lua:0|1>: an older launcher's two switches (Lua meant every MOD but the GM menu).
# A fourth argument "keep-game" refuses, before any file changes, while the game runs, instead of closing it.
apply_mods() {
    local package=$1 gm=0 lua=0 selected= selection=legacy mod_id bundle detect_output in_package=() stop_args=()
    [[ ${4:-} != keep-game ]] || stop_args=(--keep-running)
    local staging=${mod_staging:-/sdcard/Download/InfiniteLoop/mod-staging} source_kb build_code=0
    # The build's time limit: a hung one would keep the MOD lock and the launcher's wait. Well within the launcher's wait
    # (BusyDeadline.MOD_MS) and far beyond any build seen (a few minutes).
    local build_seconds=${INFINITE_LOOP_MOD_BUILD_SECONDS:-1200} build_began
    # Every argument is checked before anything changes: the game is not stopped for a request that cannot run.
    [[ $package =~ ^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$ ]] || die 'Invalid game package name.'
    if [[ ${2:-} == mods ]]; then
        selection=chosen
        [[ ${3:-} == - ]] || selected=${3:-}
        if [[ -n $selected ]]; then
            local ids=() id_list=,
            [[ $selected =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}(,[A-Za-z0-9][A-Za-z0-9._-]{0,63})*$ ]] || die 'Invalid MOD selection.'
            IFS=, read -r -a ids <<< "$selected"
            for mod_id in "${ids[@]}"; do
                [[ $mod_id != core && $id_list != *,"$mod_id",* ]] || die 'Invalid MOD selection.'
                id_list+=$mod_id,
                # Deleted from the phone since the launcher read the MOD list: nothing is stopped or changed for it.
                mod_folder "$mod_id" >/dev/null || die "A chosen MOD is no longer on the phone: $mod_id."
                if [[ $mod_id == gm-menu ]]; then gm=1; else lua=1; fi
            done
        elif [[ ${3:-} != - ]]; then
            die 'Invalid MOD selection.'
        fi
    else
        gm=${2:-} lua=${3:-}
        [[ $gm =~ ^[01]$ && $lua =~ ^[01]$ ]] || die 'Invalid MOD selection.'
    fi
    if [[ $gm == 0 && $lua == 0 ]]; then mod_preflight restore; else mod_preflight apply; fi
    # Scratch space for this run alone: what an interrupted run or an older game version left there is never built or installed.
    rm -rf -- "$staging/source" "$staging/bundles" || die 'Could not clear the MOD working folder.'
    mod_staging_cleared=1
    mkdir -p "$staging"/{source,bundles}
    phase 'Detecting client Lua bundle' running
    local stop_output
    if ! stop_output=$(python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
        stop --package "$package" "${stop_args[@]}"); then
        printf '%s\n' "$stop_output" >&2
        return 1
    fi
    if ! detect_output=$(python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        discover --plain --allow-in-package --package "$package"); then
        printf '%s\n' "$detect_output" >&2
        return 1
    fi
    bundle=$detect_output
    # "in-package <name>": the game folder has no copy of the Lua bundle, its original is only inside the game app. It is
    # copied out of the app for the build, and the MOD build goes where the folder had no file (restoring removes it).
    if [[ $bundle == 'in-package '* ]]; then
        bundle=${bundle#in-package }
        in_package=(--in-package)
    fi
    [[ $bundle =~ ^[A-Za-z0-9_-][A-Za-z0-9._-]*$ ]] || die 'Could not identify the client Lua bundle.'
    (( ${#in_package[@]} == 0 )) || trace mod "Lua bundle $bundle is not in the game data folder: its original comes from the game app"
    if [[ $gm == 0 && $lua == 0 ]]; then
        phase 'Restoring original Lua bundle' running
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
            remove --package "$package" --bundle "$bundle" "${in_package[@]}"
        return
    fi
    phase 'Staging original Lua bundle' running
    local classic=0 classic_result wants_classic=0
    # The classic lobby is built only for the JP game whose files it was made for; otherwise it is left out of the build.
    if [[ $selection == legacy && $lua == 1 || ,$selected, == *,classic-lobby,* ]]; then wants_classic=1; fi
    if [[ $wants_classic == 1 && $package == com.herogame.gplay.punishing.grayraven.jp ]]; then
        if classic_result=$(CRADLE_CLIENT_SETUP="$active/setup.sh" python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
            classic-lobby --package "$package") && python3 -c 'import json,sys; sys.exit(0 if json.load(sys.stdin).get("available") is True else 1)' <<< "$classic_result"; then
            classic=1
        fi
    fi
    [[ $wants_classic == 0 || $classic == 1 ]] || trace mod "the classic lobby MOD is left out: it is not available for this game"
    python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        stage --package "$package" --bundle "$bundle" "${in_package[@]}"
    [[ -s $staging/source/$bundle ]] || die 'The original Lua bundle was not staged.'
    # The build writes a new bundle beside the original, and installing it keeps a temporary copy and a rollback copy in the
    # game's folder: about three times the bundle more, checked now that its size is known and before any game file changes.
    source_kb=$(du -k -- "$staging/source/$bundle" 2>/dev/null | cut -f1) || source_kb=
    trace mod "staged original $bundle as Termux sees it: ${source_kb:-unknown} KiB"
    [[ ! $source_kb =~ ^[0-9]+$ ]] || mod_free_space $(( source_kb * 3 / 1024 + 64 ))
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
    build_began=$SECONDS
    # timeout stops the whole guest (its own process group), with SIGKILL if SIGTERM is not enough within 30 s.
    timeout -k 30 "$build_seconds" proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
        --bind "$active/builder:/mnt/mod-builder" \
        --bind "$termux_dir/Mods:/mnt/mods" "${managed[@]}" \
        --bind "$staging:/mnt/mod-staging" \
        -- env INFINITE_LOOP_APP="$guest_app" ASCNET_MOD_GM="$gm" ASCNET_MOD_LUA="$lua" ASCNET_MOD_SELECTION="$selection" ASCNET_MOD_SELECT="$selected" ASCNET_MOD_BUNDLE="$bundle" ASCNET_CLASSIC="$classic" /bin/bash -lc '
            set -euo pipefail
            python=$INFINITE_LOOP_APP/.venv/bin/python
            [[ -x $python ]] || { echo "Start the server once before applying MODs." >&2; exit 1; }
            "$python" -c "import UnityPy, Crypto"
            options=()
            [[ $ASCNET_CLASSIC == 1 ]] || options+=(--exclude-classic-lobby)
            if [[ $ASCNET_MOD_SELECTION == chosen ]]; then
                options+=(--select "$ASCNET_MOD_SELECT")
            else
                options+=(--gm "$ASCNET_MOD_GM" --lua "$ASCNET_MOD_LUA")
            fi
            "$python" /mnt/mod-builder/pgr_gm_bundle.py \
                "/mnt/mod-staging/source/$ASCNET_MOD_BUNDLE" \
                "/mnt/mod-staging/bundles/$ASCNET_MOD_BUNDLE" \
                --mods /mnt/mods "${options[@]}"
        ' || build_code=$?
    if (( build_code != 0 )); then
        # A build that failed or was killed half-way leaves a partial bundle: it goes, and nothing is installed.
        rm -f -- "$staging/bundles/$bundle" || true
        # Killed after the grace of its time limit: still the time limit, not Android stopping it.
        (( build_code != 137 || SECONDS - build_began < build_seconds )) || build_code=124
        describe_exit "$build_code"
        (( build_code != 124 )) || trace mod "the MOD build did not end within its limit of $build_seconds s"
        die "Building the selected MODs failed ($exit_text)."
    fi
    [[ -s $staging/bundles/$bundle ]] || die 'Building the selected MODs produced no bundle.'
    trace mod "built $bundle: $(stat -c %s -- "$staging/bundles/$bundle" 2>/dev/null || echo unknown) bytes (${selection} ${selected:-gm=$gm lua=$lua} classic=$classic)"
    phase 'Installing selected MODs' running
    local classic_install=()
    [[ $classic == 0 ]] || classic_install+=(--classic-verified)
    python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" --verified \
        install --package "$package" --bundle "$bundle" "${classic_install[@]}" "${in_package[@]}"
}

# status --json is asked every time the launcher comes to the front, and its check of the server runtime (a proot login that
# starts MongoDB, Python with its packages, pip and .NET) takes seconds of the phone's CPU, while the game may be running. A
# check that passed is remembered with what it checked: the release, the server's files, the guest system and the Python
# runtime, by device, inode, size, time and mode, read from Termux without proot. Any change there, a failed start (see the
# logged command wrapper) or 12 hours make the next status check run in full again.
status_cache=$control/status-verified
status_cache_seconds=43200
# Sets runtime_stamp to the description of the installed runtime that a passed check is remembered with; fails when it cannot
# tell (no release, no guest system found, a link it does not recognise): the check then always runs.
make_runtime_stamp() {
    local rootfs venv system dependency_stamp
    runtime_stamp=
    [[ $active != "$termux_dir" && -d $control ]] || return 1
    rootfs=${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/containers/$distro/rootfs
    [[ -d $rootfs ]] || rootfs=${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/installed-rootfs/$distro
    [[ -d $rootfs/root ]] || return 1
    # The server's Python runtime is a link to a folder in the guest's home: /root/.local/share/infinite-loop/venvs/runtime.*
    venv=$(stat -c %N -- "$active/server/.venv" 2>/dev/null) || return 1
    [[ $venv =~ \ -\>\ [\'\"]?(/root/\.local/share/infinite-loop/venvs/[A-Za-z0-9._-]+)[\'\"]?$ ]] || return 1
    venv=$rootfs${BASH_REMATCH[1]}
    system=$active/system
    [[ -d $system/usr ]] || system=$rootfs
    runtime_stamp=$(stat -L -c '%n %d:%i:%s:%Y:%a' -- "$release" "$active/version" "$active/setup.sh" \
        "$active/server/.runtime-verified" "$active/server/AscNet.dll" "$active/server/relay.py" "$active/server/Configs" \
        "$active/server/table" "$active/server/mongo/usr/bin/mongod" "$system/usr/bin" "$system/usr/lib" "$system/usr/share" \
        2>/dev/null && stat -c '%n %d:%i:%s:%Y:%a' -- "$release" "$active/server/.venv" "$rootfs" "$venv" "$venv/bin" \
        "$venv/bin/python" "$venv/lib" 2>/dev/null) || { runtime_stamp=; return 1; }
    # Metadata for nested dependencies detects removals without importing the whole runtime through proot.
    dependency_stamp=$(LC_ALL=C find "$venv/bin" "$venv/lib" "$system/usr/bin" "$system/usr/lib" "$system/usr/share" \
        -printf '%p\t%y\t%i\t%s\t%T@\t%m\t%l\0' 2>/dev/null | LC_ALL=C sort -z | sha256sum) \
        || { runtime_stamp=; return 1; }
    runtime_stamp+=$'\n'${dependency_stamp%% *}
}
# Whether a passed check was remembered for exactly this runtime_stamp, less than status_cache_seconds ago.
runtime_check_remembered() {
    local -a lines
    local now
    [[ -n $runtime_stamp && -f $status_cache ]] || return 1
    { mapfile -t lines < "$status_cache"; } 2>/dev/null || return 1
    (( ${#lines[@]} > 1 )) && [[ ${lines[0]} =~ ^checked\ ([0-9]+)$ ]] || return 1
    printf -v now '%(%s)T' -1
    (( now >= BASH_REMATCH[1] && now - BASH_REMATCH[1] < status_cache_seconds )) || return 1
    local IFS=$'\n'
    [[ "${lines[*]:1}" == "$runtime_stamp" ]]
}
remember_runtime_check() {
    local now
    [[ -n $runtime_stamp ]] || return 0
    printf -v now '%(%s)T' -1
    { printf 'checked %s\n%s\n' "$now" "$runtime_stamp" > "$status_cache.$$" && mv -f -- "$status_cache.$$" "$status_cache"; } 2>/dev/null \
        || rm -f -- "$status_cache.$$" 2>/dev/null || true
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
# An install that was cut off (Termux swiped away, the phone switched off) runs no cleanup: its stage, with a whole copy of the
# guest system (about 1 GB), stayed in releases/ until the next install. Called with the runtime lock held, which every install
# holds from start to end, so every release but the current one is such a leftover (or one an install did not get to prune).
# What prune_releases would delete is moved out of releases/ at once (a rename on the same storage) and deleted in the
# background, so the start does not wait for it; whatever a killed deletion leaves is deleted the next time.
prune_releases_later() {
    local retired component trash moved=0
    local -a nice_command=()
    [[ -d $termux_dir/releases ]] || return 0
    for retired in "$termux_dir"/.next.????????; do
        [[ ! -L $retired ]] || rm -f -- "$retired" 2>/dev/null || true
    done
    for retired in "$termux_dir/releases"/runtime.*; do
        [[ -d $retired && ! -L $retired && ! $retired -ef $release ]] || continue
        if [[ $retired/system -ef $release/system && ! -L $retired/system ]]; then
            trash=
            for component in server builder runtime rish Mods setup.sh version; do
                [[ -e $retired/$component || -L $retired/$component ]] || continue
                [[ -n $trash ]] || trash=$(mktemp -d "$termux_dir/releases/.trash.XXXXXXXX" 2>/dev/null) || return 0
                mv -- "$retired/$component" "$trash/" 2>/dev/null || true
            done
            [[ -n $trash ]] || continue
        else
            trash=$(mktemp -d "$termux_dir/releases/.trash.XXXXXXXX" 2>/dev/null) || return 0
            mv -T -- "$retired" "$trash/release" 2>/dev/null || true
        fi
        moved=$((moved + 1))
        trace runtime "${retired##*/} is not the installed release (an install cut off, or not pruned): deleting it in the background"
    done
    for trash in "$termux_dir/releases"/.trash.????????; do
        [[ -d $trash && ! -L $trash ]] || continue
        (( moved )) || trace runtime "deleting what an earlier deletion of old releases left (${trash##*/})"
        command -v nice >/dev/null && nice_command=(nice -n 19)
        # Holds no lock and no output of this command: the launcher's answer and the next runtime command never wait for it.
        (
            exec 9>>"$termux_dir/releases/.trash.lock" && flock -n 9 || exit 0
            for trash in "$termux_dir/releases"/.trash.????????; do
                [[ -d $trash && ! -L $trash ]] || continue
                # A copied guest system has read-only folders, whose files cannot be deleted until they are writable.
                "${nice_command[@]}" rm -rf -- "$trash" 2>/dev/null \
                    || { chmod -R u+rwX -- "$trash"; "${nice_command[@]}" rm -rf -- "$trash"; } 2>/dev/null || true
            done
        ) </dev/null >/dev/null 2>&1 5>&- 6>&- 7>&- 8>&- &
        return 0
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
            && -f $script_dir/pgr_bundles.py && -f $script_dir/pgr_prerelease.py && -d $script_dir/Mods \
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
        install -m 0700 "$script_dir/runtime/"{modctl.py,clientcdn.py,moddetect-aarch64,outbound_proxy.py} "$stage/runtime/"
        # Online play. A package without it still installs: the game is played offline.
        [[ ! -f $script_dir/runtime/ascnet-p2p-aarch64 ]] \
            || install -m 0700 "$script_dir/runtime/ascnet-p2p-aarch64" "$stage/runtime/"
        install -m 0700 "$script_dir/runtime/rish/rish" "$stage/rish/"
        install -m 0400 "$script_dir/runtime/rish/"{rish_shizuku.dex,LICENSE} "$stage/rish/"
        install -m 0700 "$script_dir/pgr_gm_bundle.py" "$stage/builder/"
        install -m 0600 "$script_dir/pgr_bundles.py" "$stage/builder/"
        install -m 0700 "$script_dir/pgr_prerelease.py" "$stage/builder/"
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
        if (( ${#packages[@]} )); then termux_install "${packages[@]}"; fi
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
            [[ ! -f $stage/server/ascnet-p2p-aarch64 ]] || chmod 0700 "$stage/server/ascnet-p2p-aarch64" || return 1
            [[ -s $stage/server/AscNet.dll && -f $stage/server/relay.py && -d $stage/server/Configs && -d $stage/server/table \
                && -x $stage/mongo/usr/bin/mongod ]] || return 1
            mv "$stage/mongo" "$stage/server/mongo" || return 1
            : > "$stage/.unpacked"
        }
        trace_clock; unpack_began=$trace_us
        if ! unpack_payloads 2>/dev/null; then rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"; fi
        elapsed_since "$unpack_began"
        if [[ -e $stage/.unpacked ]]; then
            trace install "server and MongoDB unpacked in Termux in ${elapsed_ms} ms"
        else
            trace install "unpacking in Termux did not complete (${elapsed_ms} ms): the guest unpacks instead"
        fi
        debs=(--bind "$script_dir/runtime/debs:/mnt/guest-debs")
        check_only=0
        if [[ -d $active/system ]] && proot-distro login "$distro" "${system_bind[@]}" "${debs[@]}" \
            -- /bin/bash -s -- --guest packages-check < "$0" 8>&-; then
            ln -s "$(realpath "$active/system")" "$stage/system"
            check_only=1
            trace install "the installed guest system is current: reused (no snapshot)"
        else
            trace_clock; snapshot_began=$trace_us
            mkdir "$stage/system"
            # Copied from outside the guest when that works (the same files, without proot tracing every one of them).
            # proot-distro 5 keeps the container under containers/NAME/rootfs (older ones: installed-rootfs/NAME).
            rootfs=${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/containers/$distro/rootfs
            [[ -d $rootfs ]] || rootfs=${PREFIX:-/data/data/com.termux/files/usr}/var/lib/proot-distro/installed-rootfs/$distro
            if [[ -d $rootfs/usr && -d $rootfs/etc && -d $rootfs/var ]] \
                && cp -a -- "$rootfs/usr" "$rootfs/etc" "$rootfs/var" "$stage/system/" 2>/dev/null; then
                elapsed_since "$snapshot_began"
                trace install "guest system copied from $rootfs in Termux in ${elapsed_ms} ms"
            else
                trace install "copying the guest system in Termux failed or $rootfs is missing: the guest copies it"
                rm -rf -- "$stage/system"
                mkdir "$stage/system"
                proot-distro login "$distro" "${system_bind[@]}" --bind "$stage/system:/mnt/infinite-loop-snapshot" \
                    -- /bin/bash -s -- --guest snapshot-system < "$0" 8>&-
                elapsed_since "$snapshot_began"
                trace install "guest system snapshot made in the guest in ${elapsed_ms} ms"
            fi
        fi
        system_bind=()
        bind_system "$(realpath "$stage/system")"
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
            --bind "$stage:/mnt/infinite-loop-stage" --bind "$control:/mnt/infinite-loop-control" \
            --bind "$payload:/tmp/server-arm64.tar.gz" \
            --bind "$stage/builder:/mnt/mod-builder" \
            "${debs[@]}" \
            -- /bin/bash -s -- --guest install /tmp/server-arm64.tar.gz "$guest_app" "$check_only" < "$0" 8>&-
        elapsed_since "$trace_began"
        trace install "guest install finished; ${elapsed_ms} ms since the command started"
        [[ -s $stage/server/.runtime-verified ]] || die 'Staged runtime verification did not complete.'
        version=${3:-unknown}
        if [[ $# == 2 && -s $script_dir/runtime-version.txt ]]; then read -r version < "$script_dir/runtime-version.txt"; fi
        [[ $version =~ ^[A-Za-z0-9.-]+$ ]] || die 'Invalid runtime version.'
        printf '%s\n' "$version" > "$stage/version"
        if [[ $active != "$termux_dir" || ! -e $termux_dir/setup.sh ]]; then
            ln -s current/setup.sh "$next"
            mv -Tf -- "$next" "$termux_dir/setup.sh"
        fi
        ln -s "releases/${stage##*/}" "$next"
        # Both the guest and Termux now refer to this release through the same atomic pointer.
        mv -Tf -- "$next" "$release"
        trace install "release ${stage##*/} (version $version) is now current"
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
        [[ $# == 1 || ( $1 == start && $# == 2 ) || ( $1 == relay-only && ( $# == 2 || $# == 3 ) ) ]] || die 'Invalid runtime arguments.'
        mkdir -p "$control"
        prune_releases_later
        log_dir=/sdcard/Download/InfiniteLoop
        if ! mkdir -p "$log_dir" 2>/dev/null || ! probe=$(mktemp "$log_dir/.write.XXXXXXXX" 2>/dev/null); then
            log_dir=$HOME/.cache/infinite-loop-logs
            mkdir -p "$log_dir"
        else
            rm -f -- "$probe"
        fi
        rm -f -- "$control/stop" "$control/offline"
        # The services append to their logs across starts; each moves to NAME.1 here once over 5 MiB.
        for service_log in mongodb.log relay.log outbound-proxy.log p2p.log; do rotate_log "$log_dir/$service_log" || true; done
        # The launcher's Online switch, as a variable so that a setup.sh from before it simply starts offline.
        online=0
        [[ ${INFINITE_LOOP_ONLINE:-} != 1 ]] || online=1
        trace runtime "online play: $online"
        trace runtime "service logs in ${log_dir/#"$HOME"/~}; entering the guest for $1"
        runtime_command=$1
        shift
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" --bind "$control:/mnt/infinite-loop-control" \
            --bind "$log_dir:/mnt/infinite-loop-logs" \
            -- env INFINITE_LOOP_APP="$guest_app" INFINITE_LOOP_ONLINE="$online" \
            /bin/bash -s -- --guest "$runtime_command" "$@" < "$0" 8>&-
        ;;
    stop)
        [[ -d $control ]] || die 'Run install first.'
        : > "$control/stop"
        ;;
    offline)
        # Ends online play in the running server, which goes on offline.
        [[ -d $control ]] || die 'Run install first.'
        : > "$control/offline"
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
            [[ $version =~ ^[A-Za-z0-9.-]+$ ]] || version=unknown
            if (( ${components_busy:-0} )) && [[ $active != "$termux_dir" ]]; then
                # An install is replacing the release: the one in place verified itself when it was installed.
                printf '{"installed":true,"version":"%s","verified":false}\n' "$version"
                exit
            fi
            verify_code=127
            if command -v proot-distro >/dev/null; then
                verify_code=0
                make_runtime_stamp || true
                if ! runtime_check_remembered; then
                    timeout -k 5 25 \
                        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" -- env INFINITE_LOOP_APP="$guest_app" \
                        /bin/bash -s -- --guest verify < "$0" >/dev/null 2>&1 || verify_code=$?
                    # What was described before the check is what it checked: a change meanwhile shows at the next one.
                    if (( verify_code == 0 )); then remember_runtime_check; else rm -f -- "$status_cache" 2>/dev/null || true; fi
                fi
            fi
            if (( verify_code == 0 )); then
                printf '{"installed":true,"version":"%s"}\n' "$version"
            elif (( verify_code == 124 || verify_code == 137 )) && [[ $active != "$termux_dir" ]]; then
                # The check ran out of time (a busy phone, the game running) on a release that verified itself when it was
                # installed: not a missing server, which would put the setup screen and "Install server" back up.
                printf '{"installed":true,"version":"%s","verified":false}\n' "$version"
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
    mod-list)
        # The MODs the launcher offers one by one: bundled with this release, and the player's own in Termux's Mods folder.
        # Read only: no MOD lock, no game file, no log of its own.
        [[ $# == 1 ]] || die 'Usage: bash setup.sh mod-list'
        list_args=(--own "$termux_dir/Mods")
        [[ $active == "$termux_dir" ]] || list_args+=(--bundled "$active/Mods")
        # With what each MOD, the core and the builder hold now, so the launcher sees MODs in the game that are older.
        [[ ! -d $active/builder ]] || list_args+=(--builder "$active/builder")
        python3 "$active/runtime/modctl.py" mod-list "${list_args[@]}"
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
        mod_preflight restore
        action=${1#mod-}
        bundle_args=()
        [[ $# == 3 ]] && bundle_args=(--bundle "$3")
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" \
            "$action" --package "$2" "${bundle_args[@]}"
        ;;
    mod-apply)
        # An older launcher also sent its game server connection MOD (local|remote <address>), which no longer exists:
        # the relay serves the game. Refused before anything changes, so that launcher never records a MOD that is not there.
        (( $# != 6 )) || die 'The game server connection MOD was removed. Update the launcher, then apply the MODs again.'
        # "keep-game": the launcher updates the MODs by itself after a server update; a running game is never closed for it.
        [[ ( $# == 4 || $# == 5 && $5 == keep-game ) && ( $3 == mods || $3 =~ ^[01]$ && $4 =~ ^[01]$ ) ]] \
            || die 'Usage: bash setup.sh mod-apply <package> mods <id,id,...|-> [keep-game]'
        trap mod_finish EXIT
        trap 'exit 130' INT
        trap 'exit 143' TERM
        trap 'exit 129' HUP
        apply_mods "$2" "$3" "$4" "${5:-}"
        ;;
    cdn-audit)
        [[ $# -ge 4 && $# -le 7 ]] || die 'Usage: setup.sh cdn-audit <package> <region> <version> [--missing-only | repair-plan [filename] [--close-game]]'
        python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" "$@"
        ;;
    cdn-apply)
        [[ $# == 6 ]] || die 'Usage: setup.sh cdn-apply <package> <region> <version> <build> <matrix-sha1>'
        CRADLE_CLIENT_SETUP="$active/setup.sh" python3 "$active/runtime/modctl.py" --rish "$active/rish/rish" cdn-apply "$2" "$3" "$4" "$5" "$6"
        ;;
    prepare-jp-prerelease)
        [[ $# == 3 && $2 =~ ^[0-9]{1,10}$ && $3 =~ ^[0-9a-f]{40}$ ]] || die 'Invalid prerelease build'
        mkdir -p "$termux_dir/preload-compatibility"
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
            --bind "$active/builder:/mnt/mod-builder" \
            --bind "$active/runtime:/mnt/cradle-runtime" \
            --bind "$termux_dir/preload-compatibility:/mnt/preload-compatibility" \
            -- env PYTHONPATH=/mnt/cradle-runtime "$guest_app/.venv/bin/python" /mnt/mod-builder/pgr_prerelease.py \
                "/mnt/preload-compatibility/com.herogame.gplay.punishing.grayraven.jp/$2" "$2" "$3"
        ;;
    prepare-jp-classic)
        [[ $# == 2 && $2 == /sdcard/Download/InfiniteLoop/cdn-stage/classic-lobby-* && -d $2 ]] || die 'Invalid classic lobby staging directory'
        proot-distro login "$distro" "${release_bind[@]}" "${system_bind[@]}" \
            --bind "$active/builder:/mnt/mod-builder" \
            --bind "$active/runtime:/mnt/cradle-runtime" \
            --bind "$2:/mnt/classic-output" \
            -- env PYTHONPATH=/mnt/cradle-runtime "$guest_app/.venv/bin/python" /mnt/mod-builder/pgr_prerelease.py \
                /mnt/classic-output 1829549 7e5a9a41ff89fb348c6af6b6fb2b98e98fee3159 --classic
        ;;
    shizuku-status)
        # "running": rish reaches Shizuku (`id` reports the shell user). "stopped": Shizuku says its server is not running.
        # "unknown": anything else, such as Termux not being allowed in Shizuku. A failed check is tried three times, as the
        # service can need a moment right after Shizuku starts. Always exits 0.
        if [[ ! -x $active/rish/rish ]]; then
            echo stopped
        elif probe_dir=$(mktemp -d); then
            trap 'rm -rf -- "$probe_dir"' EXIT
            state=unknown
            for attempt in 1 2 3; do
                probe_code=0
                RISH_APPLICATION_ID=com.termux timeout -k 2 8 "$active/rish/rish" -c id 7>&- > "$probe_dir/$attempt" 2>&1 || probe_code=$?
                output=$(<"$probe_dir/$attempt") || output=
                if (( probe_code == 0 )) && [[ $output == *"uid=2000("* || $output == *"uid=0("* ]]; then state=running; break; fi
                if [[ $output == *"Server is not running"* ]]; then state=stopped; else state=unknown; fi
                (( attempt == 3 )) || sleep 1.5
            done
            echo "$state"
        else
            echo unknown
        fi
        ;;
    *) die 'Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|offline|status|mod-probe <package>|mod-install|mod-remove <package> [bundle-name]|mod-list|mod-apply <package> mods <id,id,...|-> [keep-game]|mod-alive|shizuku-status}' ;;
esac
