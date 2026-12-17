#!/usr/bin/env python3
"""Tests for host/deploy.py (CB-499): the deploy script and the warden's
"deploy pending" alert. Fakes only: no real mini, no real GitHub or Paperclip.
Git is exercised against a throwaway repo in a temp folder.

    python3 tools/test-bugfix-deploy.py
"""
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..")


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, os.path.join(ROOT, path))
    m = importlib.util.module_from_spec(spec)
    sys.modules[name] = m
    spec.loader.exec_module(m)
    return m


host_tests = load("bugfix_host_tests", "tools/test-bugfix-host.py")
warden = sys.modules["warden"]
deploy = load("deploy", "host/deploy.py")

SHA_A, SHA_B, SHA_C = "a" * 40, "b" * 40, "c" * 40


def slurp(path):
    with open(path) as f:
        return f.read()


# ------------------------------------------------------------------- fakes

class FakeSeams:
    """Records every call. `ps_busy` is how many ps reads still show a tick."""

    def __init__(self, repo, tools_bin, deployed=SHA_A, target=SHA_B, ps_busy=0, run_rc=None, copy=True,
                 check_rc=0, git_error=None, lock_busy=0, fail_first=(), checkout_fail_at=None, on_rollback=None,
                 ps_extra=()):
        self.repo, self.tools_bin = repo, tools_bin
        self.deployed, self.target, self.ps_busy = deployed, target, ps_busy
        self.run_rc, self.copy, self.check_rc, self.git_error = run_rc or {}, copy, check_rc, git_error
        self.calls, self.clock, self.sleeps = [], 1_000.0, []
        self.lock_busy, self.locks, self.unlocks = lock_busy, [], []
        self.fail_first, self.checkout_fail_at, self.on_rollback, self.ps_extra = set(fail_first), checkout_fail_at, on_rollback, list(ps_extra)
        self.checkouts = []

    def git(self, *args):
        self.calls.append(("git",) + args)
        if self.git_error:
            raise self.git_error
        if args[0] == "checkout":
            self.checkouts.append(args[-1])
            if self.checkout_fail_at == len(self.checkouts):
                raise subprocess.CalledProcessError(1, "git checkout")
            if len(self.checkouts) == 2 and self.on_rollback:
                self.on_rollback()
        if args[0] == "rev-parse":
            return (self.target if args[1] == "origin/develop" else self.deployed) + "\n"
        if args[0] == "log":
            return "abc1234 CB-499 deploy script\n"
        if args[0] == "diff":
            return " host/deploy.py | 10 ++++\n"
        return ""

    def run(self, cmd):
        self.calls.append(("run",) + tuple(cmd))
        if cmd[0] == sys.executable:
            return self.check_rc, "PROBLEM: gitconfig is not empty\n" if self.check_rc else "host ok\n"
        name = os.path.basename(cmd[-1])
        rc = self.run_rc.get(name, 0)
        if name in self.fail_first:
            self.fail_first.discard(name)
            rc = 1
        if rc == 0 and self.copy:
            os.makedirs(os.path.dirname(cmd[-1]), exist_ok=True)
            shutil.copyfile(cmd[-2], cmd[-1])
        return rc, "boom" if rc else ""

    def try_lock(self, d):
        self.locks.append(d)
        if self.lock_busy > 0:
            self.lock_busy -= 1
            return None
        return object()

    def unlock(self, f):
        self.unlocks.append(f)

    def ps(self):
        self.calls.append(("ps",))
        if self.ps_busy > 0:
            self.ps_busy -= 1
            return (f"  901 1 /usr/bin/python3 {self.repo}/host/warden.py run-once\n  1 0 /sbin/launchd\n"
                    + "".join(self.ps_extra))
        return "  1 0 /sbin/launchd\n" + "".join(self.ps_extra)

    def sleep(self, s):
        self.sleeps.append(s)
        self.clock += s

    def now(self):
        return self.clock

    def pid(self):
        return 4242


class Env:
    """A temp repo folder with the shim sources, a tools bin, and a state dir."""

    def __init__(self):
        self.tmp = tempfile.mkdtemp(prefix="deploy-test-")
        self.repo = os.path.join(self.tmp, "repo")
        self.shims = os.path.join(self.repo, deploy.SHIMS_DIR)
        os.makedirs(self.shims)
        for n in deploy.check_host.SHIMS:
            with open(os.path.join(self.shims, n), "w") as f:
                f.write(f"#!/bin/sh\n# {n}\n")
        self.bin, self.state = os.path.join(self.tmp, "bin"), os.path.join(self.tmp, "state")
        self.out = []

    def deployer(self, seams, **kw):
        return deploy.Deployer(seams, self.state, self.bin, out=self.out.append, poll_seconds=5, **kw)

    def text(self):
        return "\n".join(self.out)

    def cleanup(self):
        shutil.rmtree(self.tmp, ignore_errors=True)


class Base(unittest.TestCase):
    def setUp(self):
        self.env = Env()
        self.addCleanup(self.env.cleanup)

    def seams(self, **kw):
        return FakeSeams(self.env.repo, self.env.bin, **kw)

    def kinds(self, seams):
        return [c[0] + (":" + c[1] if c[0] == "git" else "") for c in seams.calls]


# ------------------------------------------------------------------- pure

class PureTests(unittest.TestCase):
    def test_cb_keys_numeric_order_once_each(self):
        self.assertEqual(deploy.cb_keys(["CB-513 x", "fix CB-499 and CB-513", "CB-9"]), ["CB-9", "CB-499", "CB-513"])

    def test_cb_keys_ignores_text_that_only_looks_like_a_key(self):
        self.assertEqual(deploy.cb_keys(["ACB-12 nope", "no key here"]), [])

    def test_parse_log_splits_sha_and_subject_and_skips_blank_lines(self):
        self.assertEqual(deploy.parse_log("abc\tCB-1 one\n\nd\tCB-2\ttabbed\n"),
                         [("abc", "CB-1 one"), ("d", "CB-2\ttabbed")])
        self.assertEqual(deploy.parse_log(""), [])

    def test_pending_line_names_count_since_and_keys(self):
        self.assertEqual(deploy.pending_line([("1", "CB-499 x"), ("2", "CB-509 y")], "545eea71d"),
                         "DEPLOY PENDING: 2 commit(s) since 545eea71d: CB-499, CB-509")

    def test_pending_line_without_a_key_says_so(self):
        self.assertIn("no CB key named", deploy.pending_line([("1", "tidy")], "abc"))

    PS_HEAD = "  1 0 /sbin/launchd\n  50 1 /bin/zsh -c login\n  4242 50 python3 /r/host/deploy.py\n"

    def ticks(self, lines):
        return [t.split()[0] for t in deploy.ticks_in(self.PS_HEAD + lines, 4242, "/r")]

    def test_ticks_in_finds_each_real_tick(self):
        got = self.ticks("  10 1 /usr/bin/python3 /r/host/warden.py run-once\n"
                         "  11 1 /usr/bin/python3 /r/host/medic.py check\n"
                         "  12 1 python3 /r/host/pool_usage.py run-once\n"
                         "  13 1 /usr/bin/python3 /r/host/machines/remote.py run-once\n")
        self.assertEqual(got, ["10", "11", "12"], "the machines jobs live in their own checkout")

    def test_macos_framework_python_is_matched_with_its_capital_P(self):
        # what `ps` shows for a tick launched as /usr/bin/python3 on macOS (QA, live ps)
        mac = "/Library/Developer/CommandLineTools/Library/Frameworks/Python3.framework/Versions/3.9/Resources/Python.app/Contents/MacOS/Python"
        self.assertEqual(self.ticks(f"  40 1 {mac} /r/host/warden.py run-once\n"), ["40"])
        self.assertEqual(self.ticks(f"  42 1 {mac.replace('Python', 'Perl')} /r/host/warden.py run-once\n"), [])

    def test_windows_style_paths_match_too(self):
        """CI's Windows leg builds the checkout path with backslashes and a
        slash join; the logic must give the same answer there (ntpath swapped in
        so every OS runs this)."""
        import ntpath
        import types
        real = deploy.os
        deploy.os = types.SimpleNamespace(path=ntpath)
        try:
            repo = r"C:\Users\x\repo"
            ps = (f"  4242 1 python {repo}/host/deploy.py\n"
                  f"  10 1 C:\\Python\\python.exe {repo}/host/warden.py run-once\n"
                  f"  11 1 C:\\Python\\python.exe {repo}\\host\\medic.py check\n"
                  f"  12 1 C:\\Python\\python.exe C:\\other\\host\\medic.py check\n"
                  f"  13 1 cmd /c {repo}/host/warden.py run-once\n")
            got = [t.split()[0] for t in deploy.ticks_in(ps, 4242, repo)]
        finally:
            deploy.os = real
        self.assertEqual(got, ["10", "11"])

    def test_every_spelling_of_the_interpreter_the_mini_can_show(self):
        xcode = "/Applications/Xcode.app/Contents/Developer/Library/Frameworks/Python3.framework/Versions/3.9/Resources/Python.app/Contents/MacOS/Python"
        got = self.ticks("  70 1 /usr/bin/python3 /r/host/warden.py run-once\n"
                         f"  71 1 {xcode} /r/host/medic.py check\n"
                         "  72 1 /opt/homebrew/bin/python3.14 /r/host/pool_usage.py run-once\n"
                         "  73 1 /bin/zsh -c /usr/bin/python3 /r/host/warden.py run-once\n"
                         "  74 1 /bin/sh /r/host/warden.py run-once\n")
        self.assertEqual(got, ["70", "71", "72"], "the script and verb decide; the shell wrappers still do not match")

    def test_a_shell_wrapper_or_ssh_or_editor_that_only_mentions_a_tick_does_not_match(self):
        got = self.ticks("  20 1 /bin/zsh -c source snap && host/warden.py run-once\n"
                         "  21 1 ssh mini cd /r && python3 /r/host/warden.py run-once\n"
                         "  22 1 grep host/medic.py check\n"
                         "  23 1 vim /r/host/warden.py\n"
                         "  24 1 /bin/zsh -c python3 /r/host/pool_usage.py run-once\n")
        self.assertEqual(got, [])

    def test_only_this_checkouts_scripts_and_the_right_argument_match(self):
        got = self.ticks("  30 1 python3 /other/host/warden.py run-once\n"
                         "  31 1 python3 /r/host/warden.py check\n"
                         "  32 1 python3 /r/host/medic.py check --extra\n"
                         "  33 1 /usr/bin/ruby /r/host/medic.py check\n"
                         "  34 1 python3 /r/./host/medic.py check\n"
                         "  35 1 python3 /r/host/medic.py 'unterminated\n"
                         "  36 1 python3\n"
                         "garbage line\n")
        self.assertEqual(got, ["34"], "a normalised path to this checkout's script is still the script")

    def test_this_process_and_its_ancestors_are_never_ticks(self):
        # the deploy was started from inside a tick-looking ancestor (ppid chain 4242 -> 50 -> 49)
        ps = ("  49 1 python3 /r/host/warden.py run-once\n  50 49 /bin/zsh -c x\n"
              "  4242 50 python3 /r/host/medic.py check\n  60 1 python3 /r/host/warden.py run-once\n")
        self.assertEqual([t.split()[0] for t in deploy.ticks_in(ps, 4242, "/r")], ["60"])

    def test_state_dir_reads_dir_from_warden_json_else_the_default(self):
        tmp = tempfile.mkdtemp(prefix="deploy-dir-")
        self.addCleanup(shutil.rmtree, tmp, True)
        cfg = os.path.join(tmp, "warden.json")
        with open(cfg, "w") as f:
            json.dump({"dir": "/custom/state"}, f)
        self.assertEqual(deploy.state_dir(cfg), "/custom/state")
        with open(cfg, "w") as f:
            json.dump({"company_id": "x"}, f)
        self.assertEqual(deploy.state_dir(cfg), warden.DEFAULT_DIR)
        with open(cfg, "w") as f:
            f.write("not json")
        self.assertEqual(deploy.state_dir(cfg), warden.DEFAULT_DIR)
        with open(cfg, "w") as f:
            f.write("[]")
        self.assertEqual(deploy.state_dir(cfg), warden.DEFAULT_DIR)
        self.assertEqual(deploy.state_dir(os.path.join(tmp, "missing.json")), warden.DEFAULT_DIR)

    def test_install_plan_covers_exactly_the_shims_check_host_checks(self):
        plan = deploy.install_plan("/r", "/b", lock="/l")
        self.assertEqual([s["name"] for s in plan], list(deploy.check_host.SHIMS))
        self.assertEqual(set(deploy.SHIM_MODES), set(deploy.check_host.SHIMS))

    def test_install_plan_modes_and_only_dotnet_is_locked(self):
        plan = {s["name"]: s for s in deploy.install_plan("/r", "/b", lock="/l")}
        self.assertEqual(plan["bugfix-token.bash"]["cmd"][:3], ["install", "-m", "0644"])
        self.assertEqual(plan["gh"]["cmd"][:3], ["install", "-m", "0755"])
        self.assertEqual(plan["dotnet"]["cmd"][:4], [deploy.LOCKF, "-k", "/l", "install"])
        self.assertTrue(all(s["cmd"][0] == "install" for n, s in plan.items() if n != "dotnet"))
        self.assertEqual(plan["gh"]["dst"], os.path.join("/b", "gh"))


# ---------------------------------------------------------------- the plan

class DryRunTests(Base):
    def test_dry_run_prints_the_plan_and_changes_nothing(self):
        s = self.seams()
        self.assertEqual(self.env.deployer(s).run(dry_run=True), 0)
        t = self.env.text()
        self.assertIn("deployed aaaaaaaaa  ->  develop bbbbbbbbb", t)
        self.assertIn("abc1234 CB-499 deploy script", t)
        self.assertIn("host/deploy.py | 10", t)
        self.assertIn("DRY RUN", t)
        self.assertIn("git checkout --detach bbbbbbbbb", t)
        self.assertIn(f"{deploy.LOCKF} -k {deploy.HEAVY_LOCK} install -m 0755", t)
        self.assertIn("python3 host/check_host.py", t)
        # only the fetch and the reads: no checkout, no install, no ps, no record
        self.assertEqual(self.kinds(s), ["git:fetch", "git:rev-parse", "git:rev-parse", "git:log", "git:diff"])
        self.assertFalse(os.path.exists(self.env.state))
        self.assertFalse(os.path.exists(self.env.bin))

    def test_a_real_run_does_what_the_dry_run_only_lists(self):
        s = self.seams()
        self.assertEqual(self.env.deployer(s).run(), 0)
        k = self.kinds(s)
        self.assertIn("git:checkout", k)
        self.assertIn("ps", k)
        self.assertTrue(os.path.isdir(self.env.bin))

    def test_plan_names_the_wait_bound(self):
        self.env.deployer(self.seams(), wait_seconds=77).run(dry_run=True)
        self.assertIn("up to 77s", self.env.text())

    def test_empty_changes_are_said_plainly(self):
        s = self.seams(deployed=SHA_B, target=SHA_B)
        s.git = lambda *a: SHA_B + "\n" if a[0] == "rev-parse" else ""
        self.assertEqual(self.env.deployer(s).run(dry_run=True), 0)
        self.assertIn("no commits touch host/", self.env.text())
        self.assertIn("(no diff)", self.env.text())


# ------------------------------------------------------------------ the wait

class WaitTests(Base):
    def test_waits_until_the_tick_is_gone_then_checks_out(self):
        s = self.seams(ps_busy=2)
        self.assertEqual(self.env.deployer(s).run(), 0)
        self.assertEqual(s.sleeps, [5, 5])
        k = self.kinds(s)
        self.assertLess(max(i for i, c in enumerate(k) if c == "ps"), k.index("git:checkout"))
        self.assertEqual(self.env.text().count("waiting for 1 tick(s)"), 2)

    def test_gives_up_at_the_bound_and_changes_nothing(self):
        s = self.seams(ps_busy=10_000)
        self.assertEqual(self.env.deployer(s, wait_seconds=20).run(), 1)
        t = self.env.text()
        self.assertIn("DEPLOY FAILED: a tick is still running after 20s, nothing changed", t)
        self.assertIn("Nothing was changed", t)
        self.assertNotIn("git:checkout", self.kinds(s))
        self.assertFalse(os.path.exists(self.env.bin))


class LockTests(Base):
    def test_lock_is_held_across_checkout_and_released_on_success(self):
        s = self.seams()
        self.assertEqual(self.env.deployer(s).run(), 0)
        self.assertEqual(s.locks, [self.env.state])
        self.assertEqual(len(s.unlocks), 1)

    def test_waits_for_a_running_tick_to_release_the_lock(self):
        s = self.seams(lock_busy=2)
        self.assertEqual(self.env.deployer(s).run(), 0)
        self.assertEqual(s.sleeps, [5, 5])
        self.assertEqual(len(s.locks), 3)
        self.assertIn("waiting for a running tick to release deploy.lock", self.env.text())

    def test_a_lock_that_never_frees_fails_with_nothing_changed_and_nothing_to_release(self):
        s = self.seams(lock_busy=10_000)
        self.assertEqual(self.env.deployer(s, wait_seconds=20).run(), 1)
        self.assertIn("a tick still holds deploy.lock after 20s, nothing changed", self.env.text())
        self.assertNotIn("git:checkout", self.kinds(s))
        self.assertEqual(s.unlocks, [])

    def test_the_lock_is_released_when_a_later_step_fails(self):
        for kw in ({"check_rc": 1}, {"run_rc": {"gh": 1}}, {"ps_busy": 10_000}):
            s = self.seams(**kw)
            self.assertEqual(self.env.deployer(s, wait_seconds=10).run(), 1, kw)
            self.assertEqual(len(s.unlocks), 1, kw)

    def test_dry_run_takes_no_lock(self):
        s = self.seams()
        self.env.deployer(s).run(dry_run=True)
        self.assertEqual((s.locks, s.unlocks), ([], []))
        self.assertIn("deploy.lock", self.env.text())

    def test_the_lock_is_taken_before_the_checkout(self):
        s = self.seams()
        order = []
        real_lock, real_git = s.try_lock, s.git
        s.try_lock = lambda d: (order.append("lock"), real_lock(d))[1]
        s.git = lambda *a: (order.append(a[0]), real_git(*a))[1]
        self.env.deployer(s).run()
        self.assertLess(order.index("lock"), order.index("checkout"))


# ---------------------------------------------------------------- the install

class InstallTests(Base):
    def test_installs_every_shim_verifies_each_and_records(self):
        s = self.seams()
        self.assertEqual(self.env.deployer(s).run(), 0)
        for n in deploy.check_host.SHIMS:
            self.assertIn(f"{n} same", self.env.text())
            self.assertTrue(os.path.isfile(os.path.join(self.env.bin, n)))
        # dotnet went through lockf, the others did not
        runs = {os.path.basename(c[-1]): c for c in s.calls if c[0] == "run" and c[1] != sys.executable}
        self.assertEqual(runs["dotnet"][1], deploy.LOCKF)
        self.assertEqual(runs["gh"][1], "install")
        self.assertFalse(os.path.exists(os.path.join(self.env.state, "deployed-sha")), "HEAD is the record; no second one")
        log = slurp(os.path.join(self.env.state, "warden.log"))
        self.assertEqual(log.count("DEPLOYED " + SHA_B), 1)
        self.assertIn(f"DEPLOYED {SHA_B}", self.env.text())

    def test_install_command_failing_stops_before_check_host_and_record(self):
        s = self.seams(run_rc={"ow-remote": 1})
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertIn("installing ow-remote failed (1): boom", self.env.text())
        self.assertFalse(any(c[1] == sys.executable for c in s.calls if c[0] == "run"))

    def test_install_that_exits_zero_but_leaves_a_different_file_is_caught(self):
        s = self.seams(copy=False)
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertIn("gh DIFFERS after install", self.env.text())

    def test_a_stale_copy_that_is_not_replaced_is_caught(self):
        os.makedirs(self.env.bin)
        with open(os.path.join(self.env.bin, "gh"), "w") as f:
            f.write("old")
        s = self.seams(copy=False)
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertIn("gh DIFFERS after install", self.env.text())


class RollbackTests(Base):
    def installs(self, s, name):
        return [c for c in s.calls if c[0] == "run" and c[1] != sys.executable and os.path.basename(c[-1]) == name]

    def test_check_host_failure_rolls_back_the_checkout_and_reinstalls_the_old_shims(self):
        s = self.seams(check_rc=1)
        self.assertEqual(self.env.deployer(s).run(), 1)
        t = self.env.text()
        self.assertEqual(s.checkouts, [SHA_B, SHA_A])
        self.assertIn(f"rolled back to {SHA_A}", t)
        self.assertIn(f"DEPLOY FAILED, rolled back to {SHA_A}", t)
        self.assertNotIn("ROLLBACK FAILED", t)
        self.assertNotIn(f"DEPLOYED {SHA_B}", t)
        self.assertEqual(len(self.installs(s, "gh")), 2, "every shim installed once forward and once back")
        self.assertEqual(len(self.installs(s, "dotnet")), 2)
        self.assertEqual(len(s.unlocks), 1, "the lock was held through the rollback and then released")

    def test_a_shim_install_failure_rolls_back_too(self):
        s = self.seams(fail_first=["ow-remote"])
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertEqual(s.checkouts, [SHA_B, SHA_A])
        self.assertIn("installing ow-remote failed", self.env.text())
        self.assertIn(f"rolled back to {SHA_A}", self.env.text())

    def test_a_cmp_mismatch_rolls_back_and_a_rollback_that_cannot_verify_says_so_loudly(self):
        s = self.seams(copy=False)
        self.assertEqual(self.env.deployer(s).run(), 1)
        t = self.env.text()
        self.assertIn("gh DIFFERS after install", t)
        self.assertIn("ROLLBACK FAILED", t)
        self.assertIn("may be a mix of aaaaaaaaa and the new sha", t)
        self.assertNotIn("rolled back to", t)

    def test_a_failed_rollback_checkout_is_loud_and_never_claims_success(self):
        s = self.seams(check_rc=1, checkout_fail_at=2)
        self.assertEqual(self.env.deployer(s).run(), 1)
        t = self.env.text()
        self.assertIn("ROLLBACK FAILED: CalledProcessError", t)
        self.assertIn("rev-parse HEAD", t)
        self.assertNotIn("rolled back to", t)
        self.assertEqual(len(s.unlocks), 1)

    def test_a_shim_that_did_not_exist_at_the_old_sha_is_left_not_fatal(self):
        s = self.seams(check_rc=1)
        s.on_rollback = lambda: os.unlink(os.path.join(self.env.shims, "ow-remote"))
        self.assertEqual(self.env.deployer(s).run(), 1)
        t = self.env.text()
        self.assertIn("ow-remote has no source at the rolled-back sha", t)
        self.assertIn(f"rolled back to {SHA_A}", t)
        self.assertNotIn("ROLLBACK FAILED", t)

    def test_a_checkout_that_itself_fails_attempts_no_rollback(self):
        s = self.seams(checkout_fail_at=1)
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertEqual(s.checkouts, [SHA_B])
        self.assertIn("Nothing was changed", self.env.text())

    def test_failures_before_the_checkout_never_roll_back(self):
        for kw in ({"ps_busy": 10_000}, {"lock_busy": 10_000}, {"git_error": OSError("x")}):
            s = self.seams(**kw)
            self.assertEqual(self.env.deployer(s, wait_seconds=10).run(), 1, kw)
            self.assertEqual(s.checkouts, [], kw)

    def test_a_shell_wrapper_mentioning_a_tick_does_not_hold_the_deploy_up(self):
        wrapper = "  77 1 /bin/zsh -c source snap && python3 host/warden.py run-once\n"
        s = self.seams(ps_extra=[wrapper])
        self.assertEqual(self.env.deployer(s).run(), 0)
        self.assertEqual(s.sleeps, [])
        # control: the real tick, same wrapper beside it, does hold it up
        s2 = self.seams(ps_busy=1, ps_extra=[wrapper])
        self.assertEqual(self.env.deployer(s2).run(), 0)
        self.assertEqual(s2.sleeps, [5])


# ------------------------------------------------------------- check_host

class CheckHostTests(Base):
    def test_a_failing_check_host_is_loud_nonzero_and_unrecorded(self):
        s = self.seams(check_rc=1)
        self.assertEqual(self.env.deployer(s).run(), 1)
        t = self.env.text()
        self.assertIn("DEPLOY FAILED: check_host.py reported problems", t)
        self.assertIn("PROBLEM: gitconfig is not empty", t)
        self.assertNotIn(f"DEPLOYED {SHA_B}", t)
        self.assertFalse(os.path.exists(os.path.join(self.env.state, "warden.log")))

    def test_a_passing_check_host_deploys(self):
        s = self.seams(check_rc=0)
        self.assertEqual(self.env.deployer(s).run(), 0)
        self.assertIn(f"DEPLOYED {SHA_B}", self.env.text())
        self.assertEqual(s.checkouts, [SHA_B], "no rollback on success")


class FailureTests(Base):
    def test_git_failure_is_a_failed_deploy_not_a_traceback(self):
        s = self.seams(git_error=subprocess.CalledProcessError(128, "git"))
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertIn("DEPLOY FAILED: CalledProcessError", self.env.text())
        self.assertIn("Nothing was changed", self.env.text())

    def test_os_error_is_a_failed_deploy_too(self):
        s = self.seams(git_error=OSError("no git"))
        self.assertEqual(self.env.deployer(s).run(), 1)
        self.assertIn("DEPLOY FAILED: OSError", self.env.text())


# ------------------------------------------------------------- real seams

class RealSeamTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="deploy-git-")
        self.addCleanup(shutil.rmtree, self.tmp, True)
        self.repo = os.path.join(self.tmp, "r")
        os.makedirs(self.repo)
        for c in (["init", "-q", "-b", "develop"], ["config", "user.email", "t@t"], ["config", "user.name", "t"],
                  ["config", "commit.gpgsign", "false"]):
            subprocess.run(["git", "-C", self.repo, *c], check=True, capture_output=True)
        self.s = deploy.Seams(self.repo)

    def commit(self, rel, msg):
        p = os.path.join(self.repo, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "a") as f:
            f.write(msg + "\n")
        self.s.git("add", "-A")
        self.s.git("commit", "-q", "-m", msg)
        return self.s.git("rev-parse", "HEAD").strip()

    def test_git_reads_a_real_repo_and_raises_on_failure(self):
        first = self.commit("README", "CB-1 first")
        self.assertEqual(self.s.git("rev-parse", "HEAD").strip(), first)
        with self.assertRaises(subprocess.CalledProcessError):
            self.s.git("rev-parse", "no-such-ref")

    def test_probe_sees_only_commits_that_touch_watched_paths(self):
        base = self.commit("README", "CB-1 base")
        host = self.commit("host/x.py", "CB-499 host change")
        self.commit("docs/y.md", "CB-7 docs only")
        shim = self.commit("paperclip/bugfix-org/host/shims/gh", "CB-509 shim")
        head = self.s.git("rev-parse", "HEAD").strip()
        got = deploy.RepoProbe(self.s).commits_since(base, head)
        self.assertEqual([sha for sha, _ in got], [shim, host])
        self.assertEqual(deploy.RepoProbe(self.s).commits_since(head, head), [])

    def test_probe_remote_develop_fetch_and_head_against_a_real_remote(self):
        sha = self.commit("README", "CB-1 base")
        clone = os.path.join(self.tmp, "clone")
        subprocess.run(["git", "clone", "-q", self.repo, clone], check=True, capture_output=True)
        probe = deploy.RepoProbe(deploy.Seams(clone))
        self.assertEqual(probe.deployed_sha(), sha)
        self.assertEqual(probe.remote_develop(), sha)
        newer = self.commit("host/z.py", "CB-2 later")
        self.assertEqual(probe.remote_develop(), newer)
        probe.fetch()
        self.assertEqual([s for s, _ in probe.commits_since(sha, newer)], [newer])

    def test_remote_without_develop_is_an_error(self):
        self.commit("README", "CB-1")
        clone = os.path.join(self.tmp, "clone")
        subprocess.run(["git", "clone", "-q", self.repo, clone], check=True, capture_output=True)
        subprocess.run(["git", "-C", clone, "remote", "set-url", "origin", os.path.join(self.tmp, "empty")], check=True)
        subprocess.run(["git", "init", "-q", "--bare", os.path.join(self.tmp, "empty")], check=True, capture_output=True)
        with self.assertRaises(LookupError):
            deploy.RepoProbe(deploy.Seams(clone)).remote_develop()

    def test_run_reports_exit_and_output_without_raising(self):
        rc, out = self.s.run([sys.executable, "-c", "import sys;print('o');sys.stderr.write('e');sys.exit(3)"])
        self.assertEqual(rc, 3)
        self.assertIn("o", out)
        self.assertIn("e", out)

    def test_ps_reads_the_process_table(self):
        seen = []
        real = deploy.subprocess.run
        deploy.subprocess.run = lambda cmd, **kw: (seen.append(cmd), subprocess.CompletedProcess(cmd, 0, "  1 x\n", ""))[1]
        try:
            self.assertEqual(self.s.ps(), "  1 x\n")
        finally:
            deploy.subprocess.run = real
        self.assertEqual(seen[0], ["ps", "-axo", "pid=,ppid=,args="])

    def test_clock_pid_and_sleep(self):
        self.assertGreater(self.s.now(), 0)
        self.assertEqual(self.s.pid(), os.getpid())
        self.s.sleep(0)


@unittest.skipIf(deploy.ticklock.fcntl is None, "flock is POSIX only")
class TickLockTests(Base):
    def test_ticks_share_the_lock_and_a_deploy_cannot_take_it_while_one_runs(self):
        d = self.env.state
        with deploy.ticklock.tick(d) as a, deploy.ticklock.tick(d) as b:
            self.assertTrue(a and b)
            self.assertIsNone(deploy.ticklock.try_lock(d, exclusive=True))
        got = deploy.ticklock.try_lock(d, exclusive=True)
        self.assertIsNotNone(got)
        deploy.ticklock.release(got)

    def feature_tick_holds(self, cfg):
        """Run a warden tick over `cfg`, and say whether a deploy could take the
        exclusive lock on the bug org's folder while it ran."""
        seen = []
        real = deploy.W._run_once
        deploy.W._run_once = lambda c, d: seen.append(deploy.ticklock.try_lock(self.env.state, exclusive=True)) or 0
        try:
            os.makedirs(self.env.state, exist_ok=True)
            path = os.path.join(self.env.state, "feature-warden.json")
            with open(path, "w") as f:
                json.dump(cfg, f)
            deploy.W.run_once(path)
        finally:
            deploy.W._run_once = real
        held_off = seen[0] is None
        if seen[0] is not None:
            deploy.ticklock.release(seen[0])
        return held_off

    def test_a_feature_tick_holding_the_shared_lock_makes_a_deploy_wait(self):
        feature_dir = os.path.join(self.env.state, "feature")
        cfg = {"warden_label": "org.uplift.orbweaver-feature-warden", "pool_headroom": 70, "org_name": "Feature org", "ticket_window_s": 86400, "dir": feature_dir, "spool": feature_dir + "/spool", "primary": False, "deploy_lock_dir": self.env.state}
        self.assertTrue(self.feature_tick_holds(cfg), "the deploy cannot take the bug folder's lock mid-tick")
        got = deploy.ticklock.try_lock(self.env.state, exclusive=True)
        self.assertIsNotNone(got, "and gets it once the tick has ended")
        deploy.ticklock.release(got)

    def test_control_without_deploy_lock_dir_a_feature_tick_would_not_hold_a_deploy_off(self):
        feature_dir = os.path.join(self.env.state, "feature")
        self.assertFalse(self.feature_tick_holds({"warden_label": "org.uplift.orbweaver-feature-warden", "pool_headroom": 70, "org_name": "Feature org", "ticket_window_s": 86400, "dir": feature_dir, "spool": feature_dir + "/spool", "primary": False}))

    def test_a_tick_that_starts_during_a_deploy_is_told_to_skip(self):
        d = self.env.state
        held = deploy.ticklock.try_lock(d, exclusive=True)
        with deploy.ticklock.tick(d) as free:
            self.assertFalse(free)
        deploy.ticklock.release(held)
        with deploy.ticklock.tick(d) as free:
            self.assertTrue(free, "the lock is free again once the deploy lets go")

    def test_real_seams_take_the_exclusive_lock(self):
        s = deploy.Seams(self.env.repo)
        f = s.try_lock(self.env.state)
        self.assertIsNone(s.try_lock(self.env.state))
        s.unlock(f)
        f = s.try_lock(self.env.state)
        self.assertIsNotNone(f)
        s.unlock(f)

    def _hold(self):
        held = deploy.ticklock.try_lock(self.env.state, exclusive=True)
        self.addCleanup(deploy.ticklock.release, held)

    def test_warden_run_once_skips_while_a_deploy_holds_the_lock_and_runs_without_it(self):
        d = self.env.state
        os.makedirs(d)
        cfg = os.path.join(d, "warden.json")
        with open(cfg, "w") as f:
            json.dump({"company_id": "co1", "paperclip_login": "x", "spool": d, "dir": d}, f)
        calls = []
        real = warden._run_once
        warden._run_once = lambda c, dd: (calls.append(dd), 0)[1]
        try:
            held = deploy.ticklock.try_lock(d, exclusive=True)
            self.assertEqual(warden.run_once(cfg), 0)
            self.assertEqual(calls, [], "skipped: the tick body never ran")
            deploy.ticklock.release(held)
            self.assertEqual(warden.run_once(cfg), 0)
            self.assertEqual(calls, [d], "control: with the lock free the tick runs")
        finally:
            warden._run_once = real

    def test_pool_usage_main_skips_under_the_lock_and_publishes_without_it(self):
        pool = load("pool_usage_lock", "host/pool_usage.py")
        d = self.env.state
        cfg = os.path.join(self.env.tmp, "pool.json")
        with open(cfg, "w") as f:
            json.dump({"dir": d}, f)
        seen = []
        pool.publish = lambda c: (seen.append(1), {"writtenAt": 1, "accounts": {}})[1]
        held = deploy.ticklock.try_lock(d, exclusive=True)
        self.assertEqual(pool.main(["run-once", "--config", cfg]), 0)
        self.assertEqual(seen, [])
        deploy.ticklock.release(held)
        self.assertEqual(pool.main(["run-once", "--config", cfg]), 0)
        self.assertEqual(seen, [1], "control: runs when the lock is free")

    def test_pool_usage_default_dir_is_the_wardens(self):
        pool = load("pool_usage_dir", "host/pool_usage.py")
        self.assertEqual(os.path.expanduser(pool.DEFAULT_STATE_DIR), warden.DEFAULT_DIR)

    def test_medic_main_skips_under_the_lock_and_checks_without_it(self):
        medic = load("medic_lock", "host/medic.py")
        logs, checked = [], []

        class M:
            dir = self.env.state

            def log(self, msg):
                logs.append(msg)

            def check(self):
                checked.append(1)
                return 0

        class L:
            def close(self):
                pass

        medic.build = lambda path: (M(), L())
        held = deploy.ticklock.try_lock(self.env.state, exclusive=True)
        self.assertEqual(medic.main(["check", "--config", "x"]), 0)
        self.assertEqual(checked, [])
        self.assertIn("a deploy holds deploy.lock; this cycle skipped", logs)
        deploy.ticklock.release(held)
        self.assertEqual(medic.main(["check", "--config", "x"]), 0)
        self.assertEqual(checked, [1], "control: checks when the lock is free")


class MainTests(Base):
    def test_main_defaults_the_state_dir_from_warden_json(self):
        seen = {}
        real_dep, real_dir = deploy.Deployer, deploy.state_dir

        class Spy(real_dep):
            def __init__(self, seams, state_dir, tools_bin, **kw):
                seen["dir"] = state_dir
                super().__init__(self_seams, state_dir, tools_bin, out=lambda m: None, **kw)

        self_seams = self.seams()
        deploy.Deployer, deploy.state_dir = Spy, lambda: "/from/warden.json"
        try:
            deploy.main(["--dry-run"])
            self.assertEqual(seen["dir"], "/from/warden.json")
            deploy.main(["--dry-run", "--dir", "/explicit"])
            self.assertEqual(seen["dir"], "/explicit")
        finally:
            deploy.Deployer, deploy.state_dir = real_dep, real_dir

    def test_pool_usage_state_dir_follows_its_config_then_warden_json_then_the_default(self):
        pool = load("pool_usage_sd", "host/pool_usage.py")
        wj = os.path.join(self.env.tmp, "warden.json")
        self.assertEqual(pool.state_dir({"dir": "~/x"}, wj), os.path.expanduser("~/x"))
        self.assertEqual(pool.state_dir({}, wj), os.path.expanduser(pool.DEFAULT_STATE_DIR), "no warden.json")
        with open(wj, "w") as f:
            json.dump({"dir": "/w/state"}, f)
        self.assertEqual(pool.state_dir({}, wj), "/w/state")
        with open(wj, "w") as f:
            json.dump({"company_id": "c"}, f)
        self.assertEqual(pool.state_dir({}, wj), os.path.expanduser(pool.DEFAULT_STATE_DIR))
        with open(wj, "w") as f:
            f.write("[1]")
        self.assertEqual(pool.state_dir({}, wj), os.path.expanduser(pool.DEFAULT_STATE_DIR))

    def test_main_wires_arguments_into_a_dry_run(self):
        seen = {}
        real_seams, real_dep = deploy.Seams, deploy.Deployer

        class Spy(real_dep):
            def __init__(self, seams, state_dir, tools_bin, **kw):
                seen.update(state=state_dir, bin=tools_bin, wait=kw["wait_seconds"])
                super().__init__(self_seams, state_dir, tools_bin, out=lambda m: None, **kw)

        self_seams = self.seams()
        deploy.Deployer = Spy
        try:
            rc = deploy.main(["--dry-run", "--dir", "/d", "--tools-bin", "/b", "--wait-seconds", "9"])
        finally:
            deploy.Deployer = real_dep
        self.assertEqual(rc, 0)
        self.assertEqual(seen, {"state": "/d", "bin": "/b", "wait": 9})
        self.assertEqual(self.kinds(self_seams)[-1], "git:diff")


# ----------------------------------------------------------- the warden side

class FakeProbe:
    def __init__(self, deployed=SHA_A, develop=SHA_B, commits=None):
        self.deployed, self.develop = deployed, develop
        self.commits = [("c1", "CB-499 deploy"), ("c2", "CB-513 medic")] if commits is None else commits
        self.fetches = self.reads = 0

    def deployed_sha(self):
        return self.deployed

    def remote_develop(self):
        self.reads += 1
        return self.develop

    def fetch(self):
        self.fetches += 1

    def commits_since(self, deployed, develop):
        return self.commits


class ApprovalsPC:
    """The slice of Paperclip's HTTP API the watch uses."""

    def __init__(self):
        self.rows, self.calls, self.fail = [], [], set()
        self.n = 0

    def call(self, method, path, body=None):
        self.calls.append((method, path, body))
        kind = (method, "approve" if path.endswith("/approve") else path.split("?")[0].rsplit("/", 1)[-1])
        if kind in self.fail:
            raise OSError("down")
        if method == "GET":
            return [r for r in self.rows if r["status"] == "pending"]
        if kind[1] == "approvals":
            self.n += 1
            row = {"id": f"ap{self.n}", "status": "pending", "payload": body["payload"]}
            self.rows.append(row)
            return {"id": row["id"]}
        if kind[1] == "approve":
            for r in self.rows:
                if r["id"] == path.split("/")[3]:
                    r["status"] = "approved"
            return {}

    def posted(self, tail):
        return [c for c in self.calls if c[0] == "POST" and c[1].endswith(tail)]


class WatchBase(unittest.TestCase):
    def setUp(self):
        self.pc, self.state, self.logs = ApprovalsPC(), {}, []

    def watch(self, probe):
        deploy.DeployWatch(probe, "co1").check(self.state, self.pc, 1.0, self.logs.append)


class PendingTests(WatchBase):
    def test_caught_up_says_nothing_asks_nothing_fetches_nothing(self):
        p = FakeProbe(deployed=SHA_B, develop=SHA_B)
        self.watch(p)
        self.assertEqual((self.logs, self.pc.calls, p.fetches), ([], [], 0))

    def test_pending_logs_one_line_raises_one_approval(self):
        p = FakeProbe()
        self.watch(p)
        self.assertEqual(self.logs[0], "DEPLOY PENDING: 2 commit(s) since aaaaaaaaa: CB-499, CB-513")
        made = self.pc.posted("/approvals")
        self.assertEqual(len(made), 1)
        pl = made[0][2]
        self.assertEqual(made[0][2]["type"], "request_board_approval")
        self.assertEqual(pl["payload"]["source"], deploy.DEPLOY_SOURCE)
        self.assertIn("host/deploy.py", pl["payload"]["summary"])
        self.assertEqual(self.state["deploy_watch"]["approval_id"], "ap1")
        self.assertEqual(p.fetches, 1)

    def test_already_logged_is_silent_and_does_no_git_work(self):
        p = FakeProbe()
        self.watch(p)
        before = (list(self.logs), len(self.pc.calls))
        for _ in range(3):
            self.watch(p)
        self.assertEqual((self.logs, len(self.pc.calls)), before)
        self.assertEqual(p.fetches, 1)

    def test_a_new_develop_sha_logs_again_but_never_a_second_approval(self):
        p = FakeProbe()
        self.watch(p)
        p.develop = SHA_C
        self.watch(p)
        self.assertEqual(len([l for l in self.logs if l.startswith("DEPLOY PENDING: 2")]), 2)
        self.assertEqual(len(self.pc.posted("/approvals")), 1)
        self.assertEqual(p.fetches, 2)

    def test_develop_ahead_with_nothing_under_host_is_not_pending(self):
        p = FakeProbe(commits=[])
        self.watch(p)
        self.assertEqual((self.logs, self.pc.calls), ([], []))
        self.assertEqual(p.fetches, 1)
        self.watch(p)
        self.assertEqual(p.fetches, 1, "the same pair of shas is not looked at twice")

    def test_catching_up_approves_only_its_own_approval_with_a_note(self):
        other = {"id": "med1", "status": "pending", "payload": {"source": "orbweaver-medic"}}
        self.pc.rows.append(other)
        p = FakeProbe()
        self.watch(p)
        p.deployed = SHA_B
        self.watch(p)
        approved = self.pc.posted("/approve")
        self.assertEqual([c[1] for c in approved], ["/api/approvals/ap1/approve"])
        self.assertIn("Deployed", approved[0][2]["decisionNote"])
        self.assertIn("bbbbbbbbb", approved[0][2]["decisionNote"])
        self.assertEqual(other["status"], "pending", "the medic's approval is left alone")
        self.assertTrue(any(l.startswith("RESOLVED deploy approval ap1") for l in self.logs))
        self.assertNotIn("approval_id", self.state["deploy_watch"])

    def test_an_approval_with_our_id_but_another_source_is_never_approved(self):
        p = FakeProbe()
        self.watch(p)
        self.pc.rows[0]["payload"]["source"] = "orbweaver-medic"
        p.deployed = SHA_B
        self.watch(p)
        self.assertEqual(self.pc.posted("/approve"), [])
        self.assertEqual(self.pc.rows[0]["status"], "pending")

    def test_after_resolving_a_later_pending_raises_a_fresh_approval(self):
        p = FakeProbe()
        self.watch(p)
        p.deployed = SHA_B
        self.watch(p)
        p.develop = SHA_C
        self.watch(p)
        self.assertEqual(len(self.pc.posted("/approvals")), 2)
        self.assertEqual(len([l for l in self.logs if l.startswith("DEPLOY PENDING: 2")]), 2)

    def test_resolve_with_no_approval_made_does_nothing(self):
        p = FakeProbe(deployed=SHA_B, develop=SHA_B)
        self.watch(p)
        self.assertEqual(self.pc.calls, [])

    def test_resolve_when_a_person_already_dealt_with_it_just_forgets_the_id(self):
        p = FakeProbe()
        self.watch(p)
        self.pc.rows[0]["status"] = "approved"
        p.deployed = SHA_B
        self.watch(p)
        self.assertEqual(self.pc.posted("/approve"), [])
        self.assertNotIn("approval_id", self.state["deploy_watch"])

    def test_an_existing_pending_approval_of_ours_is_adopted_not_duplicated(self):
        self.pc.rows.append({"id": "old", "status": "pending", "payload": {"source": deploy.DEPLOY_SOURCE}})
        self.watch(FakeProbe())
        self.assertEqual(self.pc.posted("/approvals"), [])
        self.assertEqual(self.state["deploy_watch"]["approval_id"], "old")

    def test_a_pending_approval_from_another_source_is_not_adopted(self):
        self.pc.rows.append({"id": "med", "status": "pending", "payload": {"source": "orbweaver-medic"}})
        self.watch(FakeProbe())
        self.assertEqual(len(self.pc.posted("/approvals")), 1)

    def test_approval_failure_is_logged_and_retried_next_tick(self):
        self.pc.fail.add(("POST", "approvals"))
        p = FakeProbe()
        self.watch(p)
        self.assertTrue(any(l.startswith("deploy approval not raised: OSError") for l in self.logs))
        self.assertNotIn("approval_id", self.state["deploy_watch"])
        self.pc.fail.clear()
        self.watch(p)
        self.assertEqual(self.state["deploy_watch"]["approval_id"], "ap1")
        self.assertEqual(len([l for l in self.logs if l.startswith("DEPLOY PENDING: 2")]), 1, "the line is still once")

    def test_a_response_without_an_id_leaves_no_approval_recorded(self):
        self.pc.call = lambda m, path, body=None: [] if m == "GET" else {}
        self.watch(FakeProbe())
        self.assertNotIn("approval_id", self.state["deploy_watch"])

    def test_resolve_failure_is_logged_and_keeps_the_id(self):
        p = FakeProbe()
        self.watch(p)
        p.deployed = SHA_B
        self.pc.fail.add(("POST", "approve"))
        self.watch(p)
        self.assertTrue(any(l.startswith("deploy approval not resolved: OSError") for l in self.logs))
        self.assertEqual(self.state["deploy_watch"]["approval_id"], "ap1")
        self.pc.fail.clear()
        self.watch(p)
        self.assertNotIn("approval_id", self.state["deploy_watch"])

    def test_git_errors_propagate_so_the_tick_wrapper_can_log_them(self):
        class Bad(FakeProbe):
            def remote_develop(self):
                raise OSError("offline")
        with self.assertRaises(OSError):
            self.watch(Bad())


# ------------------------------------------------------- inside the warden

class TickIntegrationTests(unittest.TestCase):
    class PCWithCall(host_tests.FakePC):
        def __init__(self):
            super().__init__()
            self.api = ApprovalsPC()

        def call(self, method, path, body=None):
            return self.api.call(method, path, body)

    def test_tick_runs_the_watch_even_when_the_company_is_paused(self):
        pc = self.PCWithCall()
        pc.paused = True
        watch = deploy.DeployWatch(FakeProbe(), "co1")
        logs = []
        w = warden.Warden({}, host_tests.FakeGH(), host_tests.FakeMinter(), pc, {}, 10_000.0, logs.append,
                          deploy_watch=watch)
        w.tick([])
        self.assertTrue(any(l.startswith("DEPLOY PENDING:") for l in logs))
        self.assertEqual(len(pc.api.posted("/approvals")), 1)

    def test_a_watch_that_raises_is_logged_and_the_tick_still_completes(self):
        class Boom:
            def check(self, *a):
                raise OSError("git gone")
        pc = host_tests.FakePC()
        w, paused, logs = None, None, []
        w = warden.Warden({}, host_tests.FakeGH(), host_tests.FakeMinter(), pc, {}, 10_000.0, logs.append,
                          deploy_watch=Boom())
        paused = w.tick([])
        self.assertFalse(paused)
        self.assertIn("deploy check failed: OSError", logs)
        self.assertEqual(pc.secrets, [("GITHUB_TOKEN", "tok1")], "the rest of the tick ran")

    def test_no_watch_configured_changes_nothing(self):
        w, paused, logs = host_tests.tick()
        self.assertFalse(w.state.get("deploy_watch"))
        self.assertFalse(any("deploy" in l for l in logs))

    def test_run_once_wires_the_real_probe_in_and_saves_the_watch_state(self):
        tmp = tempfile.mkdtemp(prefix="deploy-runonce-")
        self.addCleanup(shutil.rmtree, tmp, True)
        spool = os.path.join(tmp, "spool")
        os.makedirs(spool)
        cfg = os.path.join(tmp, "warden.json")
        with open(cfg, "w") as f:
            json.dump({"company_id": "co1", "paperclip_login": "x", "spool": spool, "dir": tmp}, f)
        pc = self.PCWithCall()
        saved = (warden.GhCli, warden.AppMinter, warden.PaperclipHttp, deploy.RepoProbe)
        warden.GhCli = lambda repo, base: host_tests.FakeGH()
        warden.AppMinter = lambda d, api=None: host_tests.FakeMinter()
        warden.PaperclipHttp = lambda login, company: pc
        deploy.RepoProbe = lambda: FakeProbe()
        try:
            warden.run_once(cfg)
        finally:
            warden.GhCli, warden.AppMinter, warden.PaperclipHttp, deploy.RepoProbe = saved
        state = json.loads(slurp(os.path.join(tmp, "state.json")))
        self.assertEqual(state["deploy_watch"]["approval_id"], "ap1")
        self.assertIn("DEPLOY PENDING", slurp(os.path.join(tmp, "warden.log")))


if __name__ == "__main__":
    sys.exit(0 if unittest.main(exit=False).result.wasSuccessful() else 1)
