#!/usr/bin/env python3
"""Deploy the bug-fix org's host code on the Mac mini, and say when it is behind (CB-499).

    python3 host/deploy.py [--dry-run] [--wait-seconds 600] [--dir ~/.config/orbweaver-bugfix]

Run by the lead, on the mini, from the warden's own checkout (the detached
`~/Source/orbweaver-warden`). Nothing runs this on a merge: the org merges
`host/` changes itself, and an auto-deploy would let it replace its own guard.
So the procedure is a script a person runs, and the warden's tick says when
there is something to run it for (DeployWatch below).

What it does, in order, stopping at the first failure:
  1. fetch origin develop; print `git log` and a diffstat of host/ and the
     shims folder since the deployed sha (HEAD of this checkout);
  2. take the exclusive deploy.lock (host/ticklock.py; every tick holds it
     shared while it runs and skips its cycle when it cannot), then wait,
     bounded, for any tick that predates the lock to finish, so no tick ever
     reads a half-moved checkout; the lock is held until the end, and
     released on every path;
  3. check develop out, detached;
  4. install every shim the bug-fix org README lists (dotnet under the heavy
     lock) and cmp each against the repo's copy;
  5. run host/check_host.py; a PROBLEM line fails the deploy, loudly;
  6. log `DEPLOYED <sha>` to warden.log. The deployed sha is the checkout's
     HEAD, which the warden reads; nothing else records it.

If anything fails after the checkout (an install, a cmp, check_host) the
checkout goes back to the sha it started on and its shims are reinstalled under
the same lock: `DEPLOY FAILED ... rolled back to <sha>`. A rollback that itself
fails says `ROLLBACK FAILED` and names the state the machine may be in.

`--dry-run` prints the plan and changes nothing (it does fetch, which only
updates the remote-tracking ref). Git, lockf, the process table and the clock
are seams (`Seams`), so the tests never touch a real machine.
"""
import argparse
import datetime as dt
import filecmp
import json
import os
import re
import shlex
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import check_host  # noqa: E402  (its SHIMS list is the one source of what gets installed)
import ticklock  # noqa: E402
import warden as W  # noqa: E402  (DEFAULT_DIR: the state dir the warden reads)

REPO_DIR = os.path.dirname(HERE)
DEFAULT_TOOLS_BIN = check_host.DEFAULT_TOOLS_BIN
HEAVY_LOCK = os.path.expanduser("~/.paperclip/instances/default/heavy-dotnet.lock")
LOCKF = "/usr/bin/lockf"
# What a deploy is for: the paths whose change means the mini is running old code.
WATCHED_PATHS = ("host", "paperclip/bugfix-org/host/shims")
SHIMS_DIR = "paperclip/bugfix-org/host/shims"
# The tick scripts launchd starts, and the one argument each gets; a deploy
# waits for these to be gone. (The machines remote and runner jobs run from
# their own checkout on the mini, which this script does not touch.)
TICKS = {"host/warden.py": "run-once", "host/medic.py": "check", "host/pool_usage.py": "run-once"}
DEPLOY_SOURCE = "orbweaver-deploy-pending"
# README setup step 5: gh and git and ow-remote are 0755, the token reader is
# sourced and so 0644, and dotnet is swapped under the heavy lock.
SHIM_MODES = {"gh": "0755", "git": "0755", "bugfix-token.bash": "0644", "ow-remote": "0755", "dotnet": "0755"}
LOCKED = ("dotnet",)


# ------------------------------------------------------------------- pure

def cb_keys(subjects):
    """The CB-nnn keys named in commit subjects, in numeric order, once each."""
    keys = {int(m) for s in subjects for m in re.findall(r"\bCB-(\d+)\b", s)}
    return [f"CB-{n}" for n in sorted(keys)]


def parse_log(text):
    """`%H<TAB>%s` lines -> [(sha, subject)]."""
    rows = []
    for line in text.splitlines():
        sha, _, subject = line.partition("\t")
        if sha.strip():
            rows.append((sha.strip(), subject.strip()))
    return rows


def pending_line(commits, since):
    keys = cb_keys([s for _, s in commits])
    return f"DEPLOY PENDING: {len(commits)} commit(s) since {since}: {', '.join(keys) or 'no CB key named'}"


def install_plan(repo, tools_bin, lock=HEAVY_LOCK):
    """One step per shim in check_host.SHIMS: {name, src, dst, mode, cmd}."""
    steps = []
    for name in check_host.SHIMS:
        src = os.path.join(repo, SHIMS_DIR, name)
        dst = os.path.join(tools_bin, name)
        cmd = ["install", "-m", SHIM_MODES[name], src, dst]
        if name in LOCKED:
            cmd = [LOCKF, "-k", lock] + cmd
        steps.append({"name": name, "src": src, "dst": dst, "mode": SHIM_MODES[name], "cmd": cmd})
    return steps


def state_dir(config=None):
    """The warden's state dir: `dir` from warden.json the way warden and medic
    read it, else warden.DEFAULT_DIR. An unreadable config is the default."""
    path = config or os.path.join(W.DEFAULT_DIR, "warden.json")
    try:
        with open(path) as f:
            return os.path.expanduser(json.load(f).get("dir") or W.DEFAULT_DIR)
    except (OSError, ValueError, AttributeError):
        return W.DEFAULT_DIR


def ticks_in(ps_text, own_pid, repo):
    """Real ticks in `ps -axo pid=,ppid=,args=`: argv is exactly
    [python, <repo>/host/<script>, <its one argument>]. A shell wrapper, ssh,
    grep or editor that merely mentions the text does not match. This process
    and its ancestors are never ticks."""
    rows, parent = [], {}
    for line in ps_text.splitlines():
        parts = line.split(None, 2)
        if len(parts) == 3 and parts[0].isdigit() and parts[1].isdigit():
            rows.append((parts[0], parts[2]))
            parent[parts[0]] = parts[1]
    skip, pid = set(), str(own_pid)
    while pid and pid not in skip:
        skip.add(pid)
        pid = parent.get(pid, "")
    want = {os.path.normpath(os.path.join(repo, k)): v for k, v in TICKS.items()}
    out = []
    for pid, args in rows:
        try:
            # ps prints args unescaped, so a backslash is a literal one (a Windows
            # path in the tests); doubled, shlex keeps it instead of eating it.
            argv = shlex.split(args.replace("\\", "\\\\"))
        except ValueError:
            continue
        if (pid not in skip and len(argv) == 3 and os.path.basename(argv[0]).lower().startswith("python")
                and want.get(os.path.normpath(argv[1])) == argv[2]):
            out.append(f"{pid} {args}")
    return out


# ------------------------------------------------------------------- seams

class Seams:
    """Everything that touches the machine. Tests pass a fake with the same methods."""

    def __init__(self, repo=REPO_DIR):
        self.repo = repo

    def git(self, *args):
        env = dict(os.environ, GIT_TERMINAL_PROMPT="0")
        return subprocess.run(["git", "-C", self.repo, *args], capture_output=True, text=True,
                              check=True, timeout=120, env=env).stdout

    def run(self, cmd):
        """(returncode, combined output) of a command; never raises on a bad exit."""
        p = subprocess.run(cmd, capture_output=True, text=True, timeout=600)
        return p.returncode, (p.stdout or "") + (p.stderr or "")

    def ps(self):
        return subprocess.run(["ps", "-axo", "pid=,ppid=,args="], capture_output=True, text=True,
                              check=True, timeout=30).stdout

    def try_lock(self, d):
        return ticklock.try_lock(d, exclusive=True)

    def unlock(self, f):
        ticklock.release(f)

    def sleep(self, s):
        time.sleep(s)

    def now(self):
        return time.time()

    def pid(self):
        return os.getpid()


class DeployError(Exception):
    pass


class Deployer:
    def __init__(self, seams, state_dir, tools_bin, out=print, wait_seconds=600, poll_seconds=5, lock=HEAVY_LOCK):
        self.s, self.state_dir, self.tools_bin = seams, state_dir, tools_bin
        self.out, self.wait_seconds, self.poll, self.lock = out, wait_seconds, poll_seconds, lock

    def paths(self):
        return list(WATCHED_PATHS)

    def show_changes(self, deployed, target):
        self.out(f"deployed {deployed[:9]}  ->  develop {target[:9]}")
        log = self.s.git("log", "--oneline", f"{deployed}..{target}", "--", *self.paths()).strip()
        stat = self.s.git("diff", "--stat", deployed, target, "--", *self.paths()).strip()
        self.out(log or "(no commits touch host/ or the shims since the deployed sha)")
        self.out(stat or "(no diff)")

    def acquire_lock(self):
        """The exclusive deploy.lock, polled until wait_seconds. Raises DeployError at the limit."""
        end = self.s.now() + self.wait_seconds
        while True:
            f = self.s.try_lock(self.state_dir)
            if f is not None:
                return f
            if self.s.now() >= end:
                raise DeployError(f"a tick still holds deploy.lock after {self.wait_seconds}s, nothing changed")
            self.out("waiting for a running tick to release deploy.lock")
            self.s.sleep(self.poll)

    def wait_idle(self):
        """Wait for every tick to finish, up to wait_seconds. Raises DeployError at the limit."""
        end = self.s.now() + self.wait_seconds
        while True:
            busy = ticks_in(self.s.ps(), self.s.pid(), self.s.repo)
            if not busy:
                return
            if self.s.now() >= end:
                raise DeployError(f"a tick is still running after {self.wait_seconds}s, nothing changed: {busy[0]}")
            self.out(f"waiting for {len(busy)} tick(s) to finish")
            self.s.sleep(self.poll)

    def install_shims(self, repo, skip_missing=False):
        for step in install_plan(repo, self.tools_bin, self.lock):
            if skip_missing and not os.path.isfile(step["src"]):
                self.out(f"{step['name']} has no source at the rolled-back sha; left as it is")
                continue
            rc, text = self.s.run(step["cmd"])
            if rc != 0:
                raise DeployError(f"installing {step['name']} failed ({rc}): {text.strip()[:200]}")
            if not (os.path.isfile(step["dst"]) and filecmp.cmp(step["src"], step["dst"], shallow=False)):
                raise DeployError(f"{step['name']} DIFFERS after install")
            self.out(f"{step['name']} same")

    def record(self, sha):
        """One DEPLOYED line in warden.log. The sha itself lives in the
        checkout's HEAD, which is what the warden compares."""
        os.makedirs(self.state_dir, exist_ok=True)
        stamp = dt.datetime.fromtimestamp(self.s.now(), dt.timezone.utc).isoformat()
        with open(os.path.join(self.state_dir, "warden.log"), "a") as f:
            f.write(f"{stamp} DEPLOYED {sha}\n")

    def plan(self, deployed, target):
        steps = [f"take the exclusive {self.state_dir}/deploy.lock (running ticks hold it; new ones skip), "
                 f"up to {self.wait_seconds}s",
                 "wait for any tick that predates the lock to finish",
                 f"git checkout --detach {target[:9]}"]
        steps += [" ".join(s["cmd"]) for s in install_plan(self.s.repo, self.tools_bin, self.lock)]
        steps += ["python3 host/check_host.py", f"log DEPLOYED {target[:9]} to {self.state_dir}/warden.log",
                  f"on any failure after the checkout: check {deployed[:9]} out again and reinstall its shims"]
        return steps

    def rollback(self, deployed):
        """Back to the sha the deploy started on, shims included. Never raises."""
        try:
            self.s.git("checkout", "-q", "--detach", deployed)
            self.install_shims(self.s.repo, skip_missing=True)
            self.out(f"rolled back to {deployed}")
            return True
        except Exception as e:
            self.out(f"ROLLBACK FAILED: {type(e).__name__}: {str(e)[:300]}")
            self.out(f"The checkout and the installed shims may be a mix of {deployed[:9]} and the new sha. "
                     f"Check `git -C {self.s.repo} rev-parse HEAD`, then run host/check_host.py.")
            return False

    def run(self, dry_run=False):
        """0 deployed (or planned), 1 a step failed."""
        lock, moved, deployed = None, False, None
        try:
            self.s.git("fetch", "-q", "origin", "develop")
            target = self.s.git("rev-parse", "origin/develop").strip()
            deployed = self.s.git("rev-parse", "HEAD").strip()
            self.show_changes(deployed, target)
            if dry_run:
                self.out("DRY RUN: nothing changed. Plan:")
                for i, step in enumerate(self.plan(deployed, target), 1):
                    self.out(f"  {i}. {step}")
                return 0
            lock = self.acquire_lock()
            self.wait_idle()
            self.s.git("checkout", "-q", "--detach", target)
            moved = True
            self.install_shims(self.s.repo)
            rc, text = self.s.run([sys.executable, os.path.join(self.s.repo, "host", "check_host.py")])
            if rc != 0:
                raise DeployError("check_host.py reported problems:\n" + text.strip())
            self.record(target)
            self.out(f"DEPLOYED {target}")
            return 0
        except (DeployError, subprocess.SubprocessError, OSError) as e:
            why = str(e) if isinstance(e, DeployError) else f"{type(e).__name__}: {str(e)[:300]}"
            self.out(f"DEPLOY FAILED: {why}")
            if moved:
                if self.rollback(deployed):
                    self.out(f"DEPLOY FAILED, rolled back to {deployed}. Fix the above and run host/deploy.py again.")
            else:
                self.out("Nothing was changed. Fix the above and run host/deploy.py again.")
            return 1
        finally:
            if lock is not None:
                self.s.unlock(lock)


# ------------------------------------------------------- the warden's side

class RepoProbe:
    """What the warden's tick reads: this checkout's HEAD, and develop on the remote."""

    def __init__(self, seams=None):
        self.s = seams or Seams()

    def deployed_sha(self):
        return self.s.git("rev-parse", "HEAD").strip()

    def remote_develop(self):
        """The sha of origin's develop, from ls-remote: no objects move."""
        out = self.s.git("ls-remote", "origin", "refs/heads/develop").split()
        if not out:
            raise LookupError("origin has no develop")
        return out[0]

    def fetch(self):
        self.s.git("fetch", "-q", "origin", "develop")

    def commits_since(self, deployed, develop):
        return parse_log(self.s.git("log", "--format=%H%x09%s", f"{deployed}..{develop}", "--", *WATCHED_PATHS))


class DeployWatch:
    """Tells the board when develop has host/ or shim changes the mini has not
    deployed: one log line per new develop sha, one pending board approval,
    approved by the warden itself when a deploy catches up. Git work is redone
    only when HEAD or the remote sha moved, and the fetch only when they differ."""

    def __init__(self, probe, company):
        self.probe, self.company = probe, company

    def check(self, state, pc, now, log):
        st = state.setdefault("deploy_watch", {})
        deployed, develop = self.probe.deployed_sha(), self.probe.remote_develop()
        key = [deployed, develop]
        if st.get("checked") != key:
            commits = []
            if deployed != develop:
                self.probe.fetch()
                commits = self.probe.commits_since(deployed, develop)
            st["pending"] = pending_line(commits, deployed[:9]) if commits else None
            st["checked"] = key
        line = st.get("pending")
        if not line:
            return self.resolve(st, pc, deployed, log)
        if st.get("logged") != develop:
            log(line)
            st["logged"] = develop
        if not st.get("approval_id"):
            self.escalate(st, pc, line, develop, log)

    def approvals(self, pc):
        return pc.call("GET", f"/api/companies/{self.company}/approvals?status=pending") or []

    def escalate(self, st, pc, line, develop, log):
        """At most one pending approval of ours: an existing one is adopted, so
        a lost state file does not raise a second."""
        try:
            mine = [a for a in self.approvals(pc)
                    if a.get("status") == "pending" and (a.get("payload") or {}).get("source") == DEPLOY_SOURCE]
            if mine:
                st["approval_id"] = mine[0]["id"]
                return
            made = pc.call("POST", f"/api/companies/{self.company}/approvals", {
                "type": "request_board_approval",
                "payload": {"title": "Bug-fix org host code is behind develop",
                            "summary": line + ". Run host/deploy.py on the mini.",
                            "source": DEPLOY_SOURCE, "develop": develop}})
            if isinstance(made, dict) and made.get("id"):
                st["approval_id"] = made["id"]
                log(f"DEPLOY PENDING approval {made['id']} raised")
        except Exception as e:
            log(f"deploy approval not raised: {type(e).__name__} {getattr(e, 'code', '')}".rstrip())

    def resolve(self, st, pc, deployed, log):
        """Caught up: approve our own pending approval, and only that one."""
        aid = st.get("approval_id")
        if not aid:
            return
        try:
            for a in self.approvals(pc):
                if (a.get("id") == aid and a.get("status") == "pending"
                        and (a.get("payload") or {}).get("source") == DEPLOY_SOURCE):
                    pc.call("POST", f"/api/approvals/{aid}/approve", {
                        "decisionNote": f"Deployed: the mini runs {deployed[:9]}, which has everything "
                                        "on develop that touches host/ or the shims. Resolved by the warden."})
                    log(f"RESOLVED deploy approval {aid}")
            st.pop("approval_id", None)
            st.pop("logged", None)
        except Exception as e:
            log(f"deploy approval not resolved: {type(e).__name__} {getattr(e, 'code', '')}".rstrip())


def main(argv=None):
    p = argparse.ArgumentParser(description="Deploy the bug-fix org's host code (run on the mini).")
    p.add_argument("--dry-run", action="store_true", help="print the plan, change nothing")
    p.add_argument("--wait-seconds", type=int, default=600)
    p.add_argument("--dir", default=None, help="the warden's state dir (default: `dir` in warden.json, as warden and medic read it)")
    p.add_argument("--tools-bin", default=DEFAULT_TOOLS_BIN)
    a = p.parse_args(argv)
    return Deployer(Seams(), a.dir or state_dir(), a.tools_bin, wait_seconds=a.wait_seconds).run(a.dry_run)


if __name__ == "__main__":
    sys.exit(main())
