#!/usr/bin/env bash
# Installs the Orbweaver hook into Claude Code's macOS settings.
#
# The bash twin of tools/install-windows-hooks.ps1, and the reason it exists is
# the same: the hook is what makes orbs appear, and an app with no hook wired up
# doesn't error, it just sits there showing nothing. Hand-merging JSON into a
# settings.json that already holds your model, permissions and status line is
# both fiddly and easy to get wrong, so do it mechanically.
#
#   install-macos-hooks.sh              # install / repair
#   install-macos-hooks.sh --uninstall  # remove just our entries
#
# Extra Claude Code accounts — a second one run as
# `CLAUDE_CONFIG_DIR=~/.claude-work claude` — are separate settings.json files
# and invisible to the default wiring. Every directory name saved in the app's
# own settings ("Claude Code profiles" in the Settings window) is wired too, in
# addition to ~/.claude and never instead of it. That mirrors what
# install-windows-hooks.ps1 has always done; the two had drifted, and the macOS
# side was the half that silently left a second account unwired.
#
# Safe to re-run: it strips any existing entries of ours before adding fresh
# ones, so it converges rather than accumulating duplicates.
#
# "Ours" is either hook filename: OrbweaverHook.sh, or the ClaudeBuddyHook.sh
# every install before the rename wrote (CB-255). Stripping both in one pass is
# what moves an upgraded machine off the old script without a separate
# migration step, and what keeps a re-run convergent either way. The old
# ~/.claude/claude-buddy folder is deliberately left on disk: a Claude Code
# session already running read its hooks at start and keeps calling the old
# path until it is restarted. The folder gets a .superseded marker instead,
# which is what the app's LegacyHookCleanup reads to retire it 14 days later.
#
# Runs from either the repo (tools/install-macos-hooks.sh, hook script one level
# up) or from inside the installed app bundle (Contents/Resources, hook script
# right alongside), so the shipped .app can offer hook setup without the user
# needing a clone.

set -euo pipefail

UNINSTALL=0
UPGRADE=0
NO_PROFILES=0
EXTRA_PROFILES=()
HOOK_DIR="$HOME/.claude/orbweaver"
SETTINGS="$HOME/.claude/settings.json"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --uninstall) UNINSTALL=1; shift ;;
    # Add only the answer helper's entries (CB-560) to a settings file that
    # already invokes OrbweaverHook. What the app runs after an update; see the
    # block below the profile functions for its limits.
    --upgrade) UPGRADE=1; shift ;;
    --settings) SETTINGS="$2"; shift 2 ;;
    # One extra profile, explicitly. The saved list is used when this is absent.
    --profile-dir) EXTRA_PROFILES+=("$2"); shift 2 ;;
    # Don't recurse into the saved profiles. Set when this script re-invokes
    # itself for one of them, which is how each gets its own settings path
    # without the merge below having to loop.
    --no-profiles) NO_PROFILES=1; shift ;;
    --hook-dir) HOOK_DIR="$2"; shift 2 ;;
    -h|--help) sed -n '2,20p' "$0"; exit 0 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
done

# A settings file that is a symbolic link (a dotfiles folder, say) has to stay
# one: renaming a temp file over the link replaces the link and leaves its
# target unchanged (CB-561). So resolve the chain by hand, since stock macOS
# has no `readlink -f`, and write beside the real file, which also keeps the
# rename atomic on one filesystem.
resolve_link() {
  local p="$1" hops=0 t
  while [[ -L "$p" ]]; do
    hops=$((hops + 1))
    if [[ $hops -gt 40 ]]; then return 1; fi
    t="$(readlink "$p")"
    if [[ "$t" != /* ]]; then t="$(dirname "$p")/$t"; fi
    p="$t"
  done
  printf '%s' "$p"
}

# Before anything is written: a link that leads nowhere changes nothing. (--upgrade
# has its own rule for one: leave it alone, exit 0, record nothing.)
if [[ $UPGRADE -eq 0 ]] && { ! TARGET="$(resolve_link "$SETTINGS")" || { [[ -L "$SETTINGS" ]] && [[ ! -f "$TARGET" ]]; }; }; then
  echo "$SETTINGS is a symbolic link that does not lead to a file; nothing was changed." >&2
  exit 1
fi

HERE="$(cd "$(dirname "$0")" && pwd)"

# Alongside (installed app bundle) wins over one level up (repo checkout).
if [[ -f "$HERE/OrbweaverHook.sh" ]]; then
  SOURCE="$HERE/OrbweaverHook.sh"
elif [[ -f "$HERE/../OrbweaverHook.sh" ]]; then
  SOURCE="$HERE/../OrbweaverHook.sh"
else
  SOURCE=""
fi

# The answer helper's one pair of numbers (CB-560). The helper's own deadline, in
# seconds, and the hook timeout Claude Code is given, 30 s above it so the
# helper always ends first. 24 hours, so a question asked in the evening is
# still answerable in the morning. Every other place that writes them (the
# Windows installer, the three snippets) is held to this pair by a test.
ASK_SECONDS=86400
ASK_TIMEOUT=$((ASK_SECONDS + 30))

# The answer helper (CB-560) travels with the hook, from the same place.
if [[ -f "$HERE/OrbweaverAsk.sh" ]]; then
  ASK_SOURCE="$HERE/OrbweaverAsk.sh"
elif [[ -f "$HERE/../OrbweaverAsk.sh" ]]; then
  ASK_SOURCE="$HERE/../OrbweaverAsk.sh"
else
  ASK_SOURCE=""
fi

INSTALLED="$HOOK_DIR/OrbweaverHook.sh"
ASK_INSTALLED="$HOOK_DIR/OrbweaverAsk.sh"
# Where every install before the rename put the script: the sibling named
# claude-buddy, so a custom --hook-dir finds its own legacy twin.
LEGACY_HOOK_DIR="$(dirname "$HOOK_DIR")/claude-buddy"

# The app's environment overrides are ORBWEAVER_* since the rename, and the old
# CLAUDE_BUDDY_* spelling still works for a shell that exports it. A copy per
# script rather than a sourced file, because each script is installed on its own.
# CB-256: ORBWEAVER_<name>, falling back to the pre-rename CLAUDE_BUDDY_<name>.
brand_env() { local n="ORBWEAVER_$1" l="CLAUDE_BUDDY_$1"; printf '%s' "${!n:-${!l:-}}"; }

# The directory names saved in the app's own settings, one per line.
#
# Read with JXA for the reason the merge above uses it: a clean Mac has no jq,
# and /usr/bin/python3 is a stub that prompts to install the Command Line Tools.
# A missing or unreadable file is not an error — it just means no extra
# profiles, which is the common case.
#
# The path is the app's own settings directory, so ORBWEAVER_SETTINGS_DIR —
# which the app and install-hooks.sh both honour — moves it here too; without
# that a test instance pointed at a scratch directory wired the *real* saved
# list instead (CB-258). It does follow HOME when the variable is unset, which
# is why a scratch HOME needs its own copy of the file.
#
# A read that fails says so on stderr and carries on with no extra profiles,
# rather than the old `2>/dev/null`, which made "osascript could not read the
# list" indistinguishable from "nobody added a profile".
# With no override, Orbweaver's folder first, then the pre-rename ClaudeBuddy
# one: on upgrade day this runs before the new app has started and moved the
# folder, and reading only the new path then would quietly wire zero extra
# profiles. When ORBWEAVER_SETTINGS_DIR (or its old spelling) is set it is the
# only path read, so a test instance never falls through to the real list.
saved_profiles() {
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
      try { parsed = JSON.parse(ObjC.unwrap(s)); } catch (e) { throw new Error("settings.json is not valid JSON"); }
      const dirs = parsed.claudeCodeProfileDirs;
      if (!Array.isArray(dirs)) return "";
      return dirs.filter(function (d) { return typeof d === "string" && d.length > 0; }).join("\n");
    }' "$settings" || {
    echo "warning: could not read the saved profile list from $settings (exit $?); no extra profiles were wired." >&2
    return 1
  }
}


# --- --upgrade ----------------------------------------------------------------
#
# What the app runs at startup so a person who already has OrbweaverHook gets the
# answer helper (CB-560) without re-running "Install Hooks.command". A deliberate
# exception to HookFreshness's "never touches settings.json", so it is narrow:
#
#   - only a settings.json that already invokes OrbweaverHook (the current name):
#     never an unwired account, never a machine still on the pre-rename script;
#   - only our own entries are added, and every other byte of meaning in the file
#     is kept -- unlike an install, it does not strip and re-add the state hooks;
#   - a backup copy first (settings.json.orbweaver-pre-ask-backup), and the new
#     file is written to a temp file beside it and renamed over it;
#   - a file that does not parse is left exactly as it is;
#   - once per settings file, recorded by path in ask-upgraded.txt in Orbweaver's
#     own data directory. A person who removes the entries is not overruled at
#     the next launch, and a file that already has them is recorded too, so
#     removing them later from a file we never touched is respected as well.
if [[ $UPGRADE -eq 1 ]]; then
  if [[ $UNINSTALL -eq 1 ]]; then
    echo "--upgrade and --uninstall do not go together." >&2
    exit 2
  fi

  override="$(brand_env SETTINGS_DIR)"
  if [[ -n "$override" ]]; then
    DATA_DIR="$override"
  else
    DATA_DIR="$HOME/Library/Application Support/Orbweaver"
  fi
  RECORD="$DATA_DIR/ask-upgraded.txt"

  UPGRADE_JXA=$(cat <<'JAVASCRIPT'
ObjC.import('Foundation');

function readUtf8(path) {
  const s = $.NSString.stringWithContentsOfFileEncodingError(path, $.NSUTF8StringEncoding, null);
  return s.isNil() ? '' : ObjC.unwrap(s);
}

function commands(settings) {
  const out = [];
  const hooks = (settings && settings.hooks && typeof settings.hooks === 'object') ? settings.hooks : {};
  for (const name of Object.keys(hooks)) {
    for (const group of [].concat(hooks[name] || [])) {
      if (!group || typeof group !== 'object') continue;
      for (const h of [].concat(group.hooks || [])) {
        if (h && typeof h.command === 'string') out.push(h.command);
      }
    }
  }
  return out;
}

// argv: path, 'inspect' | 'add', askSeconds, askTimeout
function run(argv) {
  let settings;
  try {
    const raw = readUtf8(argv[0]).trim();
    settings = raw === '' ? {} : JSON.parse(raw);
  } catch (e) { return 'unparseable'; }
  if (settings === null || typeof settings !== 'object' || Array.isArray(settings)) return 'unparseable';

  const cmds = commands(settings);
  // Either name: a file still on the pre-rename hook is wired too, and gets the
  // same three new entries; the rest of it is not migrated here.
  const wired = cmds.some(function (c) {
    return c.indexOf('OrbweaverHook.') !== -1 || c.indexOf('ClaudeBuddyHook.') !== -1;
  });
  const hasAsk = cmds.some(function (c) { return c.indexOf('OrbweaverAsk.') !== -1; });
  if (!wired) return 'unwired';
  if (hasAsk) return 'has';
  if (argv[1] === 'inspect') return 'add';

  const askScript = '"$HOME/.claude/orbweaver/OrbweaverAsk.sh"';
  const hooks = settings.hooks;
  const add = function (event, command, timeout, matcher, async) {
    const group = { hooks: [{ type: 'command', command: command, timeout: timeout }] };
    if (async) { group.hooks[0].async = true; }
    if (matcher) { group.matcher = matcher; }
    hooks[event] = [].concat(hooks[event] || []).concat([group]);
  };
  add('PermissionRequest', 'bash ' + askScript + ' ask ' + argv[2], Number(argv[3]), '*');
  add('SessionStart', 'bash ' + askScript + ' hello', 10, null, true);
  add('UserPromptSubmit', 'bash ' + askScript + ' hello', 10, null, true);
    return JSON.stringify(settings, null, 2);
}
JAVASCRIPT
)

  record_file() {
    mkdir -p "$DATA_DIR"
    printf '%s\n' "$1" >> "$RECORD"
  }

  HELPER_COPIED=0
  upgrade_one() {
    local file="$1"
    [[ -f "$file" ]] || return 0
    if [[ -f "$RECORD" ]] && grep -Fxq -- "$file" "$RECORD"; then
      echo "Skipping $file: already handled."
      return 0
    fi

    # A settings.json that is a symlink (dotfiles kept in a repo): everything below
    # is done to the real file, so the link survives and stays the file Claude Code
    # reads. A link that cannot be resolved is left alone.
    local real="$file" before
    if [[ -L "$file" ]]; then
      real="$(readlink -f "$file" 2>/dev/null)" && [[ -f "$real" ]] || {
        echo "warning: could not resolve the link $file; left as it is." >&2
        return 0
      }
    fi
    before="$(cksum < "$real")"

    local verdict
    verdict=$(osascript -l JavaScript -e "$UPGRADE_JXA" "$real" inspect "$ASK_SECONDS" "$ASK_TIMEOUT" 2>/dev/null) || verdict="unparseable"
    case "$verdict" in
      unwired)
        echo "Skipping $file: it does not invoke OrbweaverHook."
        return 0 ;;
      unparseable)
        echo "warning: $file is not valid JSON; left exactly as it is." >&2
        return 0 ;;
      has)
        echo "$file already has the answer helper."
        record_file "$file"
        return 0 ;;
      add) ;;
      *)
        echo "warning: could not inspect $file; left as it is." >&2
        return 0 ;;
    esac

    if [[ -z "$ASK_SOURCE" ]]; then
      echo "warning: can't find OrbweaverAsk.sh next to $HERE; $file was not upgraded." >&2
      return 0
    fi
    if [[ $HELPER_COPIED -eq 0 ]]; then
      mkdir -p "$HOOK_DIR"
      cp "$ASK_SOURCE" "$ASK_INSTALLED"
      chmod +x "$ASK_INSTALLED"
      HELPER_COPIED=1
    fi

    local mode bak
    bak="$real.orbweaver-pre-ask-backup"
    UPGRADE_TMP="$(mktemp "$real.orbweaver-upgrade.XXXXXX")" || { echo "warning: could not write beside $file." >&2; return 0; }
    UPGRADE_BAK_TMP=""
    if ! osascript -l JavaScript -e "$UPGRADE_JXA" "$real" add "$ASK_SECONDS" "$ASK_TIMEOUT" > "$UPGRADE_TMP" 2>/dev/null \
       || ! osascript -l JavaScript -e "$UPGRADE_JXA" "$UPGRADE_TMP" inspect "$ASK_SECONDS" "$ASK_TIMEOUT" >/dev/null 2>&1 \
       || [[ "$(osascript -l JavaScript -e "$UPGRADE_JXA" "$UPGRADE_TMP" inspect "$ASK_SECONDS" "$ASK_TIMEOUT" 2>/dev/null)" != "has" ]]; then
      rm -f "$UPGRADE_TMP"
      echo "warning: the upgraded $file did not check out; left as it is." >&2
      return 0
    fi

    # Claude Code writes this file too. The backup is taken first and both it and
    # the file are compared with what was read at the start: a write between the
    # read and the backup shows in the backup, a write after the backup shows in
    # the file, and either way what was built is stale. Leave the file, remove the
    # new backup and the temp file, record nothing, and the next start tries again
    # from what is there now. The rename comes straight after the comparison.
    UPGRADE_BAK_TMP="$(mktemp "$bak.XXXXXX")" || { rm -f "$UPGRADE_TMP"; echo "warning: could not write beside $file." >&2; return 0; }
    cp -p "$real" "$UPGRADE_BAK_TMP"
    mode="$(stat -f %Lp "$real" 2>/dev/null || echo 600)"
    chmod "$mode" "$UPGRADE_TMP"
    if [[ "$(cksum < "$UPGRADE_BAK_TMP")" != "$before" || "$(cksum < "$real")" != "$before" ]]; then
      rm -f "$UPGRADE_TMP" "$UPGRADE_BAK_TMP"
      UPGRADE_TMP=""; UPGRADE_BAK_TMP=""
      echo "warning: $file changed while it was being upgraded; left as it is, will retry." >&2
      return 0
    fi

    mv "$UPGRADE_BAK_TMP" "$bak" && mv "$UPGRADE_TMP" "$real" || {
      rm -f "$UPGRADE_TMP" "$UPGRADE_BAK_TMP"
      UPGRADE_TMP=""; UPGRADE_BAK_TMP=""
      echo "warning: could not replace $file; left as it is." >&2
      return 0
    }
    UPGRADE_TMP=""; UPGRADE_BAK_TMP=""
    record_file "$file"
    echo "Added the answer helper's hooks to $file (backup: $bak)."
  }

  # A stop part-way (a signal, an error) leaves no temp file or half-made backup.
  UPGRADE_TMP=""
  UPGRADE_BAK_TMP=""
  trap 'rm -f ${UPGRADE_TMP:+"$UPGRADE_TMP"} ${UPGRADE_BAK_TMP:+"$UPGRADE_BAK_TMP"}' EXIT
  trap 'exit 143' TERM
  trap 'exit 130' INT HUP

  upgrade_one "$SETTINGS"

  if [[ $NO_PROFILES -eq 0 ]]; then
    profiles=()
    if [[ ${#EXTRA_PROFILES[@]} -gt 0 ]]; then
      profiles=("${EXTRA_PROFILES[@]}")
    else
      saved=$(saved_profiles) || LIST_UNREADABLE=1
      while IFS= read -r line; do
        [[ -n "$line" ]] && profiles+=("$line")
      done <<< "$saved"
    fi
    for profile in "${profiles[@]+"${profiles[@]}"}"; do
      if [[ "$profile" == */* ]]; then
        echo "Skipping profile '$profile': expected a directory name under \$HOME, not a path." >&2
        continue
      fi
      upgrade_one "$HOME/$profile/settings.json"
    done
  fi

  [[ ${LIST_UNREADABLE:-0} -eq 1 ]] && exit 3
  exit 0
fi

if [[ $UNINSTALL -eq 0 ]]; then
  if [[ -z "$SOURCE" ]]; then
    echo "Can't find OrbweaverHook.sh next to $HERE or one level up." >&2
    exit 1
  fi
  mkdir -p "$HOOK_DIR"
  cp "$SOURCE" "$INSTALLED"
  chmod +x "$INSTALLED"
  echo "Hook installed: $INSTALLED"

  # No helper beside the hook means no PermissionRequest entry below: wiring a
  # command at a file that is not there makes Claude Code log an error on every
  # permission prompt.
  if [[ -n "$ASK_SOURCE" ]]; then
    cp "$ASK_SOURCE" "$ASK_INSTALLED"
    chmod +x "$ASK_INSTALLED"
    echo "Answer helper installed: $ASK_INSTALLED"
  else
    echo "warning: can't find OrbweaverAsk.sh next to $HERE or one level up; questions will not be answerable from Orbweaver." >&2
  fi

  # Mark, never delete, and only when absent: refreshing the mtime on every
  # re-run (the Settings window reapplies hooks on every colour toggle) would
  # keep the 14-day clock from ever running out. Only where the legacy folder
  # exists, so a fresh machine never grows one.
  if [[ -d "$LEGACY_HOOK_DIR" && ! -e "$LEGACY_HOOK_DIR/.superseded" ]]; then
    : > "$LEGACY_HOOK_DIR/.superseded"
    echo "Marked $LEGACY_HOOK_DIR as superseded; Orbweaver retires it once nothing calls it."
  fi
fi

# The orbweaver-team skill (CB-291), into this account's own skills folder.
# Done per settings file, here, so each extra profile this script re-invokes
# itself for gets its copy by the same path the default account does. It is its
# own script because this one needs osascript and can only run on a Mac, and that
# copy is worth being able to test everywhere. A failure to find the skill is a
# warning, not an error: the hooks are what this script is for.
SKILL_INSTALLER="$HERE/install-skill.sh"
[[ -f "$SKILL_INSTALLER" ]] || SKILL_INSTALLER="$HERE/../tools/install-skill.sh"
if [[ -f "$SKILL_INSTALLER" ]]; then
  skill_mode=()
  [[ $UNINSTALL -eq 1 ]] && skill_mode=(--uninstall)
  bash "$SKILL_INSTALLER" --settings "$SETTINGS" "${skill_mode[@]+"${skill_mode[@]}"}" \
    || echo "warning: the orbweaver-team skill was not installed for $(dirname "$SETTINGS")." >&2
else
  echo "warning: can't find install-skill.sh next to $HERE; the team skill was not installed." >&2
fi

if [[ ! -f "$SETTINGS" ]]; then
  # An absent settings file is normal on a fresh install; start one rather than
  # refusing, but never invent anything beyond the hooks themselves.
  mkdir -p "$(dirname "$SETTINGS")"
  printf '{}' > "$SETTINGS"
  echo "Created $SETTINGS"
fi

BACKUP="$SETTINGS.orbweaver-backup"
cp "$SETTINGS" "$BACKUP"
echo "Backed up settings to $BACKUP"

# The JSON surgery runs in JavaScript for Automation. Stock macOS has no
# guaranteed jq (only 15+ ships one) and /usr/bin/python3 is a stub that
# prompts to install the Command Line Tools, but osascript has been present
# since 10.10 and brings a real JSON parser with it — so this works on a clean
# machine with nothing installed, which is the case that matters for an
# installer. Foundation is imported for the file read so UTF-8 is decoded
# exactly rather than through osascript's text coercion.
JXA=$(cat <<'JAVASCRIPT'
ObjC.import('Foundation');

function readUtf8(path) {
  const s = $.NSString.stringWithContentsOfFileEncodingError(path, $.NSUTF8StringEncoding, null);
  return s.isNil() ? '' : ObjC.unwrap(s);
}

function run(argv) {
  const settingsPath = argv[0];
  const uninstall = argv[1] === 'uninstall';
  const wireAsk = argv[2] === 'ask';
  const askSeconds = argv[3];
  const askTimeout = Number(argv[4]);
  // The literal string $HOME, not this shell's expansion of it: hook commands
  // run through a shell, so keeping it unexpanded makes settings.json portable
  // across machines and usernames. This matches claude-hooks-snippet-macos.json.
  const script = '"$HOME/.claude/orbweaver/OrbweaverHook.sh"';
  const askScript = '"$HOME/.claude/orbweaver/OrbweaverAsk.sh"';

  const raw = readUtf8(settingsPath).trim();
  const settings = raw === '' ? {} : JSON.parse(raw);

  let hooks = (settings.hooks && typeof settings.hooks === 'object') ? settings.hooks : {};

  // Which Claude Code events drive which orb state. Notification carries a
  // matcher because only some notifications mean "Claude needs you"; the rest
  // would turn every orb amber, which would make amber meaningless.
  const wanted = [
    { event: 'SessionStart',     matcher: null,                  state: 'idle' },
    { event: 'UserPromptSubmit', matcher: null,                  state: 'generating' },
    { event: 'PreToolUse',       matcher: '.*',                  state: 'generating' },
    { event: 'Stop',             matcher: null,                  state: 'idle' },
    { event: 'SessionEnd',       matcher: null,                  state: 'ended' },
    { event: 'Notification',     matcher: 'permission_prompt',    state: 'waiting' },
    { event: 'Notification',     matcher: 'elicitation_dialog',   state: 'waiting' },
    { event: 'Notification',     matcher: 'elicitation_complete', state: 'generating' }
  ];

  // Strip our own entries wherever they appear, so re-running repairs rather
  // than duplicating and --uninstall leaves other tools' hooks untouched.
  // Either filename is ours, so the pre-rename ClaudeBuddyHook.sh entries go
  // in the same pass: that is the whole of the re-wire on an upgraded machine.
  for (const name of Object.keys(hooks)) {
    const groups = [].concat(hooks[name] || []);
    const kept = [];

    for (const group of groups) {
      if (!group || typeof group !== 'object') continue;
      const inner = [].concat(group.hooks || []).filter(function (h) {
        return h && typeof h.command === 'string' &&
               h.command.indexOf('ClaudeBuddyHook.') === -1 &&
               h.command.indexOf('OrbweaverHook.') === -1 &&
               h.command.indexOf('OrbweaverAsk.') === -1;
      });
      if (inner.length > 0) { group.hooks = inner; kept.push(group); }
    }

    if (kept.length > 0) { hooks[name] = kept; } else { delete hooks[name]; }
  }

  if (!uninstall) {
    for (const entry of wanted) {
      const group = { hooks: [{ type: 'command', command: 'bash ' + script + ' ' + entry.state }] };
      if (entry.matcher) { group.matcher = entry.matcher; }
      hooks[entry.event] = [].concat(hooks[entry.event] || []).concat([group]);
    }
  }

  // The answer helper (CB-560), Claude Code only: this installer is the only
  // one that writes it, and the Codex and Grok installers never mention it.
  // PermissionRequest is the hook whose stdout is a decision, so it carries the
  // deadline and a hook timeout 30 s above it; the helper always ends itself
  // first. The two "hello" entries tell the app this session has it; they are
  // async so they never slow a prompt.
  if (!uninstall && wireAsk) {
    const add = function (event, command, timeout, matcher, async) {
      const group = { hooks: [{ type: 'command', command: command, timeout: timeout }] };
      if (async) { group.hooks[0].async = true; }
      if (matcher) { group.matcher = matcher; }
      hooks[event] = [].concat(hooks[event] || []).concat([group]);
    };
    add('PermissionRequest', 'bash ' + askScript + ' ask ' + askSeconds, askTimeout, '*');
    add('SessionStart', 'bash ' + askScript + ' hello', 10, null, true);
    add('UserPromptSubmit', 'bash ' + askScript + ' hello', 10, null, true);
      }

  settings.hooks = hooks;
  // An empty hooks object is noise in a settings file; drop the key entirely.
  if (Object.keys(settings.hooks).length === 0) { delete settings.hooks; }

  return JSON.stringify(settings, null, 2);
}
JAVASCRIPT
)

MODE=$([[ $UNINSTALL -eq 1 ]] && echo uninstall || echo install)
# Whether to wire the answer helper (CB-560), then its deadline and hook timeout.
WIRE_ASK=$([[ -f "$ASK_INSTALLED" ]] && echo ask || echo noask)

# Write via a temp file and mv, so an interrupted run can't leave a truncated
# settings.json behind — losing the user's model and permissions to a failed
# hook install would be a bad trade.
TMP="$(mktemp "$(dirname "$TARGET")/.orbweaver-settings.XXXXXX")"
trap 'rm -f "$TMP"' EXIT

# No BOM and no trailing newline games: System.Text.Json, which both Claude Code
# and this app use, rejects a leading BOM as an invalid start of value.
osascript -l JavaScript -e "$JXA" "$TARGET" "$MODE" "$WIRE_ASK" "$ASK_SECONDS" "$ASK_TIMEOUT" > "$TMP"

# Refuse to install anything that isn't valid JSON — better to keep the old file.
if ! osascript -l JavaScript -e 'ObjC.import("Foundation"); function run(a){ JSON.parse(ObjC.unwrap($.NSString.stringWithContentsOfFileEncodingError(a[0], $.NSUTF8StringEncoding, null))); return "ok" }' "$TMP" >/dev/null 2>&1; then
  echo "Refusing to write: generated settings.json did not parse. Left $SETTINGS untouched." >&2
  echo "Your backup is at $BACKUP" >&2
  exit 1
fi

mv "$TMP" "$TARGET"
trap - EXIT

if [[ $UNINSTALL -eq 1 ]]; then
  echo "Removed Orbweaver hooks from $SETTINGS."
  echo "The installed hook script was left in place; delete $HOOK_DIR (and $LEGACY_HOOK_DIR, if present) if you want it gone."
else
  if [[ "$WIRE_ASK" == ask ]]; then
    echo "Wired 11 hook entries into $SETTINGS (8 state hooks, 3 answer-helper hooks)"
  else
    echo "Wired 8 hook entries into $SETTINGS"
  fi
  echo
  echo "Restart any running Claude Code sessions — hooks are read at session start,"
  echo "so existing sessions will not produce orbs until they are restarted."
fi

# --- extra accounts -----------------------------------------------------------

LIST_UNREADABLE=0

if [[ $NO_PROFILES -eq 0 ]]; then
  profiles=()
  if [[ ${#EXTRA_PROFILES[@]} -gt 0 ]]; then
    profiles=("${EXTRA_PROFILES[@]}")
  else
    # Captured rather than read through process substitution, which would
    # throw the function's exit status away.
    saved=$(saved_profiles) || LIST_UNREADABLE=1
    while IFS= read -r line; do
      [[ -n "$line" ]] && profiles+=("$line")
    done <<< "$saved"
  fi

  for profile in "${profiles[@]+"${profiles[@]}"}"; do
    # A bare name under $HOME, the same shape the Settings window stores and
    # the Windows installer expects. Anything with a slash in it is refused
    # rather than resolved: CLAUDE_CONFIG_DIR pointing outside $HOME is a
    # different feature, and guessing at it would write hooks somewhere the
    # user did not ask for.
    if [[ "$profile" == */* ]]; then
      echo "Skipping profile '$profile': expected a directory name under \$HOME, not a path." >&2
      continue
    fi

    echo
    echo "--- profile: $profile"

    # Built as an array rather than with ${UNINSTALL:+--uninstall}, which is
    # wrong here and was: UNINSTALL is 0 or 1, and "0" is a non-empty string,
    # so :+ expanded it every time and an *install* quietly unwired every extra
    # profile it was supposed to be wiring. Caught only because the test looked
    # at the resulting file rather than at the exit code.
    mode=()
    [[ $UNINSTALL -eq 1 ]] && mode=(--uninstall)

    # Re-invoked rather than looped internally, so each profile takes exactly
    # the same path through the merge as the default one — including the
    # backup, the JSON validation and the refusal to write anything that did
    # not parse. A loop would have been a second, less-tested code path.
    "$0" "${mode[@]+"${mode[@]}"}" --no-profiles \
         --settings "$HOME/$profile/settings.json" \
         --hook-dir "$HOOK_DIR"
  done
fi

# Exit 3 means "the saved profile list could not be read": the default profile was
# still wired, but any extra ones were not, and the app turns that code into a
# message of its own (HookInstaller.SavedListUnreadableExit). Exit 0 here used to
# make an unreadable list indistinguishable from an empty one (CB-258).
if [[ $LIST_UNREADABLE -eq 1 ]]; then
  exit 3
fi
