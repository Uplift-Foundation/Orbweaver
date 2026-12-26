#!/usr/bin/env bash
# Installs Orbweaver's account-look mod at user scope in every Claude Code
# config directory Orbweaver manages, or takes it out again (CB-597).
#
#   install-desktop-look.sh              # add, or refresh if it is stale
#   install-desktop-look.sh --uninstall  # remove it, everywhere it was added
#   install-desktop-look.sh --check-enabled  # only re-enable a mod whose entry went missing
#
# --check-enabled is what the app runs at every start (CB-597). It never
# refreshes: no marketplace call, no file comparison, nothing written by this
# script itself. Where the mod is installed and its enabledPlugins entry is
# missing it runs `claude plugin enable` and prints one line; an explicit false
# (the person's own `claude plugin disable`) and a directory without the mod
# are left alone, silently. A refresh at every start would itself be the
# remove-add-install that can race a live session's write-back; this mode is
# the cheap heal for that write-back, at the next start.
#
# Why user scope. A Claude Desktop that Orbweaver launches is handed the mod in
# its launch environment (CB-594), but one started from the Dock, a login item
# or a deep link is not, and a profile started that way is still the person's
# profile and should still look like it. The mod at user scope loads in every
# session that config directory runs, finds its own profile through Orbweaver's
# index.json, and stays out of the way of every session it does not belong to
# (a terminal session returns at once).
#
# Why a plugin install from a local marketplace, not a folder named in the
# config directory's settings.json. Both load (CB-597 stage 1 measured both).
# The settings route means writing an absolute path into an environment
# variable the person may set for themselves and keeping it right by hand;
# the install route goes through Claude Code's own commands, which exist on
# both platforms, and leaves the person's own plugins and settings alone. The
# marketplace is the mods/ folder that ships beside this script.
#
# Which directories. Only the ones Orbweaver already manages: ~/.claude when it
# exists, and the bare directory names under $HOME listed in Orbweaver's
# settings as claudeCodeProfileDirs. Nothing is discovered.
#
# Cheap to re-run. Every Orbweaver install and update runs this, and a config
# directory already holding this exact copy, from this marketplace folder, is
# left untouched without starting claude at all. Anything else is refreshed:
# the marketplace removed and added again (which also moves it when the app
# has moved) and the plugin installed.
#
# No claude binary is not a failure: one line says the mod was skipped, and
# profiles Orbweaver launches still get their look through the launch
# environment. This script never exits non-zero for the mod's sake, so a hook
# install is never reported failed because of it.
#
# Test seams. The three CB_ knobs are test-only, so they take the CB_ prefix
# and no legacy spelling; the settings directory is the app's own variable,
# read through ORBWEAVER_ then CLAUDE_BUDDY_ like every other:
#   CB_CLAUDE_BIN               the claude binary to run
#   CB_MOD_MARKETPLACE          the marketplace folder (holds .claude-plugin/marketplace.json)
#   CB_CLAUDE_CALL_SECONDS      how long one claude call may take (30)
#   ORBWEAVER_SETTINGS_DIR      where Orbweaver's settings.json is
set -uo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
MARKETPLACE_NAME="orbweaver"
PLUGIN_NAME="orbweaver-account-look"
PLUGIN_ID="$PLUGIN_NAME@$MARKETPLACE_NAME"

brand_env() { local n="ORBWEAVER_$1" l="CLAUDE_BUDDY_$1"; printf '%s' "${!n:-${!l:-}}"; }

UNINSTALL=0
CHECK_ENABLED=0
case "${1:-}" in
  "") ;;
  --uninstall) UNINSTALL=1 ;;
  --check-enabled) CHECK_ENABLED=1 ;;
  *) echo "unknown option: $1 (this takes --uninstall or --check-enabled and nothing else)" >&2; exit 2 ;;
esac

# The marketplace beside this script: Contents/Resources/mods in the app
# bundle, mods/ at the root of a checkout.
find_marketplace() {
    local override candidate
    override="${CB_MOD_MARKETPLACE:-}"
    if [[ -n "$override" ]]; then
        [[ -f "$override/.claude-plugin/marketplace.json" ]] && { printf '%s' "$override"; return 0; }
        return 1
    fi
    for candidate in "$HERE/mods" "$(dirname "$HERE")/mods"; do
        [[ -f "$candidate/.claude-plugin/marketplace.json" ]] && { (cd "$candidate" && pwd); return 0; }
    done
    return 1
}

# The claude binary. PATH first, then the places Claude Code's own installers
# put it, since the app runs this under launchd with a bare PATH.
find_claude() {
    local override candidate
    override="${CB_CLAUDE_BIN:-}"
    if [[ -n "$override" ]]; then
        [[ -x "$override" ]] && { printf '%s' "$override"; return 0; }
        return 1
    fi
    candidate="$(command -v claude 2>/dev/null)" && [[ -n "$candidate" ]] && { printf '%s' "$candidate"; return 0; }
    for candidate in "$HOME/.local/bin/claude" "$HOME/.claude/local/claude" /opt/homebrew/bin/claude /usr/local/bin/claude; do
        [[ -x "$candidate" ]] && { printf '%s' "$candidate"; return 0; }
    done
    return 1
}

# Orbweaver's listed profile directories, one per line, in the same way
# install-macos-hooks.sh reads them: the override alone when set, else the
# Orbweaver folder, then the pre-rename one.
listed_profiles() {
    local settings override
    override="$(brand_env SETTINGS_DIR)"
    if [[ -n "$override" ]]; then
        settings="$override/settings.json"
    else
        local support="$HOME/Library/Application Support"
        settings="$support/Orbweaver/settings.json"
        [[ -f "$settings" ]] || settings="$support/ClaudeBuddy/settings.json"
    fi
    [[ -f "$settings" ]] || return 0
    osascript -l JavaScript -e '
      ObjC.import("Foundation");
      function run(a) {
        const s = $.NSString.stringWithContentsOfFileEncodingError(a[0], $.NSUTF8StringEncoding, null);
        if (s.isNil()) return "";
        let parsed;
        try { parsed = JSON.parse(ObjC.unwrap(s)); } catch (e) { return ""; }
        const dirs = parsed.claudeCodeProfileDirs;
        if (!Array.isArray(dirs)) return "";
        return dirs.filter(function (d) { return typeof d === "string" && d.length > 0; }).join("\n");
      }' "$settings" 2>/dev/null || true
}

# The plugin's version, out of the shipped plugin.json.
shipped_version() {
    sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$1/$PLUGIN_NAME/.claude-plugin/plugin.json" | head -1
}

# Whether `config` already holds this exact copy from this marketplace folder:
# the marketplace recorded at this location, the plugin recorded installed, and
# the installed files the same as the shipped ones.
up_to_date() {
    local config="$1" marketplace="$2" version installed
    version="$(shipped_version "$marketplace")"
    installed="$config/plugins/cache/$MARKETPLACE_NAME/$PLUGIN_NAME/$version"
    grep -qF "\"installLocation\": \"$marketplace\"" "$config/plugins/known_marketplaces.json" 2>/dev/null || return 1
    grep -qF "\"$PLUGIN_ID\"" "$config/plugins/installed_plugins.json" 2>/dev/null || return 1
    diff -rq -x types "$marketplace/$PLUGIN_NAME/.claude-plugin" "$installed/.claude-plugin" >/dev/null 2>&1 || return 1
    diff -rq "$marketplace/$PLUGIN_NAME/hooks" "$installed/hooks" >/dev/null 2>&1 || return 1
}

# Whether `config` holds any trace of ours worth removing.
has_ours() {
    local config="$1"
    grep -qF "\"$PLUGIN_ID\"" "$config/plugins/installed_plugins.json" 2>/dev/null ||
        grep -qF "\"$MARKETPLACE_NAME\":" "$config/plugins/known_marketplaces.json" 2>/dev/null
}

# How long one claude call may take, in seconds. A claude that waits (an auth
# prompt, a stalled network) must never hold an install or the app's update:
# a call past this is killed and the directory skipped, said so in one line.
CALL_LIMIT="${CB_CLAUDE_CALL_SECONDS:-}"
[[ "$CALL_LIMIT" =~ ^[0-9]+$ && "$CALL_LIMIT" -gt 0 ]] || CALL_LIMIT=30

# Runs a command with output discarded, for at most CALL_LIMIT seconds. Exit
# 124 is a timeout, as coreutils' timeout says it; macOS has no timeout(1).
bounded() {
    "$@" >/dev/null 2>&1 &
    local pid=$! ticks=0
    while kill -0 "$pid" 2>/dev/null; do
        if (( ticks >= CALL_LIMIT * 10 )); then
            kill "$pid" 2>/dev/null; sleep 0.2; kill -9 "$pid" 2>/dev/null
            wait "$pid" 2>/dev/null
            return 124
        fi
        sleep 0.1; ticks=$((ticks + 1))
    done
    wait "$pid"
}

# Runs claude against one config directory: the default one with
# CLAUDE_CONFIG_DIR unset (setting it, even to ~/.claude, moves Claude Code's
# global config file), any other with it set.
claude_in() {
    local config="$1"; shift
    if [[ "$config" == "$HOME/.claude" ]]; then
        bounded env -u CLAUDE_CONFIG_DIR -u CLAUDE_CODE_PLUGIN_DIRS "$CLAUDE" "$@"
    else
        bounded env -u CLAUDE_CODE_PLUGIN_DIRS CLAUDE_CONFIG_DIR="$config" "$CLAUDE" "$@"
    fi
}

# Where `config` has our marketplace recorded now, or nothing.
recorded_location() {
    plutil -extract "$MARKETPLACE_NAME.installLocation" raw -o - "$1/plugins/known_marketplaces.json" 2>/dev/null || true
}

# Adds the marketplace at `from` and installs the plugin from it. Sets
# FAILURE to why it did not, "timed out" or "failed".
add_and_install() {
    local config="$1" from="$2" rc
    claude_in "$config" plugin marketplace add "$from"; rc=$?
    [[ $rc -eq 0 ]] && { claude_in "$config" plugin install "$PLUGIN_ID" --scope user; rc=$?; }
    [[ $rc -eq 0 ]] && return 0
    if [[ $rc -eq 124 ]]; then FAILURE="claude did not answer within ${CALL_LIMIT}s"; else FAILURE="claude refused it"; fi
    return 1
}

# Whether the plugin is enabled in `config`, read from that directory's user
# settings (settings.json, enabledPlugins), which is where `claude plugin
# enable` and `disable` write it at user scope: "true", "false" when it was
# turned off with `claude plugin disable`, or "missing" when there is no entry
# at all. `claude plugin list` reports a missing entry as disabled too, and a
# missing entry after an install is the CB-597 defect: a refresh writes true,
# so a missing one means something wrote that file back over it afterwards.
enabled_state() {
    local value
    value="$(plutil -extract "enabledPlugins.$PLUGIN_ID" raw -o - "$1/settings.json" 2>/dev/null)" || { echo missing; return 0; }
    case "$value" in true|false) echo "$value" ;; *) echo missing ;; esac
}

# After an install, a refresh, a put-back or an up-to-date check: a plugin
# that is installed but has no enabled entry is enabled, and one line says so.
# An explicit false is the person's own `claude plugin disable` and is left as
# it is, also said in one line. A failed enable is reported and never fails
# the run; the next install tries again.
ensure_enabled() {
    local config="$1" label="$2" rc
    case "$(enabled_state "$config")" in
      true) return 0 ;;
      false)
        echo "=== Desktop look mod: $label has the mod turned off in its plugins (claude plugin disable), left off"
        return 0 ;;
    esac
    claude_in "$config" plugin enable "$PLUGIN_ID" --scope user; rc=$?
    if [[ $rc -eq 0 ]]; then
        echo "=== Desktop look mod: $label had the mod installed but not enabled; enabled it"
    elif [[ $rc -eq 124 ]]; then
        echo "=== Desktop look mod: $label has the mod installed but not enabled, and claude did not answer within ${CALL_LIMIT}s to enable it; the next install tries again" >&2
    else
        echo "=== Desktop look mod: $label has the mod installed but not enabled, and claude refused to enable it; the next install tries again" >&2
    fi
}

# After a refresh or a put-back: removing the marketplace drops the entry and
# installing writes true (measured against the real CLI), so a deliberate
# false would come back on. `was` is the state read before the remove; an
# explicit false is put back with `claude plugin disable`, which is what
# writes false at user scope, and anything else goes to ensure_enabled.
settle_enabled() {
    local config="$1" label="$2" was="$3" rc
    if [[ "$was" != false ]]; then ensure_enabled "$config" "$label"; return 0; fi
    if [[ "$(enabled_state "$config")" != false ]]; then
        claude_in "$config" plugin disable "$PLUGIN_ID" --scope user; rc=$?
        if [[ $rc -ne 0 ]]; then
            local why="claude refused it"
            [[ $rc -eq 124 ]] && why="claude did not answer within ${CALL_LIMIT}s"
            echo "=== Desktop look mod: $label had the mod turned off, and turning it off again after the refresh failed ($why); it is on there now" >&2
            return 0
        fi
    fi
    echo "=== Desktop look mod: $label has the mod turned off in its plugins (claude plugin disable), left off"
}

# Refreshing never leaves a person worse off than before: removing the
# marketplace uninstalls the plugin with it, so if adding or installing the new
# copy then fails, the copy that was there is put back from where it was, and
# the line printed says which of those actually happened.
install_one() {
    local config="$1" label="$2" previous was
    if up_to_date "$config" "$MARKETPLACE"; then
        echo "=== Desktop look mod: $label up to date"
        ensure_enabled "$config" "$label"
        return 0
    fi
    previous="$(recorded_location "$config")"
    was="$(enabled_state "$config")"
    claude_in "$config" plugin marketplace remove "$MARKETPLACE_NAME"
    if add_and_install "$config" "$MARKETPLACE"; then
        echo "=== Desktop look mod: $label installed"
        settle_enabled "$config" "$label" "$was"
        return 0
    fi
    local why="$FAILURE"
    # Take out whatever half of the new copy went in, so a put-back starts clean.
    claude_in "$config" plugin marketplace remove "$MARKETPLACE_NAME"
    if [[ -z "$previous" ]]; then
        echo "=== Desktop look mod: $label could not be installed ($why); nothing else was changed" >&2
    elif add_and_install "$config" "$previous"; then
        echo "=== Desktop look mod: $label could not be refreshed ($why); the copy it had was put back" >&2
        settle_enabled "$config" "$label" "$was"
    else
        echo "=== Desktop look mod: $label could not be refreshed ($why), and the copy it had could not be put back: the mod is not installed there now; the next install tries again" >&2
    fi
}

# --check-enabled for one directory: only a mod installed here with no
# enabledPlugins entry is touched, through ensure_enabled.
check_enabled_one() {
    local config="$1" label="$2"
    grep -qF "\"$PLUGIN_ID\"" "$config/plugins/installed_plugins.json" 2>/dev/null || return 0
    [[ "$(enabled_state "$config")" == missing ]] || return 0
    ensure_enabled "$config" "$label"
}

uninstall_one() {
    local config="$1" label="$2"
    has_ours "$config" || return 0
    claude_in "$config" plugin uninstall "$PLUGIN_ID" --scope user
    claude_in "$config" plugin marketplace remove "$MARKETPLACE_NAME"
    echo "=== Desktop look mod: $label removed"
}

if ! CLAUDE="$(find_claude)"; then
    echo "=== Desktop look mod: no claude binary found, skipped (launched profiles still get their look)."
    exit 0
fi
if [[ $UNINSTALL -eq 0 && $CHECK_ENABLED -eq 0 ]] && ! MARKETPLACE="$(find_marketplace)"; then
    echo "=== Desktop look mod: the mod's marketplace is not beside this script, skipped."
    exit 0
fi

configs=()
labels=()
resolved_configs=()
if [[ -d "$HOME/.claude" ]]; then
    configs+=("$HOME/.claude"); labels+=("~/.claude"); resolved_configs+=("$(cd "$HOME/.claude" && pwd -P)")
fi
while IFS= read -r profile; do
    [[ -z "$profile" ]] && continue

    # A bare name under $HOME, as the hook installers take it; anything with a
    # slash, or a directory that is not there, is not one Orbweaver manages.
    [[ "$profile" == */* || "$profile" == "." || "$profile" == ".." ]] && continue
    [[ -d "$HOME/$profile" ]] || continue
    # Each directory once, compared by resolved path. ~/.claude is already
    # first when it exists, and Orbweaver's settings can list it as well (it
    # is the default account's directory), or a link to it: nothing
    # de-duplicated, so it was visited twice, and the second visit found the
    # files equal and printed "up to date" (CB-597).
    resolved="$(cd "$HOME/$profile" && pwd -P)"
    already=0
    for seen in "${resolved_configs[@]+"${resolved_configs[@]}"}"; do [[ "$seen" == "$resolved" ]] && already=1; done
    [[ $already -eq 1 ]] && continue
    configs+=("$HOME/$profile"); labels+=("~/$profile"); resolved_configs+=("$resolved")
done <<< "$(listed_profiles)"

for i in "${!configs[@]}"; do
    if [[ $CHECK_ENABLED -eq 1 ]]; then
        check_enabled_one "${configs[$i]}" "${labels[$i]}"
    elif [[ $UNINSTALL -eq 1 ]]; then
        uninstall_one "${configs[$i]}" "${labels[$i]}"
    else
        install_one "${configs[$i]}" "${labels[$i]}"
    fi
done
exit 0
