#!/usr/bin/env python3
"""Check the host is set up the way the bug-fix org needs (CB-455, phase 0 facts).

    python3 host/check_host.py [--config ~/.config/orbweaver-bugfix/warden.json]

Read-only: it signs in to Paperclip (a login, no writes) and reads the
experimental instance settings, reads the service plist and warden.json, and
prints one line per problem. Exit 0 only when there are none. The checks
themselves are pure functions, tested without Paperclip.

Facts it pins, each measured on the mini by QA in phase 0:
  * git_worktree only works with enableIsolatedWorkspaces and
    enableWorktreeRunExecution on; enableIsolatedWorkspacesByDefault stays off.
  * the service plist sets GIT_CONFIG_GLOBAL to the empty file, or the managed
    git clone fails under the sandbox profile.
  * warden.json carries what the warden needs.
  * the stand-ins in ~/.paperclip/tools/bin match the repo's (CB-494): a
    deployed copy that drifted, or was never installed, is a problem, since
    the dotnet one is what keeps the mini responsive.
"""
import argparse
import filecmp
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_CONFIG = os.path.expanduser("~/.config/orbweaver-bugfix/warden.json")
DEFAULT_PLIST = os.path.expanduser("~/Library/LaunchAgents/ing.paperclip.paperclipai.plist")
DEFAULT_GITCONFIG = os.path.expanduser("~/.paperclip/instances/default/gitconfig")
DEFAULT_TOOLS_BIN = os.path.expanduser("~/.paperclip/tools/bin")
SHIMS_DIR = os.path.join(HERE, "..", "paperclip", "bugfix-org", "host", "shims")
SHIMS = ("gh", "git", "bugfix-token.bash", "dotnet", "ow-remote")
REQUIRED_CONFIG = ("company_id", "paperclip_login", "spool")


def flag_problems(experimental):
    out = []
    for k in ("enableIsolatedWorkspaces", "enableWorktreeRunExecution"):
        if experimental.get(k) is not True:
            out.append(f"instance flag {k} is not on (git_worktree will not run)")
    if experimental.get("enableIsolatedWorkspacesByDefault") is True:
        out.append("enableIsolatedWorkspacesByDefault is on; it must stay off")
    return out


def plist_problems(text, gitconfig_path):
    m = re.search(r"<key>GIT_CONFIG_GLOBAL</key>\s*<string>([^<]*)</string>", text)
    if not m:
        return ["service plist does not set GIT_CONFIG_GLOBAL"]
    if m.group(1) != gitconfig_path:
        return [f"GIT_CONFIG_GLOBAL is {m.group(1)}, expected {gitconfig_path}"]
    return []


def gitconfig_problems(path):
    if not os.path.exists(path):
        return [f"{path} does not exist"]
    if os.path.getsize(path) != 0:
        return [f"{path} is not empty"]
    return []


def shim_problems(shims_dir, tools_bin):
    out = []
    for name in SHIMS:
        deployed = os.path.join(tools_bin, name)
        if not os.path.isfile(deployed):
            out.append(f"{deployed} is not installed (bug-fix org README, step 5)")
        elif not filecmp.cmp(os.path.join(shims_dir, name), deployed, shallow=False):
            out.append(f"{deployed} differs from the repo's {name}; reinstall it (bug-fix org README, step 5)")
    return out


def config_problems(cfg):
    out = [f"warden.json lacks {k}" for k in REQUIRED_CONFIG if not cfg.get(k)]
    for k in ("token_ceiling", "max_runs_per_day"):
        if k in cfg and not (isinstance(cfg[k], int) and cfg[k] > 0):
            out.append(f"{k} must be a positive integer")
    return out


SECOND_ORG_REQUIRED = ("branch_prefix", "qa_prefix", "routine_id")


def org_key_problems(cfg):
    """warden.json's optional keys, by the warden's own validator."""
    sys.path.insert(0, HERE)
    import warden
    try:
        warden.org_keys_problem(cfg)
    except ValueError as e:
        return [str(e)]
    return []


def warden_keys(name):
    sys.path.insert(0, HERE)
    import warden
    return getattr(warden, name)


def second_org_problems(cfg, primary, default_dir):
    """What a second org's warden.json (`primary: false`) must carry (CB-573).
    A missing `other_org_prefixes` would make it audit the first org's merges;
    a `deploy_lock_dir` that is not the first org's `dir` would let a deploy
    run beside its tick; the same company_id would make two wardens act on one
    company. `primary` is the first org's warden.json ({} when unreadable)."""
    if cfg.get("primary", True) is not False:
        return []
    out = [f"warden.json lacks {k} (a second org's warden needs it)" for k in SECOND_ORG_REQUIRED if not cfg.get(k)]
    if not (isinstance(cfg.get("other_org_prefixes"), list) and cfg.get("other_org_prefixes")):
        out.append("warden.json lacks other_org_prefixes: it would audit the other org's merges")
    if not cfg.get("medic_config_dirs"):
        out.append("warden.json lacks medic_config_dirs: the medic would fall back to the default account")
    # Without its own dir and spool the warden would use the first org's
    # defaults and overwrite its state.json and requests. The warden does not
    # expand ~ in these two, so only an absolute path is what it will use.
    first_spool = primary.get("spool")
    for key, theirs in (("dir", primary.get("dir") or default_dir), ("spool", first_spool)):
        v = cfg.get(key)
        if not isinstance(v, str) or not os.path.isabs(v):
            out.append(f"{key} must be set to an absolute path of this org's own (the warden does not expand ~)")
        elif theirs and os.path.normpath(v) == os.path.normpath(os.path.expanduser(theirs)):
            out.append(f"{key} is the first org's ({v}): the two wardens would share it")
    for k in warden_keys("SECOND_ORG_EXPLICIT"):
        if cfg.get(k) is None:
            out.append(f"warden.json lacks {k}: the default is the bug org's")
    if cfg.get("warden_label") == warden_keys("BUG_WARDEN_LABEL"):
        out.append("warden_label is the bug warden's: the feature medic would restart the bug warden")
    app = os.path.expanduser(cfg.get("app_dir") or "")
    if not app or not os.path.isfile(os.path.join(app, "app.pem")):
        out.append("app_dir is not set or holds no app.pem: this org cannot mint a token")
    first_dir = os.path.expanduser(primary.get("dir") or default_dir)
    if os.path.normpath(os.path.expanduser(cfg.get("deploy_lock_dir") or "")) != os.path.normpath(first_dir):
        out.append(f"deploy_lock_dir must be the first org's dir ({first_dir}), or a deploy can run beside a tick")
    if not primary:
        out.append("the first org's warden.json could not be read, so company_id and the lock folder are unchecked")
    elif cfg.get("company_id") and cfg.get("company_id") == primary.get("company_id"):
        out.append("company_id is the first org's company")
    return out


def main(argv=None):
    p = argparse.ArgumentParser()
    p.add_argument("--config", default=DEFAULT_CONFIG)
    p.add_argument("--primary-config", default=DEFAULT_CONFIG,
                   help="the first org's warden.json, read when --config is a second org's")
    p.add_argument("--plist", default=DEFAULT_PLIST)
    p.add_argument("--gitconfig", default=DEFAULT_GITCONFIG)
    p.add_argument("--tools-bin", default=DEFAULT_TOOLS_BIN)
    a = p.parse_args(argv)
    problems = []
    try:
        cfg = json.load(open(a.config))
    except (OSError, ValueError) as e:
        cfg = {}
        problems.append(f"cannot read {a.config}: {type(e).__name__}")
    problems += config_problems(cfg) if cfg else []
    if cfg:
        problems += org_key_problems(cfg)
        if cfg.get("primary", True) is False:
            try:
                first = json.load(open(a.primary_config))
            except (OSError, ValueError):
                first = {}
            problems += second_org_problems(cfg, first, os.path.expanduser("~/.config/orbweaver-bugfix"))
    problems += gitconfig_problems(a.gitconfig)
    problems += shim_problems(SHIMS_DIR, a.tools_bin)
    try:
        problems += plist_problems(open(a.plist).read(), a.gitconfig)
    except OSError:
        problems.append(f"cannot read {a.plist}")
    if cfg.get("paperclip_login"):
        sys.path.insert(0, HERE)
        import warden
        try:
            pc = warden.PaperclipHttp(cfg["paperclip_login"], cfg.get("company_id", ""))
            problems += flag_problems(pc.call("GET", "/api/instance/settings/experimental") or {})
        except Exception as e:  # network, auth, shape: all mean "could not check"
            problems.append(f"could not read Paperclip's instance flags: {type(e).__name__}")
    for pr in problems:
        print("PROBLEM:", pr)
    if not problems:
        print("host ok")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
