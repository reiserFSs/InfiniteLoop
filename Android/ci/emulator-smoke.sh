#!/usr/bin/env bash
# Launcher smoke test on an emulator, in two parts that android-release.yml runs on two machines.
#   emulator-smoke.sh APK OUT          the launcher alone: first start, rotation, and the process being killed in the
#       background (it stays on its first setup screen; what this checks is that it never crashes or loses its state).
#       Then a player who skips setup: the main button must be Set up and lead back to setup, and Export Logs must open.
#   emulator-smoke.sh APK OUT TERMUX   the setup steps with Termux, up to installing the server.
set -euo pipefail
apk=$1 out=$2 termux=${3:-}
package=jp.cradle.link
mkdir -p "$out"
adb install -r "$apk"
adb logcat -c
launch() { adb shell am start -W -n "$package/.MainActivity" >/dev/null; sleep 5; }
shot() {
    adb exec-out screencap -p > "$out/$1.png"
    adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1 && adb pull /sdcard/ui.xml "$out/$1.xml" >/dev/null 2>&1 || true
    # What the screen says, in the job log: the words a player would read.
    echo "--- $1"
    [[ -s $out/$1.xml ]] && grep -o 'text="[^"]\+"' "$out/$1.xml" | sed 's/^text="//; s/"$//' || true
}
alive() { adb shell pidof "$package" >/dev/null; }
# Taps the middle of the element whose text is $1 (or, failing that, starts with it) in a UI dump, buttons first.
tap_text() {
    local point
    point=$(python3 - "$1" "$2" <<'PY'
import re, sys
import xml.etree.ElementTree as ET
want, dump = sys.argv[1], sys.argv[2]
try:
    tree = ET.parse(dump)
except (OSError, ET.ParseError):
    raise SystemExit(1)
parent = {child: node for node in tree.iter() for child in node}
def clickable(node):
    while node is not None:
        if node.get("clickable") == "true":
            return True
        node = parent.get(node)
    return False
nodes = list(tree.iter("node"))
# A button can share its words with the screen's title, so a match inside something clickable comes first.
for match in (lambda t: t == want, lambda t: t.startswith(want)):
    for node in sorted(nodes, key=lambda n: not clickable(n)):
        if match(node.get("text", "")):
            x1, y1, x2, y2 = map(int, re.findall(r"\d+", node.get("bounds", "")))
            print((x1 + x2) // 2, (y1 + y2) // 2)
            raise SystemExit(0)
raise SystemExit(1)
PY
    ) || return 1
    adb shell input tap $point
}

screen_has() { grep -qF "$1" "$out/$2.xml" 2>/dev/null; }
wait_for_text() {
    local text=$1 name=$2 until=$((SECONDS + $3))
    # A screen dump takes a few seconds itself, so the limit is on the clock, not on the number of looks.
    while ((SECONDS < until)); do
        shot "$name" >/dev/null
        screen_has "$text" "$name" && { shot "$name"; return 0; }
        sleep 2
    done
    shot "$name"
    return 1
}
# How many elements a player can tap (or that sit inside something tappable) read exactly one of the given texts.
count_buttons() {
    python3 - "$out/$1.xml" "${@:2}" <<'PY'
import sys
import xml.etree.ElementTree as ET
dump, wanted = sys.argv[1], set(sys.argv[2:])
try:
    tree = ET.parse(dump)
except (OSError, ET.ParseError):
    print(-1)
    raise SystemExit(0)
parent = {child: node for node in tree.iter() for child in node}
def clickable(node):
    while node is not None:
        if node.get("clickable") == "true":
            return True
        node = parent.get(node)
    return False
print(sum(1 for node in tree.iter("node") if node.get("text", "") in wanted and clickable(node)))
PY
}
# True when the element that mentions $1 also starts with it: the plain words come first, not an error code.
text_starts_with() {
    python3 - "$1" "$out/$2.xml" <<'PY'
import sys
import xml.etree.ElementTree as ET
want, dump = sys.argv[1], sys.argv[2]
try:
    texts = [node.get("text", "") for node in ET.parse(dump).iter("node")]
except (OSError, ET.ParseError):
    raise SystemExit(1)
found = [text for text in texts if want in text]
raise SystemExit(0 if found and all(text.startswith(want) for text in found) else 1)
PY
}
# The window that has the focus belongs to the launcher (not a picker, a share sheet or another app).
focused_window() { adb shell dumpsys window 2>/dev/null | grep -m1 'mCurrentFocus=' || true; }
launcher_in_front() { [[ $(focused_window) == *"$package/"* ]]; }
# Another app's window (a picker, a share sheet) has the focus, not just nothing for a moment.
other_app_in_front() {
    local focus
    focus=$(focused_window)
    [[ $focus == *"/"* && $focus != *"$package/"* ]]
}
# Taps $1 on a fresh look at the screen, scrolling down once when it is below the fold.
tap_on_screen() {
    local text=$1 name=$2 width= height=
    shot "$name" >/dev/null
    tap_text "$text" "$out/$name.xml" && return 0
    read -r width height < <(adb shell wm size | sed -n 's/.*: *\([0-9]*\)x\([0-9]*\).*/\1 \2/p' | tail -n 1) || true
    [[ -n $width && -n $height ]] || return 1
    adb shell input swipe $((width / 2)) $((height * 3 / 4)) $((width / 2)) $((height / 4)) 300
    sleep 2
    shot "$name" >/dev/null
    tap_text "$text" "$out/$name.xml"
}

launch
shot 0-notification-question
# The player answers Allow; the rest of the test looks at the launcher itself.
tap_text "Allow" "$out/0-notification-question.xml" || adb shell pm grant "$package" android.permission.POST_NOTIFICATIONS
sleep 3
shot 1-first-start
alive || { echo "the launcher is not running after it was opened"; exit 1; }

if [[ -z $termux ]]; then
    first_pid=$(adb shell pidof "$package")

    adb shell settings put system accelerometer_rotation 0
    adb shell settings put system user_rotation 1
    sleep 4
    shot 2-landscape
    adb shell settings put system user_rotation 0
    sleep 4
    shot 3-portrait
    [[ $(adb shell pidof "$package") == "$first_pid" ]] || { echo "turning the phone restarted the launcher"; exit 1; }

    # Android kills a launcher in the background when it needs memory; coming back must restore it, not crash.
    adb shell input keyevent KEYCODE_HOME
    sleep 2
    adb shell am kill "$package"
    sleep 2
    ! alive || { echo "the background launcher was not killed"; exit 1; }
    launch
    shot 4-after-process-death
    alive || { echo "the launcher did not come back after being killed"; exit 1; }

    # A rotation right after coming back, while the restored screen is still settling.
    adb shell settings put system user_rotation 1
    sleep 3
    adb shell settings put system user_rotation 0
    sleep 3
    shot 5-rotated-after-restore
    alive || { echo "the launcher died when turned after a restore"; exit 1; }

    # A player who taps "Skip setup" lands on the main screen. Without Termux nothing can start, so its one main button
    # must be "Set up" (no PLAY that can only fail), there must be exactly one such fix button, and it must bring them back
    # to the step that is missing. This runs before Termux is installed and ends back on the first setup step.
    fix_labels=("Set up" "Allow" "Open Termux" "Open Termux settings" "Fix in Termux" "Open Shizuku" "Free up space" "VPN settings" "Let Termux run" "Restart Server" "Open MOD settings" "Try again")
    tap_on_screen "Skip setup" 5a-first-step || { echo "the first setup step offers no Skip setup"; exit 1; }
    wait_for_text "Set up" 5b-setup-skipped 15 || { echo "Skip setup did not lead to a main screen whose button is Set up"; exit 1; }
    ! screen_has "PLAY" 5b-setup-skipped || { echo "the main screen offers PLAY although Termux is missing"; exit 1; }
    fixes=$(count_buttons 5b-setup-skipped "${fix_labels[@]}")
    [[ $fixes == 1 ]] || { echo "the main screen offers $fixes fix buttons instead of one"; exit 1; }
    # Turning the phone keeps the screen and its button.
    adb shell settings put system user_rotation 1
    sleep 3
    adb shell settings put system user_rotation 0
    sleep 3
    shot 5d-main-rotated
    alive || { echo "the launcher died when turned on the main screen"; exit 1; }
    [[ $(count_buttons 5d-main-rotated "Set up") == 1 ]] || { echo "turning the phone lost the Set up button"; exit 1; }

    # Export Logs on the same screen must open something: the folder picker, or a share sheet once a zip is written. A
    # different export screen is only noted here; the launcher staying in front with nothing opened is a failure.
    if tap_on_screen "Export Logs" 5e-export; then
        if wait_for_text "Write to zip" 5e-export 10; then
            tap_text "Write to zip" "$out/5e-export.xml"
            opened=
            until=$((SECONDS + 20))
            while ((SECONDS < until)); do
                sleep 2
                other_app_in_front && { opened=1; break; }
                shot 5f-export-written >/dev/null
                if screen_has "Share" 5f-export-written; then
                    tap_text "Share" "$out/5f-export-written.xml" || true
                fi
            done
            [[ -n $opened ]] || { shot 5f-export-written; echo "Write to zip opened neither a folder picker nor a share sheet"; exit 1; }
            shot 5f-export-opened
            # Back closes it, as a player would; a Back is only sent while the other app still has the screen.
            for _ in 1 2 3; do
                other_app_in_front || break
                adb shell input keyevent KEYCODE_BACK
                sleep 3
            done
            until=$((SECONDS + 10))
            until launcher_in_front || ((SECONDS >= until)); do sleep 1; done
            launcher_in_front || { echo "Back did not return to the launcher from the export"; exit 1; }
        else
            echo "note: the export screen has no Write to zip button; the export was not opened"
        fi
        # Back from the export screen (and only from there: Back on the main screen would leave the launcher).
        for _ in 1 2 3; do
            shot 5g-back-from-export >/dev/null
            screen_has "Set up" 5g-back-from-export && break
            launcher_in_front || break
            adb shell input keyevent KEYCODE_BACK
            sleep 3
        done
        wait_for_text "Set up" 5g-back-from-export 10 || { echo "Back did not return to the main screen after the export"; exit 1; }
    else
        echo "note: no Export Logs entry on the main screen"
    fi
    alive || { echo "the launcher died during the log export"; exit 1; }

    # The main button takes the player back to the guided setup, on the step that is missing.
    shot 5h-main >/dev/null
    tap_on_screen "Set up" 5h-main || { echo "the Set up button could not be tapped"; exit 1; }
    wait_for_text "Install Termux" 5i-back-to-setup 15 || { echo "Set up did not lead back to the Install Termux step"; exit 1; }
    screen_has "Skip setup" 5i-back-to-setup || { echo "Set up did not open the guided setup"; exit 1; }
else
    # With Termux (its x86_64 build, as this emulator runs x86_64): the setup steps a player takes, up to installing the
    # server, which then stops because the server needs a 64-bit ARM phone. This checks the launcher and Termux talk.
    adb install -r "$termux"
    # Termux asks for storage itself in the pasted command; granting it here keeps the test to the launcher's steps.
    adb shell pm grant com.termux android.permission.READ_EXTERNAL_STORAGE || true
    adb shell pm grant com.termux android.permission.WRITE_EXTERNAL_STORAGE || true
    launch
    wait_for_text "Allow Termux control" 6-termux-installed 20 || { echo "the launcher did not see Termux"; exit 1; }
    tap_text "Allow Termux control" "$out/6-termux-installed.xml"
    wait_for_text "Allow" 7-permission-question 15 || { echo "no permission question for Termux control"; exit 1; }
    tap_text "Allow" "$out/7-permission-question.xml"
    wait_for_text "Copy command and open Termux" 8-permission-given 20 || { echo "the launcher did not move on after Allow"; exit 1; }
    tap_text "Copy command and open Termux" "$out/8-permission-given.xml"
    # Termux unpacks its own system on first start; its shell runs once that is done.
    until=$((SECONDS + 120))
    until adb shell ps -A -o USER,NAME 2>/dev/null | tr -d '\r' | awk '$2 ~ /(^|\/)-?bash$/ && $1 ~ /^u0_a/ { found = 1 } END { exit !found }'; do
        ((SECONDS < until)) || { echo "note: no Termux shell after 2 minutes"; break; }
        sleep 2
    done
    sleep 5
    shot 9-termux
    # Termux asks for notifications on its first start; a player taps Allow, as the step's hint says.
    if screen_has "Allow" 9-termux; then
        tap_text "Allow" "$out/9-termux.xml"
        sleep 3
        shot 9-termux-answered
    fi
    adb shell input keycombination KEYCODE_CTRL_LEFT KEYCODE_ALT_LEFT KEYCODE_V
    sleep 2
    adb shell input keyevent KEYCODE_ENTER
    sleep 15
    adb exec-out screencap -p > "$out/10-pasted.png"
    launch
    shot 11-back-in-launcher
    # Back from Termux the launcher asks Termux by itself ("Checking…") and starts the server install once it answers;
    # "I pasted it" comes back only when Termux gave no answer, and is then tapped as a player would.
    until=$((SECONDS + 20))
    while ((SECONDS < until)) && screen_has "Checking" 11-back-in-launcher; do
        sleep 2
        shot 11-back-in-launcher >/dev/null
    done
    shot 11-back-in-launcher
    if screen_has "I pasted it" 11-back-in-launcher; then
        tap_text "I pasted it" "$out/11-back-in-launcher.xml"
    fi
    # Some emulator images report their network as mobile data: the launcher then asks before a download, and a player
    # taps Download.
    for _ in 1 2 3; do
        sleep 3
        shot 11-back-in-launcher >/dev/null
        screen_has "Use mobile data?" 11-back-in-launcher || break
        tap_text "Download" "$out/11-back-in-launcher.xml"
    done
    # The launcher now asks Termux, installs the server, and is told this phone cannot run it.
    if ! wait_for_text "64-bit ARM" 12-install-result 600; then
        echo "the launcher did not reach the server install through Termux"
        exit 1
    fi
    # Nothing to retry on a phone that cannot run the server.
    ! screen_has "Try again" 12-install-result || { echo "a retry that can only fail is offered"; exit 1; }
fi

adb logcat -d > "$out/logcat.txt"
if grep -nE "FATAL EXCEPTION|ANR in $package|Process: $package" "$out/logcat.txt"; then
    grep -A40 "FATAL EXCEPTION" "$out/logcat.txt" || true
    echo "the launcher crashed or stopped responding"
    exit 1
fi
echo "launcher emulator smoke passed"
