#!/usr/bin/env bash
# android-shell-soak.sh — repeatable on-device stress recipe for the idnet Android
# client (plan #2: JNI SIGABRT in the WebView request interceptor).
#
# Runs continuous, randomly interleaved UI-churn families against the installed
# app while monitoring logcat for native/Java crash signatures and tracking the
# app process for deaths/restarts. Text evidence only — never pulls screenshots.
#
# Usage: scripts/android-shell-soak.sh [--minutes N] [--serial SERIAL] [--check-log FILE]
# Exit codes: 0 = clean run; 1 = abort hits or process deaths found (each listed);
#             2 = usage error; 3 = device/environment error mid-run.
set -u

PACKAGE="network.idnet.app"
ACTIVITY="$PACKAGE/.MainActivity"
DEFAULT_SERIAL="R58M97ALNPP"
DUMP_PATH="/data/local/tmp/idnet_soak_ui.xml"
FAM_NAMES="focus-walk taps navigate routing-save rotate recreate fg-bg"

# Crash-signature detector (JNI aborts, libc aborts, fatal signals, Java crashes).
PATTERN='JNI DETECTED ERROR|A/libc.*abort|Fatal signal 6|FATAL EXCEPTION'

MINUTES=10
SERIAL="$DEFAULT_SERIAL"
CHECK_LOG=""

usage() {
    cat <<'EOF'
Usage: scripts/android-shell-soak.sh [OPTIONS]

Device soak harness for network.idnet.app: churns the WebView shell UI with
randomly interleaved families (focus-walks, taps, page navigations, Routing
card saves, orientation changes, Activity recreates, foreground/background
flips) while watching logcat for crash signatures and pid deaths. Text-only
evidence; settings touched by the script are restored on exit (also on INT/TERM).

Options:
  --minutes N       Churn duration in minutes (default: 10).
  --serial SERIAL   adb device serial (default: R58M97ALNPP).
  --check-log FILE  Offline mode: run the crash detector over a saved logcat
                    file (or excerpt); prints every matching line, exits 1 if
                    any hit — no device needed.
  -h, --help        Show this help.

Environment: SOAK_FORCE_FAMILY=<family> runs only that churn family on every
iteration (debug/reachability aid; families: focus-walk taps navigate
routing-save rotate recreate fg-bg).

Outputs: action log + raw logcat under .tmp/, summary line to stdout.
Exit: 0 clean · 1 abort hits or process deaths · 2 usage error · 3 env error.
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --minutes)
            [ $# -ge 2 ] || { echo "error: --minutes needs a value" >&2; exit 2; }
            MINUTES="$2"; shift 2 ;;
        --serial)
            [ $# -ge 2 ] || { echo "error: --serial needs a value" >&2; exit 2; }
            SERIAL="$2"; shift 2 ;;
        --check-log)
            [ $# -ge 2 ] || { echo "error: --check-log needs a file" >&2; exit 2; }
            CHECK_LOG="$2"; shift 2 ;;
        -h|--help)
            usage; exit 0 ;;
        *)
            echo "error: unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

# ---------------------------------------------------------------------------
# Detector (shared by live monitor, final pass and --check-log).
# Reads candidate log lines on stdin, writes matching crash lines to stdout.
detect_hits() {
    grep -E "$PATTERN" || true
}

if [ -n "$CHECK_LOG" ]; then
    if [ ! -r "$CHECK_LOG" ]; then
        echo "error: cannot read $CHECK_LOG" >&2
        exit 2
    fi
    hits=$(detect_hits < "$CHECK_LOG")
    if [ -n "$hits" ]; then
        echo "ABORT HITS in $CHECK_LOG:"
        printf '%s\n' "$hits"
        n=$(printf '%s\n' "$hits" | wc -l)
        echo "SOAK SUMMARY: check-log=$CHECK_LOG abort-hits=$n"
        exit 1
    fi
    echo "no crash signatures in $CHECK_LOG"
    echo "SOAK SUMMARY: check-log=$CHECK_LOG abort-hits=0"
    exit 0
fi

case "$MINUTES" in
    ''|*[!0-9]*) echo "error: --minutes must be a positive integer" >&2; exit 2 ;;
esac
[ "$MINUTES" -ge 1 ] || { echo "error: --minutes must be >= 1" >&2; exit 2; }

FORCE_FAMILY="${SOAK_FORCE_FAMILY:-}"
if [ -n "$FORCE_FAMILY" ]; then
    known=0
    for kf in $FAM_NAMES; do
        if [ "$kf" = "$FORCE_FAMILY" ]; then
            known=1
        fi
    done
    [ "$known" -eq 1 ] \
        || { echo "error: SOAK_FORCE_FAMILY='$FORCE_FAMILY' is not one of: $FAM_NAMES" >&2; exit 2; }
fi

# ---------------------------------------------------------------------------
adb_dev() { adb -s "$SERIAL" "$@"; }

note() { printf '%s %s\n' "$(date +%H:%M:%S)" "$*"; }

command -v adb >/dev/null 2>&1 || { echo "error: adb not on PATH" >&2; exit 3; }
if ! adb devices | awk '{print $1}' | grep -qx "$SERIAL"; then
    echo "error: device $SERIAL not attached (see: adb devices)" >&2
    exit 3
fi
adb_dev get-state >/dev/null 2>&1 || { echo "error: device $SERIAL not online" >&2; exit 3; }
adb_dev shell pm path "$PACKAGE" >/dev/null 2>&1 \
    || { echo "error: $PACKAGE not installed on $SERIAL" >&2; exit 3; }

mkdir -p .tmp
TS=$(date +%Y%m%d-%H%M%S)
RUNLOG=".tmp/soak-$TS.log"
RAWLOG=".tmp/soak-$TS-logcat.txt"
HITSFILE=".tmp/soak-$TS-hits.txt"
: > "$HITSFILE"

# --- save & restore device settings touched by churn ------------------------
SAVED_FONT=$(adb_dev shell settings get system font_scale | tr -d '\r')
SAVED_AUTOROT=$(adb_dev shell settings get system accelerometer_rotation | tr -d '\r')
SAVED_UROT=$(adb_dev shell settings get system user_rotation | tr -d '\r')
MON_PID=""
[ -n "$SAVED_FONT" ] && [ "$SAVED_FONT" != "null" ] || SAVED_FONT="1.0"
[ -n "$SAVED_AUTOROT" ] && [ "$SAVED_AUTOROT" != "null" ] || SAVED_AUTOROT="1"
[ -n "$SAVED_UROT" ] && [ "$SAVED_UROT" != "null" ] || SAVED_UROT="0"

# shellcheck disable=SC2329  # invoked from the EXIT/INT/TERM trap below
restore_settings() {
    adb_dev shell settings put system font_scale "$SAVED_FONT" >/dev/null 2>&1
    adb_dev shell settings put system user_rotation "$SAVED_UROT" >/dev/null 2>&1
    adb_dev shell settings put system accelerometer_rotation "$SAVED_AUTOROT" >/dev/null 2>&1
}

# shellcheck disable=SC2329  # invoked from the trap set at the end of this function
cleanup() {
    local rc=$?
    trap - EXIT INT TERM
    restore_settings
    if [ -n "$MON_PID" ]; then
        kill -- "-$MON_PID" 2>/dev/null || kill "$MON_PID" 2>/dev/null
        wait "$MON_PID" 2>/dev/null
    fi
    adb_dev shell rm -f "$DUMP_PATH" >/dev/null 2>&1
    exit "$rc"
}
trap cleanup EXIT INT TERM

# Auto-rotate must be off or user_rotation writes are ignored.
adb_dev shell settings put system accelerometer_rotation 0 >/dev/null 2>&1

# --- launch app & crash monitor ----------------------------------------------
adb_dev logcat -c >/dev/null 2>&1
# Single capture in its own session (a pipeline leaks its children across teardown);
# hits are found incrementally by scan_new_hits() and authoritatively from $RAWLOG at exit.
setsid adb -s "$SERIAL" logcat -v time > "$RAWLOG" 2>/dev/null &
MON_PID=$!
OFF_BYTES=0
scan_new_hits() {  # print crash signatures appended to the raw log since last call
    local size chunk
    size=$(wc -c < "$RAWLOG" 2>/dev/null || echo 0)
    if [ "$size" -gt "$OFF_BYTES" ]; then
        chunk=$(tail -c +"$((OFF_BYTES + 1))" "$RAWLOG" 2>/dev/null)
        OFF_BYTES=$size
        printf '%s\n' "$chunk" | detect_hits
    fi
}

# Make sure the screen is awake/unlocked so churn actually reaches the SPA.
adb_dev shell input keyevent KEYCODE_WAKEUP >/dev/null 2>&1
adb_dev shell wm dismiss-keyguard >/dev/null 2>&1

APP_PID=$(adb_dev shell pidof "$PACKAGE" | tr -d '\r' | awk '{print $1}')
if [ -z "$APP_PID" ]; then
    adb_dev shell monkey -p "$PACKAGE" -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1
    sleep 5
    APP_PID=$(adb_dev shell pidof "$PACKAGE" | tr -d '\r' | awk '{print $1}')
fi
[ -n "$APP_PID" ] || { echo "error: could not start $PACKAGE on $SERIAL" >&2; exit 3; }

note "soak start: device=$SERIAL pkg=$PACKAGE pid=$APP_PID minutes=$MINUTES" | tee "$RUNLOG"
note "logs: actions=$RUNLOG raw-logcat=$RAWLOG hits=$HITSFILE" | tee -a "$RUNLOG"

# --- helpers -----------------------------------------------------------------
read -r SCREEN_W SCREEN_H <<< "$(adb_dev shell wm size 2>/dev/null | tr -d '\r' | sed -E 's/.* ([0-9]+)x([0-9]+)/\1 \2/')"
[ -n "${SCREEN_W:-}" ] || { SCREEN_W=720; SCREEN_H=1560; }

in_bounds() {  # reject off-screen / status-bar / nav-bar tap points (rotation-aware)
    local x=$1 y=$2 r w=$SCREEN_W h=$SCREEN_H
    r=$(adb_dev shell settings get system user_rotation 2>/dev/null | tr -d '\r')
    case "$r" in 1|3) w=$SCREEN_H; h=$SCREEN_W ;; esac
    [ "$x" -ge 20 ] && [ "$x" -le $((w - 20)) ] \
        && [ "$y" -ge 100 ] && [ "$y" -le $((h - 80)) ]
}

SLEEPS=(0.4 0.6 0.8 1.0 1.5)
settle() { sleep "${SLEEPS[$((RANDOM % ${#SLEEPS[@]}))]}"; }

FAIL_WHY=""
DUMP=""
dump_ui() {  # fresh hierarchy, one node per line (cached in $DUMP); empty on failure
    local i
    FAIL_WHY=""
    for i in 1 2; do
        if adb_dev shell uiautomator dump "$DUMP_PATH" >/dev/null 2>&1 \
           && DUMP=$(adb_dev shell cat "$DUMP_PATH" 2>/dev/null | sed 's/></>\n</g') \
           && [ -n "$DUMP" ]; then
            return 0
        fi
        sleep 1
    done
    DUMP=""
    FAIL_WHY="uiautomator-dump-failed"
    return 1
}

dump_ready() {  # like dump_ui but waits out a recreation: SPA root must exist again
    local w
    for w in 1 2 3 4 5 6; do
        dump_ui || true
        printf '%s\n' "${DUMP:-}" | grep -q 'resource-id="app"' && return 0
        sleep 1
    done
    FAIL_WHY="${FAIL_WHY:-spa-not-ready}"
    return 1
}

center_of() {  # prints "x y" of the last non-degenerate bounds="[..][..]" on a node line
    printf '%s' "$1" \
        | grep -oE 'bounds="\[[0-9]+,[0-9]+\]\[[0-9]+,[0-9]+\]"' | tail -1 \
        | sed -E 's/bounds="\[([0-9]+),([0-9]+)\]\[([0-9]+),([0-9]+)\]"/\1 \2 \3 \4/' \
        | awk '$1 + $3 > 10 && $2 + $4 > 10 {print int(($1+$3)/2), int(($2+$4)/2)}'
}

tap_at() { adb_dev shell input tap "$1" "$2" >/dev/null 2>&1; }

# Taps the first node whose dump line matches $1 (a fixed-string text check).
tap_text() {
    local needle="$1" line xy
    line=$(printf '%s\n' "$DUMP" | grep -- "$needle" | head -1)
    if [ -z "$line" ]; then
        printf '%s\n' "$DUMP" > "${RUNLOG%.log}-faildump.xml"
        FAIL_WHY="no-node-for:$needle (screen capture saved to ${RUNLOG%.log}-faildump.xml)"
        return 1
    fi
    local x y
    xy=$(center_of "$line")
    if [ -z "$xy" ]; then
        FAIL_WHY="degenerate-bounds:$needle"
        return 1
    fi
    read -r x y <<< "$xy"
    if ! in_bounds "$x" "$y"; then
        FAIL_WHY="offscreen-node:$needle ($x,$y not on ${SCREEN_W}x${SCREEN_H})"
        return 1
    fi
    tap_at "$x" "$y"
    return 0
}

launch_app() {
    adb_dev shell monkey -p "$PACKAGE" -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 \
        || adb_dev shell am start -n "$ACTIVITY" >/dev/null 2>&1
}

ensure_foreground() {  # wake/unlock, drop a sticky IME and pull our Activity back if needed
    local focus ime
    focus=$(adb_dev shell dumpsys window 2>/dev/null | grep -m1 'mCurrentFocus' | tr -d '\r')
    # A visible soft keyboard shifts the WebView layout and drops navbar labels from
    # the accessibility tree — close it first so page navigation stays reliable.
    ime=$(adb_dev shell dumpsys input_method 2>/dev/null | grep -m1 'mInputShown=true' || true)
    if [ -n "$ime" ]; then
        adb_dev shell input keyevent KEYCODE_BACK >/dev/null 2>&1
        sleep 0.5
    fi
    case "$focus" in
        *MainActivity*) return 0 ;;
        *)
            note "foreground lost ('$focus') — recovering" | tee -a "$RUNLOG"
            adb_dev shell input keyevent KEYCODE_WAKEUP >/dev/null 2>&1
            adb_dev shell wm dismiss-keyguard >/dev/null 2>&1
            launch_app
            sleep 2
            return 1
            ;;
    esac
}

# --- churn families ----------------------------------------------------------
for f in $FAM_NAMES; do eval "COUNT_${f//-/_}=0"; done

fam_focus_walk() {   # directional DPAD navigation over the focused WebView
    local keys=(KEYCODE_DPAD_DOWN KEYCODE_DPAD_UP KEYCODE_DPAD_LEFT KEYCODE_DPAD_RIGHT KEYCODE_TAB)
    local i n=$((3 + RANDOM % 3)) k
    for i in $(seq 1 "$n"); do
        k=${keys[$((RANDOM % ${#keys[@]}))]}
        adb_dev shell input keyevent "$k" >/dev/null 2>&1
        sleep 0.2
    done
    # occasionally activate whatever has focus (drives real API round-trips)
    if [ $((RANDOM % 8)) -eq 0 ]; then
        adb_dev shell input keyevent KEYCODE_DPAD_CENTER >/dev/null 2>&1
    fi
}

fam_taps() {         # tap a random on-screen node that carries text
    dump_ready || return 1
    mapfile -t cands < <(printf '%s\n' "$DUMP" \
        | grep -E 'text="[^"]+"' | grep -v 'bounds="\[0,0\]\[' )
    [ "${#cands[@]}" -gt 0 ] || { FAIL_WHY="no-tap-candidates"; return 1; }
    local i line xy x y
    for i in $(seq 1 6); do
        line=${cands[$((RANDOM % ${#cands[@]}))]}
        xy=$(center_of "$line")
        [ -n "$xy" ] || continue
        read -r x y <<< "$xy"
        if in_bounds "$x" "$y"; then
            tap_at "$x" "$y"
            return 0
        fi
    done
    FAIL_WHY="no-in-bounds-tap-target"
    return 1
}

fam_navigate() {     # walk the SPA navbar pages by label
    dump_ready || return 1
    local pages=(Connection DNS Routing Firewall Statistics Logs)
    tap_text "text=\"${pages[$((RANDOM % ${#pages[@]}))]}\""
}

fam_routing_save() { # open Routing and fire its card save (PUT fires when a change dirtied it)
    local rot xy="" x y dline ok=0 o
    rot=$(adb_dev shell settings get system user_rotation 2>/dev/null | tr -d '\r')
    case "$rot" in ''|null) rot=0 ;; esac
    local cur _w
    cur=$(adb_dev shell settings get system user_rotation 2>/dev/null | tr -d '\r')
    case "$cur" in ''|null) cur=0 ;; esac
    rot="$cur"
    # The Traffic-rules bar can overflow the narrow portrait viewport, so retry in
    # landscape before giving up; whatever rotation was active is restored after.
    # Only write when the value actually changes — a same-value `settings put` still
    # broadcasts onConfigurationChanged and recreates the Activity under test.
    for o in "$rot" 1; do
        [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: attempt rot=$o cur=$cur"
        if [ "$o" != "$cur" ]; then
            adb_dev shell settings put system user_rotation "$o" >/dev/null 2>&1
            cur="$o"
            sleep 2
        fi
        dump_ready || { [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: not-ready ($FAIL_WHY)"; continue; }
        if ! printf '%s\n' "$DUMP" | grep -q 'resource-id="add-rule"'; then
            tap_text 'text="Routing"' >/dev/null 2>&1 \
                || { [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: nav-tap failed ($FAIL_WHY)"; true; }
            settle
            dump_ready || { [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: not-ready after nav ($FAIL_WHY)"; continue; }
        fi
        dline=$(printf '%s\n' "$DUMP" | grep -m1 'resource-id="save-traffic-rules"' || true)
        [ -n "$dline" ] || { [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: no save node ($(printf '%s\n' "$DUMP" | grep -c 'resource-id=\"'))"; continue; }
        xy=$(center_of "$dline")
        [ -n "$xy" ] || { [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: no usable bounds on save node (${#dline}B line)"; continue; }
        read -r x y <<< "$xy"
        if in_bounds "$x" "$y"; then
            tap_at "$x" "$y"
            ok=1
            break
        fi
        [ "${SOAK_DEBUG:-}" = "1" ] && note "routing-save dbg: rot=$o center=($x,$y) offscreen on ${SCREEN_W}x${SCREEN_H}"
    done
    if [ "$cur" != "$rot" ]; then
        adb_dev shell settings put system user_rotation "$rot" >/dev/null 2>&1
        sleep 1
    fi
    if [ "$ok" = "1" ]; then
        note "routing-save: tapped the Routing page's save button (API round-trip)" | tee -a "$RUNLOG"
    else
        note "routing-save: save control not reachable right now (skipped)" | tee -a "$RUNLOG"
    fi
}

fam_rotate() {       # cycle display rotation with settle delays (triggers config changes)
    local r
    r=$(adb_dev shell settings get system user_rotation 2>/dev/null | tr -d '\r')
    case "$r" in ''|null) r=0 ;; esac
    r=$(( (r + 1 + RANDOM % 3) % 4 ))
    adb_dev shell settings put system user_rotation "$r" >/dev/null 2>&1
    sleep 1.5
}

FONTS=(1.0 1.15 1.3 1.05)
fam_recreate() {     # Activity-recreate attempts, randomly one of the proven routes
    case $((RANDOM % 3)) in
        0)  # SingleTask relaunch route
            adb_dev shell am start -n "$ACTIVITY" >/dev/null 2>&1
            ;;
        1)  # undeclared-config toggle (font_scale): recreates despite task-02 flags
            local alt="$SAVED_FONT"
            while [ "$alt" = "$SAVED_FONT" ]; do
                alt=${FONTS[$((RANDOM % ${#FONTS[@]}))]}
            done
            adb_dev shell settings put system font_scale "$alt" >/dev/null 2>&1
            sleep 1.2
            adb_dev shell settings put system font_scale "$SAVED_FONT" >/dev/null 2>&1
            ;;
        2)  # recreation hammer: back-to-back font_scale toggles WITHOUT settle delays
            local a=${FONTS[$((RANDOM % ${#FONTS[@]}))]} b=${FONTS[$((RANDOM % ${#FONTS[@]}))]} i
            for i in 1 2 3 4; do
                if [ $((i % 2)) -eq 1 ]; then
                    adb_dev shell settings put system font_scale "$a" >/dev/null 2>&1
                else
                    adb_dev shell settings put system font_scale "$b" >/dev/null 2>&1
                fi
            done
            adb_dev shell settings put system font_scale "$SAVED_FONT" >/dev/null 2>&1
            ;;
    esac
}

fam_fg_bg() {        # foreground/background flip
    adb_dev shell input keyevent KEYCODE_HOME >/dev/null 2>&1
    sleep 0.8
    launch_app
    sleep 1
}

run_family() {
    case "$1" in
        focus-walk)   fam_focus_walk ;;
        taps)         fam_taps ;;
        navigate)     fam_navigate ;;
        routing-save) fam_routing_save ;;
        rotate)       fam_rotate ;;
        recreate)     fam_recreate ;;
        fg-bg)        fam_fg_bg ;;
    esac
}

# Weighted pool so families interleave randomly, not sequentially.
POOL=()
add_weighted() { local f=$1 n=$2 i; for i in $(seq 1 "$n"); do POOL+=("$f"); done; }
add_weighted focus-walk 4
add_weighted taps 4
add_weighted navigate 3
add_weighted routing-save 1
add_weighted rotate 2
add_weighted recreate 3
add_weighted fg-bg 2
# SOAK_FORCE_FAMILY single-family override is parsed & validated above (pre-flight).

check_pid() {  # process-death / restart tracker (our churn never changes the pid)
    local cur
    cur=$(adb_dev shell pidof "$PACKAGE" | tr -d '\r' | awk '{print $1}')
    if [ "$cur" != "$APP_PID" ]; then
        DEATHS=$((DEATHS + 1))
        note "!! PROCESS DEATH #$DEATHS: pid $APP_PID -> '${cur:-gone}' ($(date +%H:%M:%S))" | tee -a "$RUNLOG"
        APP_PID="$cur"
        if [ -z "$APP_PID" ]; then
            sleep 2
            launch_app
            sleep 4
            APP_PID=$(adb_dev shell pidof "$PACKAGE" | tr -d '\r' | awk '{print $1}')
        fi
    fi
}

# --- main loop ----------------------------------------------------------------
START=$(date +%s)
END=$((START + MINUTES * 60))
DEATHS=0
ITER=0
ADB_FAILS=0

while [ "$(date +%s)" -lt "$END" ]; do
    fam=${POOL[$((RANDOM % ${#POOL[@]}))]}
    if [ -n "$FORCE_FAMILY" ]; then
        fam="$FORCE_FAMILY"
    fi
    ensure_foreground || true
    var="COUNT_${fam//-/_}"
    eval "$var=\$(( \$var + 1 ))"
    if ! run_family "$fam"; then
        ADB_FAILS=$((ADB_FAILS + 1))
        note "churn '$fam' iteration failed${FAIL_WHY:+ ($FAIL_WHY)} (cumulative adb failures: $ADB_FAILS)" | tee -a "$RUNLOG"
        case "${FAIL_WHY:-}" in
            spa-not-ready|uiautomator-dump-failed*)
                # Sticky modal dialogs (opened by random taps) or a sleeping screen hide
                # the SPA from dumps while MainActivity keeps focus — dismiss & recover.
                note "recovering UI: back (close modal), wake/unlock, relaunch" | tee -a "$RUNLOG"
                adb_dev shell input keyevent KEYCODE_BACK >/dev/null 2>&1
                sleep 0.5
                adb_dev shell input keyevent KEYCODE_WAKEUP >/dev/null 2>&1
                adb_dev shell wm dismiss-keyguard >/dev/null 2>&1
                launch_app
                sleep 3
                ;;
        esac
        if [ "$ADB_FAILS" -ge 30 ]; then
            echo "error: too many consecutive churn/adb failures — device unusable" >&2
            exit 3
        fi
    else
        ADB_FAILS=0
    fi
    ITER=$((ITER + 1))
    check_pid
    new_hits=$(scan_new_hits)
    if [ -n "$new_hits" ]; then
        printf '%s\n' "$new_hits" >> "$HITSFILE"
        note "!! crash signature appeared in logcat (see $RAWLOG)" | tee -a "$RUNLOG"
    fi
    settle
done

DURATION=$(( $(date +%s) - START ))

# Stop the capture, then one authoritative pass over the full raw log.
kill -- "-$MON_PID" 2>/dev/null || kill "$MON_PID" 2>/dev/null; wait "$MON_PID" 2>/dev/null || true
MON_PID=""
sleep 1
detect_hits < "$RAWLOG" > "$HITSFILE.tmp" 2>/dev/null || true
mv "$HITSFILE.tmp" "$HITSFILE"

ABORTS=$(wc -l < "$HITSFILE" | tr -d ' ')

FAMS=""
v=0
for f in $FAM_NAMES; do
    eval "v=\$COUNT_${f//-/_}"
    FAMS="$FAMS$f=$v,"
done
FAMS=${FAMS%,}

SUMMARY="SOAK SUMMARY: duration=${DURATION}s iterations=$ITER families{$FAMS} abort-hits=$ABORTS process-deaths=$DEATHS"
note "$SUMMARY" | tee -a "$RUNLOG"

if [ "$ABORTS" -gt 0 ]; then
    echo "ABORT HITS:" | tee -a "$RUNLOG"
    tee -a "$RUNLOG" < "$HITSFILE"
fi
if [ "$DEATHS" -gt 0 ] || [ "$ABORTS" -gt 0 ]; then
    exit 1
fi
exit 0
