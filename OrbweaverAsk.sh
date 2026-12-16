#!/usr/bin/env bash
# Orbweaver's answer channel for Claude Code's PermissionRequest hook (CB-560).
#
#   OrbweaverAsk.sh ask <seconds>   PermissionRequest: ask the app, wait for it
#   OrbweaverAsk.sh hello           SessionStart / UserPromptSubmit: "this session has me"
#
# Why a second script and not a mode of OrbweaverHook.sh: that one must print
# nothing, ever, because Codex reads its stdout as a permission verdict. This one
# prints exactly one thing, and only when Orbweaver has answered a question: on
# a PermissionRequest hook, stdout is a decision. So the rule here is the
# opposite of "report what you can": no verdict, a malformed verdict, a verdict
# for another request, a symlink, a file somebody else owns, an app that is gone,
# a deadline that has passed -- every one of those prints nothing and exits 0,
# which Claude Code reads as "no decision" and leaves the terminal form working
# (measured on 2.1.348). The contract is docs/cb-560-plan.md, section 1.
#
# What it must never do: outlive its question, its app or its deadline, or cost
# anything while it waits. A hook that is answered in the terminal is NOT
# stopped by Claude Code (measured), so this process has to end itself -- the
# app tells it so with a "withdrawn" verdict, and the other exits are the app
# staying gone (pid dead or heartbeat frozen) for a 10-minute grace period,
# Claude Code going away, and the deadline. The wait is built from builtins and a short sleep; nothing is forked
# per poll but the sleep itself, and after the first minute that is once a second.
#
# Stock macOS bash 3.2 only: no associative arrays, no ${var,,}, no read -N, no
# fractional read -t, no printf %(...)T.

# Not one byte on stderr, whatever goes wrong.
exec 2>/dev/null

MODE="${1:-}"
DIR=""
REQ=""
ANS=""
TMP=""

# Removed on every way out, signals included. "The request file disappearing is
# the helper's acknowledgement", so this is a part of the protocol, not tidying.
cleanup() {
    [ -n "$REQ" ] && rm -f "$REQ"
    [ -n "$ANS" ] && rm -f "$ANS"
    [ -n "$TMP" ] && rm -f "$TMP"
}
trap 'cleanup; exit 0' EXIT
trap 'exit 0' HUP INT TERM

# The same directory the hook and the app resolve (StatusDirectory.Root), in the
# same order -- see OrbweaverHook.sh for why TMPDIR is last.
ROOT="${ORBWEAVER_STATUS_ROOT:-}"
if [ -z "$ROOT" ]; then
    ROOT=$(getconf DARWIN_USER_TEMP_DIR 2>/dev/null)
    [ -n "$ROOT" ] && [ -d "$ROOT" ] || ROOT=""
fi
[ -n "$ROOT" ] || ROOT="${TMPDIR:-/tmp/}"
STATUS="${ROOT%/}/orbweaver"
ASK="$STATUS/ask"

# A directory we are willing to put a request in or read a verdict from: really a
# directory, not a symlink to one, and ours. Somebody else's directory could hold
# a verdict that approves a command.
safe_dir() {
    [ -d "$1" ] && [ ! -L "$1" ] && [ -O "$1" ]
}

# A file we are willing to believe: a regular file, not a symlink, ours.
safe_file() {
    [ -f "$1" ] && [ ! -L "$1" ] && [ -O "$1" ]
}

# Stdin, whole, on one line. Claude Code writes compact JSON, so the only line
# breaks that can appear are between tokens (inside a string they are escaped),
# and dropping them changes nothing a JSON parser sees. Builtins only.
read_payload() {
    local raw=""
    IFS= read -r -d '' raw
    raw="${raw//$'\n'/}"
    raw="${raw//$'\r'/}"
    PAYLOAD="$raw"
}

alive() {
    case "$1" in
        ''|*[!0-9]*) return 1 ;;
    esac
    kill -0 "$1" 2>/dev/null
}

# "pid" out of the app's {"v":1,"pid":123,"beat":4} -- builtins, so the 10 s
# re-read costs no process.
APP_PID=""
APP_LINE=""
read_app() {
    APP_PID=""
    APP_LINE=""
    safe_file "$ASK/.app" || return 1
    local line=""
    IFS= read -r line < "$ASK/.app"
    [ -n "$line" ] || return 1
    APP_LINE="$line"
    local rest="${line#*\"pid\":}"
    [ "$rest" != "$line" ] || return 1
    APP_PID="${rest%%[!0-9]*}"
    [ -n "$APP_PID" ]
}

# ------------------------------------------------------------------- hello --
# An empty file named for the session in seen/ (the session has this helper),
# touched every time so its mtime says when.
if [ "$MODE" = "hello" ]; then
    MARKER_DIR=seen
    read_payload
    # The first "session_id":"..." only, and only if its value is plain: it goes
    # into a file name. An escaped copy inside a prompt reads \"session_id\" and
    # cannot match.
    rest="${PAYLOAD#*\"session_id\":\"}"
    [ "$rest" != "$PAYLOAD" ] || exit 0
    SID="${rest%%\"*}"
    case "$SID" in
        ''|*[!A-Za-z0-9_-]*) exit 0 ;;
    esac
    [ "${#SID}" -le 128 ] || exit 0

    umask 077
    mkdir -p "$STATUS" || exit 0
    safe_dir "$STATUS" || exit 0
    [ -d "$ASK" ] || mkdir -m 700 "$ASK" || exit 0
    safe_dir "$ASK" || exit 0
    chmod 700 "$ASK" || exit 0
    [ -d "$ASK/$MARKER_DIR" ] || mkdir -m 700 "$ASK/$MARKER_DIR" || exit 0
    safe_dir "$ASK/$MARKER_DIR" || exit 0
    [ -L "$ASK/$MARKER_DIR/$SID" ] && exit 0
    : > "$ASK/$MARKER_DIR/$SID"
    exit 0
fi

# ----------------------------------------------------------------------- ask --
[ "$MODE" = "ask" ] || exit 0

SECONDS_ALLOWED="${2:-}"
case "$SECONDS_ALLOWED" in
    ''|*[!0-9]*) exit 0 ;;
esac
# 1 s to 2 days. The installer passes the hook's timeout less 30 s.
[ "${#SECONDS_ALLOWED}" -le 6 ] && [ "$SECONDS_ALLOWED" -ge 1 ] && [ "$SECONDS_ALLOWED" -le 172800 ] || exit 0

read_payload
case "$PAYLOAD" in
    '{'*'}') ;;
    *) exit 0 ;;
esac
# The app reads at most 1 MiB of a request; a bigger one would only be ignored.
[ "${#PAYLOAD}" -le 900000 ] || exit 0

# No ask directory means the app has never run here, which is the "Orbweaver is
# not running" case: nothing to create and nothing to wait for. The app makes the
# directory itself when it starts, mode 700.
umask 077
safe_dir "$STATUS" || exit 0
safe_dir "$ASK" || exit 0
chmod 700 "$ASK" || exit 0

read_app || exit 0
alive "$APP_PID" || exit 0

ID=$(od -An -N16 -tx1 /dev/urandom 2>/dev/null | tr -d ' \n')
case "$ID" in
    *[!0-9a-f]*) exit 0 ;;
esac
[ "${#ID}" -eq 32 ] || exit 0

AT=$(date +%s 2>/dev/null)
case "$AT" in
    ''|*[!0-9]*) exit 0 ;;
esac
DEADLINE=$((AT + SECONDS_ALLOWED))

REQ="$ASK/$ID.req.json"
ANS="$ASK/$ID.ans"
TMP="$ASK/.$ID.req.json.tmp"

# A background subagent's request (CB-566): while this hook is held Claude Code shows no dialog for it,
# so the helper never holds one. It leaves the request for the app to keep as a card and exits at
# once; the terminal's own dialog is up without delay. The app, not this process, removes the file.
# Compact JSON, so the key is found as written; the app confirms it by parsing the payload.
DETACHED=""
case "$PAYLOAD" in
    *'"agent_id":"'*) DETACHED='"detached":true,' ;;
esac

printf '{"v":1,"id":"%s","pid":%s,"at":%s,"deadline":%s,%s"payload":%s}\n' \
    "$ID" "$$" "$AT" "$DEADLINE" "$DETACHED" "$PAYLOAD" > "$TMP" || exit 0
mv "$TMP" "$REQ" || exit 0
TMP=""
if [ -n "$DETACHED" ]; then
    REQ=""
    exit 0
fi

# How often to look at the app and the parent (10 s), how long an unchanged
# heartbeat is tolerated (30 s), how long to poll fast (60 s), and the grace
# period an absent app gets before the question is given up (600 s). Test seams, like
# ORBWEAVER_STATUS_ROOT: a test cannot wait out 30 s per case. Anything that is
# not a small positive integer is ignored.
timing() {
    case "$1" in
        ''|*[!0-9]*|0) printf '%s' "$2" ;;
        *) [ "${#1}" -le 4 ] && printf '%s' "$1" || printf '%s' "$2" ;;
    esac
}
CHECK_EVERY=$(timing "${ORBWEAVER_ASK_CHECK_SECONDS:-}" 10)
FROZEN_AFTER=$(timing "${ORBWEAVER_ASK_FROZEN_SECONDS:-}" 30)
FAST_FOR=$(timing "${ORBWEAVER_ASK_FAST_SECONDS:-}" 60)
GRACE_FOR=$(timing "${ORBWEAVER_ASK_GRACE_SECONDS:-}" 600)
GRACE_START=""

START=$SECONDS
PARENT="$PPID"
LAST_APP_LINE="$APP_LINE"
LAST_CHANGE=$SECONDS
NEXT_CHECK=$((SECONDS + CHECK_EVERY))

while :; do
    if [ -e "$ANS" ] || [ -L "$ANS" ]; then
        # Whatever is there is judged once and then we are done: a verdict is
        # either exactly ours or we print nothing.
        if safe_file "$ANS"; then
            L1=""
            L2=""
            { IFS= read -r L1; IFS= read -r L2; } < "$ANS"
            L1="${L1%$'\r'}"
            L2="${L2%$'\r'}"
            if [ "$L1" = "{\"v\":1,\"id\":\"$ID\",\"kind\":\"answer\"}" ]; then
                case "$L2" in
                    '{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"'*'}}}' | \
                    '{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny"'*'}}}')
                        printf '%s\n' "$L2" ;;
                esac
            fi
        fi
        exit 0
    fi

    ELAPSED=$((SECONDS - START))
    [ "$ELAPSED" -lt "$SECONDS_ALLOWED" ] || exit 0

    if [ "$SECONDS" -ge "$NEXT_CHECK" ]; then
        NEXT_CHECK=$((SECONDS + CHECK_EVERY))
        # Claude Code went away: nobody is left to read an answer.
        alive "$PARENT" || exit 0
        # Is there a live app right now? Its pid is alive AND its heartbeat has
        # changed lately: the app rewrites .app every 5 s, so an unchanged one
        # with a live pid is a pid something else has reused. Missing, dead and
        # frozen are the same thing here, and all three are what an update or a
        # relaunch looks like for a moment.
        LIVE=0
        if read_app && alive "$APP_PID"; then
            if [ "$APP_LINE" != "$LAST_APP_LINE" ]; then
                LAST_APP_LINE="$APP_LINE"
                LAST_CHANGE=$SECONDS
                LIVE=1
            elif [ $((SECONDS - LAST_CHANGE)) -lt "$FROZEN_AFTER" ]; then
                LIVE=1
            fi
        fi
        if [ "$LIVE" -eq 1 ]; then
            GRACE_START=""
        elif [ -z "$GRACE_START" ]; then
            GRACE_START=$SECONDS
        fi
    fi

    # One grace period per absence, cancelled by any live app, the same one or a
    # new one. Only a request that is already open gets it: the first check
    # above, before anything is written, has none.
    if [ -n "$GRACE_START" ] && [ $((SECONDS - GRACE_START)) -ge "$GRACE_FOR" ]; then
        exit 0
    fi

    # 250 ms for the first minute, when somebody is probably looking at the
    # question, then once a second for the hours after it.
    if [ $((SECONDS - START)) -lt "$FAST_FOR" ]; then
        sleep 0.25
    else
        sleep 1
    fi
done
