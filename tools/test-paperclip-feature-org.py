#!/usr/bin/env python3
"""Tests for the Paperclip feature org package (paperclip/feature-org, CB-573).

    python3 tools/test-paperclip-feature-org.py

Plain stdlib unittest, on the pattern of tools/test-paperclip-bugfix-org.py,
whose small YAML reader, lint and hook runner it reuses rather than copies (a
copy would drift, and the lint encodes three failures of Paperclip's own
reader). It pins the YAML against those three failures, the brakes, the roles
and models, that no persona is shared with the bug or triage org, the rules the
skill states (labelled Features only, Kawika Miller, the draft cap, one set of
questions, the architect stage, one in flight, the limits, putting back, QA's
comment format, the merge conditions, the Jira moves only the lead makes, the
resting state for a ticket with open questions) and the PR-body shape against
the real tools/require-team-sdlc.sh hook.

Every check is paired with a negative control: the same check run on a copy of
the input with the thing removed or broken must fail, so a check that accepted
anything fails here instead of looking healthy. What this does NOT show is that
Paperclip imports the package or that an agent follows the skill; the pilot
(CB-556) is what shows that.
"""
import importlib.util
import json
import os
import re
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
PKG = os.path.join(HERE, "..", "paperclip", "feature-org")
BUG_PKG = os.path.join(HERE, "..", "paperclip", "bugfix-org")
TRIAGE_PKG = os.path.join(HERE, "..", "paperclip", "triage-org")
POLICY = os.path.join(PKG, "host", "project-workspace-policy.json")

_spec = importlib.util.spec_from_file_location("bugtest", os.path.join(HERE, "test-paperclip-bugfix-org.py"))
bug = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bug)

LEAD, ARCHITECT, ENG1, ENG2, QA = ("idris-belanger", "celeste-ngata", "felicity-marchetti",
                                   "ottilie-lindqvist", "wren-asare")
AGENTS = {LEAD: "pm", ARCHITECT: "engineer", ENG1: "engineer", ENG2: "engineer", QA: "qa"}
MODELS = {LEAD: "claude-opus-5-5", ARCHITECT: "claude-opus-5-5",
          ENG1: "claude-sonnet-5-5", ENG2: "claude-sonnet-5-5", QA: "claude-sonnet-5-5"}


def read(*parts, base=PKG):
    with open(os.path.join(base, *parts), encoding="utf-8") as f:
        return f.read()


def slugs_of(base):
    root = os.path.join(base, "agents")
    return {d for d in os.listdir(root) if os.path.isdir(os.path.join(root, d))}


def brakes(cfg, policy):
    """Everything wrong with the brakes of a parsed feature-org config and its
    workspace policy, as strings."""
    bad = []
    agents = cfg.get("agents", {})
    if set(agents) != set(AGENTS):
        bad.append(f"agents are {sorted(agents)}")
    for slug, a in agents.items():
        c = a.get("adapter", {}).get("config", {})
        h = a.get("runtime", {}).get("heartbeat", {})
        env = c.get("env", {})
        if c.get("timeoutSec") != 3600:
            bad.append(f"{slug}: timeoutSec is {c.get('timeoutSec')!r}")
        if h.get("maxConcurrentRuns") != 1:
            bad.append(f"{slug}: maxConcurrentRuns is {h.get('maxConcurrentRuns')!r}")
        daily = h.get("maxDailyRuns")
        if not isinstance(daily, int) or daily < 1:
            bad.append(f"{slug}: maxDailyRuns is {daily!r}")
        if h.get("enabled") is not False:
            bad.append(f"{slug}: heartbeat timer is on")
        for var in ("AVALONIA_TELEMETRY_OPTOUT", "DOTNET_CLI_TELEMETRY_OPTOUT"):
            if env.get(var, {}).get("value") != "1":
                bad.append(f"{slug}: {var} is not 1")
        if a.get("role") != AGENTS.get(slug):
            bad.append(f"{slug}: role is {a.get('role')!r}")
        if c.get("model") != MODELS.get(slug):
            bad.append(f"{slug}: model is {c.get('model')!r}")
        if c.get("acpxPermissionMode") != "approve-all":
            bad.append(f"{slug}: permission mode is {c.get('acpxPermissionMode')!r}")
    strat = policy.get("workspaceStrategy", {})
    if policy.get("enabled") is not True or policy.get("defaultMode") != "isolated_workspace":
        bad.append("workspace policy is not an enabled isolated workspace")
    if strat.get("type") != "git_worktree":
        bad.append(f"workspace strategy is {strat.get('type')!r}")
    if not str(strat.get("branchTemplate", "")).startswith("feature/pc-"):
        bad.append(f"branch template is {strat.get('branchTemplate')!r}")
    if strat.get("baseRef") != "origin/develop":
        bad.append(f"baseRef is {strat.get('baseRef')!r}")
    routine = cfg.get("routines", {}).get("run-cb-features", {})
    if routine.get("concurrencyPolicy") != "coalesce_if_active":
        bad.append("routine does not coalesce")
    if cfg.get("projects", {}).get("orbweaver-develop", {}).get("leadAgentSlug") != LEAD:
        bad.append("project lead is not the product manager")
    return bad


def section(text, heading):
    """The body of a `## heading` section, up to the next `## `."""
    m = re.search(r"(?ms)^## " + re.escape(heading) + r"\n(.*?)(?=^## |\Z)", text)
    return m.group(1) if m else ""


def picks_by_branch(text, prefix):
    """True when the text tells the reader to act only on PRs whose head branch
    starts with the prefix, which is what a shared App login needs."""
    return f"head branch starts `{prefix}`" in text


def personas_shared(feature_slugs, others):
    return set(feature_slugs) & set(others)


class YamlSafetyTests(unittest.TestCase):
    def test_package_yaml_is_safe_for_paperclips_reader(self):
        self.assertEqual(bug.lint(read(".paperclip.yaml")), [])

    def test_lint_catches_each_known_failure_and_the_real_cron_passes(self):
        # Negative controls: the lint this relies on rejects each shape.
        self.assertTrue(bug.lint("a:\n  b: &anchor\n    c: 1\n"))
        self.assertTrue(bug.lint("a:\n  enabled: false  # why\n"))
        self.assertTrue(bug.lint("a:\n  cmd: run: now\n"))
        # The real cron has stars and commas and must not read as an alias.
        self.assertIn('cronExpression: "15,45 * * * *"', read(".paperclip.yaml"))
        self.assertEqual(bug.lint('x:\n  cronExpression: "15,45 * * * *"\n'), [])
        # ...and an unquoted one would be a failure the lint can see.
        self.assertTrue(bug.lint('x:\n  cronExpression: 15,45 * * * *: x\n'))

    def test_schema_version_present(self):
        self.assertIn("schemaVersion: 7\n", read(".paperclip.yaml"))
        self.assertTrue(read(".paperclip.yaml").startswith("# Paperclip-specific"))


class BrakeTests(unittest.TestCase):
    def setUp(self):
        self.text = read(".paperclip.yaml")
        self.cfg = bug.parse(self.text)
        self.policy_text = read("host", "project-workspace-policy.json")
        self.policy = json.loads(self.policy_text)

    def test_every_brake_is_present(self):
        self.assertEqual(brakes(self.cfg, self.policy), [])

    def test_each_brake_fails_when_removed_or_loosened(self):
        for old, new, label, in_policy in [
            ("timeoutSec: 3600", "timeoutSec: 7200", "timeout", False),
            ("maxConcurrentRuns: 1", "maxConcurrentRuns: 4", "concurrency", False),
            ("maxDailyRuns: 120", "maxDailyRuns: 0", "daily runs", False),
            ("AVALONIA_TELEMETRY_OPTOUT:", "AVALONIA_TELEMETRY_OPTOUT_X:", "avalonia opt-out", False),
            ("DOTNET_CLI_TELEMETRY_OPTOUT:", "DOTNET_CLI_TELEMETRY_OPTOUT_X:", "dotnet opt-out", False),
            ("concurrencyPolicy: coalesce_if_active", "concurrencyPolicy: always_enqueue", "routine", False),
            ("enabled: false", "enabled: true", "heartbeat timer", False),
            ("model: claude-opus-5-5", "model: claude-sonnet-5-5", "lead model", False),
            ("leadAgentSlug: idris-belanger", "leadAgentSlug: wren-asare", "project lead", False),
            ('"git_worktree"', '"project_primary"', "workspace strategy", True),
            ("feature/pc-{{slug}}", "bugfix/pc-{{slug}}", "branch template", True),
            ('"origin/develop"', '"origin/main"', "base ref", True),
        ]:
            with self.subTest(label):
                src = self.policy_text if in_policy else self.text
                self.assertIn(old, src)
                mutated = src.replace(old, new, 1)
                cfg, pol = (self.cfg, json.loads(mutated)) if in_policy else (bug.parse(mutated), self.policy)
                self.assertTrue(brakes(cfg, pol), label)

    def test_lead_and_architect_run_on_opus_the_rest_on_sonnet_with_the_bug_orgs_ids(self):
        models = {s: a["adapter"]["config"]["model"] for s, a in self.cfg["agents"].items()}
        self.assertEqual(models, MODELS)
        # The ids are the ones the bug org already uses, not new spellings.
        bug_cfg = bug.parse(read(".paperclip.yaml", base=BUG_PKG))
        bug_ids = {a["adapter"]["config"]["model"] for a in bug_cfg["agents"].values()}
        self.assertEqual(set(models.values()), bug_ids)

    def test_yaml_stays_clean_for_the_agent_safe_import_route(self):
        tail = self.text.split("projects:")[1].split("orbweaver-develop:")[1]
        self.assertNotIn("executionWorkspacePolicy", tail.replace("# ", ""))
        for forbidden in ("setupCommand", "cleanupCommand", "executionWorkspaceSettings", "assigneeAdapterOverrides"):
            self.assertNotIn(forbidden + ":", self.text)
        bad = self.text.replace("    leadAgentSlug: idris-belanger\n",
                                "    leadAgentSlug: idris-belanger\n    executionWorkspacePolicy:\n      enabled: true\n")
        self.assertIn("executionWorkspacePolicy:", bad.split("orbweaver-develop:")[1])
        self.assertEqual(self.text.count("kind: schedule"), 1)

    def test_agent_set_is_a_pm_an_architect_two_engineers_and_qa(self):
        roles = sorted(a["role"] for a in self.cfg["agents"].values())
        self.assertEqual(roles, ["engineer", "engineer", "engineer", "pm", "qa"])
        self.assertEqual(self.cfg["agents"][LEAD]["role"], "pm")

    def test_agent_files_match_the_config_and_name_the_skill(self):
        for slug, role in AGENTS.items():
            doc = read("agents", slug, "AGENTS.md")
            self.assertIn(f"slug: {slug}\n", doc)
            self.assertIn(f"role: {role}\n", doc)
            self.assertIn("  - cb-feature\n", doc)
        self.assertIn("reportsTo: null\n", read("agents", LEAD, "AGENTS.md"))
        for slug in set(AGENTS) - {LEAD}:
            self.assertIn(f"reportsTo: {LEAD}\n", read("agents", slug, "AGENTS.md"))

    def test_routine_task_exists_names_the_project_and_gives_each_pass_a_worktree(self):
        task = read("tasks", "run-cb-features", "TASK.md")
        self.assertIn(f"assignee: {LEAD}", task)
        self.assertIn("project: orbweaver-develop", task)
        self.assertIn("orbweaver-develop", self.cfg["projects"])
        self.assertIn("run-cb-features", self.cfg["routines"])
        self.assertTrue(bug.pass_title_is_per_fire(task))
        self.assertFalse(bug.pass_title_is_per_fire(task.replace(" {{timestamp}}", "")))
        self.assertFalse(bug.pass_title_is_per_fire(task.replace("{{timestamp}}", "{{date}}")))
        self.assertIn("One worktree per pass", read("README.md"))

    def test_the_routine_is_offset_from_the_bug_orgs(self):
        feature = self.cfg["routines"]["run-cb-features"]["triggers"][0]["cronExpression"]
        bugfix = bug.parse(read(".paperclip.yaml", base=BUG_PKG))["routines"]["fix-cb-bugs"]["triggers"][0]["cronExpression"]
        self.assertNotEqual(feature, bugfix)
        minutes = lambda c: set(c.split()[0].split(","))
        self.assertFalse(minutes(feature) & {"0", "30", "*/30"})


class PersonaTests(unittest.TestCase):
    def test_no_persona_is_shared_with_the_bug_or_triage_org(self):
        mine = slugs_of(PKG)
        self.assertEqual(mine, set(AGENTS))
        bug_slugs, triage_slugs = slugs_of(BUG_PKG), slugs_of(TRIAGE_PKG)
        # Both neighbours are really read: an empty set would pass vacuously.
        self.assertGreaterEqual(len(bug_slugs), 4)
        self.assertGreaterEqual(len(triage_slugs), 4)
        self.assertEqual(personas_shared(mine, bug_slugs), set())
        self.assertEqual(personas_shared(mine, triage_slugs), set())

    def test_the_names_inside_the_files_are_not_shared_either(self):
        def names(base):
            out = set()
            for s in slugs_of(base):
                m = re.search(r"(?m)^name: (.+)$", read("agents", s, "AGENTS.md", base=base))
                out.add(m.group(1).strip())
            return out
        mine = names(PKG)
        self.assertEqual(len(mine), 5)
        self.assertEqual(mine & names(BUG_PKG), set())
        self.assertEqual(mine & names(TRIAGE_PKG), set())
        # The same persona under the display name is caught.
        self.assertTrue((mine | {"Tamsin Oyelaran"}) & names(BUG_PKG))

    def test_the_check_detects_a_shared_slug(self):
        # Negative controls: one borrowed from each neighbour, and a clash with
        # the set of the other org, are both seen.
        mine = set(AGENTS)
        self.assertEqual(personas_shared(mine | {"tamsin-oyelaran"}, slugs_of(BUG_PKG)), {"tamsin-oyelaran"})
        self.assertEqual(personas_shared(mine | {"nadia-okafor"}, slugs_of(TRIAGE_PKG)), {"nadia-okafor"})
        self.assertEqual(personas_shared(mine, {"idris-belanger"}), {LEAD})

    def test_the_other_two_orgs_do_not_share_one_with_each_other(self):
        # The premise of the check above: the existing two are already disjoint.
        self.assertEqual(slugs_of(BUG_PKG) & slugs_of(TRIAGE_PKG), set())


class CompanyIdentityTests(unittest.TestCase):
    """The company name, slug and routine are this org's own, so importing it
    beside the other two never lands on one of theirs."""

    @staticmethod
    def identity(base, routine_hint=None):
        head = read("COMPANY.md", base=base)
        name = re.search(r"(?m)^name: (.+)$", head).group(1).strip()
        slug = re.search(r"(?m)^slug: (.+)$", head).group(1).strip()
        routines = set(bug.parse(read(".paperclip.yaml", base=base))["routines"])
        return {"name": name, "slug": slug, "routines": routines}

    @staticmethod
    def shared(a, b):
        return ({k for k in ("name", "slug") if a[k] == b[k]} | {"routine:" + r for r in a["routines"] & b["routines"]})

    def test_company_is_orbweaver_features_with_one_routine(self):
        mine = self.identity(PKG)
        self.assertEqual(mine["name"], "Orbweaver Features")
        self.assertEqual(mine["slug"], "orbweaver-features")
        self.assertEqual(mine["routines"], {"run-cb-features"})

    def test_nothing_is_shared_with_the_bug_or_triage_org(self):
        mine = self.identity(PKG)
        for base in (BUG_PKG, TRIAGE_PKG):
            other = self.identity(base)
            self.assertTrue(other["routines"], "the neighbour's routines are really read")
            with self.subTest(other["slug"]):
                self.assertEqual(self.shared(mine, other), set())

    def test_the_check_sees_a_shared_name_slug_or_routine(self):
        mine = self.identity(PKG)
        bugorg = self.identity(BUG_PKG)
        self.assertEqual(self.shared(dict(mine, name=bugorg["name"]), bugorg), {"name"})
        self.assertEqual(self.shared(dict(mine, slug=bugorg["slug"]), bugorg), {"slug"})
        borrowed = dict(mine, routines=mine["routines"] | bugorg["routines"])
        self.assertEqual(self.shared(borrowed, bugorg), {"routine:fix-cb-bugs"})

    def test_the_package_carries_no_company_id(self):
        # A package that names an id would import onto somebody else's company.
        for dirpath, _, files in os.walk(PKG):
            for f in files:
                text = read(os.path.relpath(os.path.join(dirpath, f), PKG))
                for line in text.splitlines():
                    self.assertNotRegex(line, r"(?i)\bcompany_?id\b\s*[:=]", os.path.join(dirpath, f))
        self.assertRegex("companyId: 1234", r"(?i)\bcompany_?id\b\s*[:=]")


SECRET_PATTERNS = (r"gh[pousr]_[A-Za-z0-9]{20,}", r"github_pat_[A-Za-z0-9_]{20,}", r"xox[abprs]-[A-Za-z0-9-]{10,}",
                   r"sk-[A-Za-z0-9]{20,}", r"-----BEGIN [A-Z ]*PRIVATE KEY-----", r"(?i)bearer\s+[A-Za-z0-9._-]{20,}",
                   r"AKIA[0-9A-Z]{16}", r"(?i)(?:token|secret|password|api[_-]?key)\s*[:=]\s*[\"']?[A-Za-z0-9+/_-]{24,}")


def secrets_in(text):
    return [p for p in SECRET_PATTERNS if re.search(p, text)]


class NoSecretsTests(unittest.TestCase):
    def test_no_file_in_the_package_holds_a_secret(self):
        seen = 0
        for dirpath, _, files in os.walk(PKG):
            for f in files:
                seen += 1
                path = os.path.join(dirpath, f)
                with self.subTest(os.path.relpath(path, PKG)):
                    self.assertEqual(secrets_in(read(os.path.relpath(path, PKG))), [])
        self.assertGreaterEqual(seen, 12, "the walk really found the package")

    def test_the_scan_catches_each_shape(self):
        for sample in ("ghs_" + "a1B2c3D4e5F6g7H8i9J0k1", "github_pat_" + "A" * 30, "xoxb-" + "1234567890-abcdef",
                       "sk-" + "a" * 24, "-----BEGIN " + "RSA PRIVATE KEY-----", "Bearer " + "abcdefghij0123456789xyz",
                       "AKIA" + "ABCDEFGHIJKLMNOP", "token: " + "abcdefghijklmnopqrstuvwxyz012345"):
            with self.subTest(sample[:8]):
                self.assertTrue(secrets_in(sample))
        # Ordinary prose and the variable names the skill uses are not secrets.
        self.assertEqual(secrets_in("export GH_TOKEN=\"$BUGFIX_GH_TOKEN\"; never print the token"), [])


SKILL = read("skills", "cb-feature", "SKILL.md")
BUG_SKILL = read("skills", "cb-bugfix", "SKILL.md", base=BUG_PKG)


class SkillRuleTests(unittest.TestCase):
    def test_only_labelled_features_are_taken(self):
        for needle in ("issuetype = Feature AND status = Refinement AND labels = org-ready",
                       "issuetype = Feature AND status = Refinement AND assignee is EMPTY",
                       "**Only `Feature` tickets.**", "`org-ready` Features come first",
                       "an `org-ready` label is a person's priority, not a permission the org waits for",
                       "never adds `org-ready` anywhere"):
            with self.subTest(needle):
                self.assertIn(needle, SKILL)
        # Control: the bug skill's query is for Bugs and has no label.
        self.assertNotIn("labels = org-ready", BUG_SKILL)

    def test_it_never_takes_kawikas_or_another_teams_ticket(self):
        taken = section(SKILL, "Which tickets")
        self.assertIn("**Kawika Miller's**", taken)
        self.assertIn("another team has claimed", taken)
        self.assertIn("whose **title** names the key", taken)
        self.assertIn("CB-324 and CB-325", taken)
        self.assertIn("needs a **secret** or a **purchase**", taken)
        self.assertNotIn("Kawika", BUG_SKILL)
        self.assertIn("Take a Kawika Miller ticket or PR, or another team's.", section(SKILL, "Never"))

    def test_at_most_three_unapproved_drafts(self):
        drafts = section(SKILL, "Drafts")
        self.assertIn("**At most three unapproved drafts exist at a time**", drafts)
        self.assertIn("labels = org-draft AND labels != org-ready", SKILL)
        self.assertIn("Drafts are takeable like any unassigned Refinement Feature", drafts)
        self.assertIn("a missing tool is never a reason to idle", drafts)
        self.assertIn("the problem and who has it", drafts)
        self.assertIn("local, remote and phone", drafts)
        self.assertIn("acceptance criteria", drafts)
        self.assertNotIn("**At most three unapproved drafts", section(SKILL, "Limits"))
        # The lead's file carries the same cap.
        self.assertIn("only when both queries had nothing takeable", read("agents", LEAD, "AGENTS.md"))

    def test_all_scope_questions_go_in_one_comment_with_recommendations_before_code(self):
        q = section(SKILL, "Asking the scope questions")
        for needle in ("**Every open scope question goes in one comment, each with a recommendation, before any code.**",
                       "`[feature-org] questions`", "Recommendation:", "Cost:",
                       "Answers are final", "One comment, once.", "does not add a second round"):
            with self.subTest(needle):
                self.assertIn(needle, q)
        self.assertIn("Post a second set of questions", section(SKILL, "Never"))

    def test_the_architect_stage_runs_only_for_three_reasons(self):
        r = section(SKILL, "Roles and the architect stage")
        for needle in ("a new subsystem", "a contract someone else reads", "a shape nobody has found yet",
                       "**Otherwise it does not run**", "spawns the engineer and QA together"):
            with self.subTest(needle):
                self.assertIn(needle, r)
        self.assertIn("`[feature-org] architect`", r)
        self.assertIn("Review: ok", r)
        # The architect's own file reviews once, against the plan.
        arch = read("agents", ARCHITECT, "AGENTS.md")
        self.assertIn("review the PR once against your plan", arch)
        self.assertIn("`[feature-org] architect`", arch)
        self.assertNotIn("transitionJiraIssue", arch)

    def test_one_feature_in_flight_and_the_limits_are_stated_once(self):
        limits = section(SKILL, "Limits")
        for needle in ("one feature", "**three fix rounds**", "**one working day**", "eight hours",
                       "480 minutes", "**three rebases**", "less paused time", "$BUGFIX_SPOOL/pauses.json"):
            with self.subTest(needle):
                self.assertIn(needle, limits)
        self.assertIn("**One feature is in flight at a time.**", section(SKILL, "One feature in flight"))
        # Stated once: the numbers appear in no other section.
        rest = SKILL.replace(limits, "")
        for number in ("three fix rounds", "480 minutes", "eight hours"):
            with self.subTest("once " + number):
                self.assertNotIn(number, rest)
        # Control: the check can see the numbers where they are stated.
        for number in ("three fix rounds", "480 minutes", "eight hours"):
            self.assertIn(number, limits)
        # Control: the bug org's skill states two rounds and ninety minutes, not these.
        self.assertNotIn("three fix rounds", BUG_SKILL)
        self.assertNotIn("480 minutes", BUG_SKILL)

    def test_the_pause_arithmetic_matches_the_bug_orgs_with_the_new_limit(self):
        limits = section(SKILL, "Limits")
        for step in ("max(paused_at, claimed)", "min(resumed_at, now)", "`now` when null",
                     "`now - claimed - paused_minutes`"):
            with self.subTest(step):
                self.assertIn(step, limits)
        self.assertIn("claimed", read("agents", LEAD, "AGENTS.md"))

    def test_putting_a_ticket_back_keeps_the_branch_and_is_done_never_cancelled(self):
        back = section(SKILL, "Putting a ticket back")
        for needle in ("`[feature-org] stopped:`", "keep the branch", "`done` with that sentence", "**never `cancelled`**", "`cancelled` is a release"):
            with self.subTest(needle):
                self.assertIn(needle, back)
        rel = section(SKILL, "Claiming and releasing")
        self.assertIn("never delete the branch", rel)
        self.assertIn("the branch name with its last commit sha", rel)
        self.assertIn("set the engineer's Paperclip issue to `cancelled`", rel)
        # Engineers are never told to settle a ticket.
        for slug in (ENG1, ENG2):
            self.assertNotIn("cancelled", read("agents", slug, "AGENTS.md"))
        self.assertIn('{"status": "cancelled"}', read("agents", LEAD, "AGENTS.md"))
        self.assertIn('{"status": "done"}', read("agents", LEAD, "AGENTS.md"))

    def test_the_branch_prefix_and_comment_marker_are_the_feature_orgs_and_never_the_bug_orgs(self):
        # BUGFIX_* is deliberately absent: inside a run the names stay BUGFIX_*
        # because the shims are shared (ruling 5), pinned in the next test.
        # orbweaver-bugfix is absent too: the App and its bot login are shared
        # with the bug org (pinned in the shared-App test).
        leaks = ("bugfix/pc-", "[bugfix-org]", "cb-bugfix")
        # The one place the bug org's prefix may appear is where it is named as
        # the other org's, so a PR is never taken by author alone.
        allowed = ("a `bugfix/pc-` one is the bug org's", "`bugfix/pc-` there",
                   "`[feature-org]`, `[bugfix-org]`, `[triage]`,",
                   "A `bugfix/pc-` PR is never merged, closed, reviewed or commented on by you.")
        def scrubbed(text):
            for phrase in allowed:
                text = text.replace(phrase, "")
            return text
        files = [("skill", scrubbed(SKILL)), ("readme", scrubbed(read("README.md"))), ("company", read("COMPANY.md"))]
        files += [(s, scrubbed(read("agents", s, "AGENTS.md"))) for s in AGENTS]
        for name, text in files:
            for leak in leaks:
                if name == "readme" and leak == "cb-bugfix":
                    continue  # the README names the bug org's shims on purpose
                with self.subTest(f"{name} {leak}"):
                    self.assertNotIn(leak, text)
        # Control: the same scan does find them in the bug org's skill.
        for leak in ("bugfix/pc-", "[bugfix-org]"):
            self.assertIn(leak, BUG_SKILL)
        # Control: the allowance is exactly those phrases; one more mention is caught.
        self.assertIn("bugfix/pc-", scrubbed(SKILL + " push to bugfix/pc-x"))
        self.assertNotIn("bugfix/pc-", scrubbed(SKILL))
        self.assertIn("`feature/pc-<change>`", SKILL)
        self.assertIn("[feature-org]", SKILL)

    def test_the_app_is_shared_and_prs_are_recognised_by_head_branch_never_by_login(self):
        readme = read("README.md")
        self.assertIn("There is no second GitHub App.", readme)
        self.assertIn("`orbweaver-bugfix[bot]`", readme)
        self.assertIn("'user.name=orbweaver-bugfix[bot]'", SKILL)
        for text in (SKILL, readme, read("COMPANY.md")):
            self.assertNotRegex(text, r"(?i)feature org's (own )?(GitHub )?App\b|feature App\b|own App token")
        # The login is shared, so each side picks its PRs by head branch.
        self.assertTrue(picks_by_branch(read("agents", LEAD, "AGENTS.md"), "feature/pc-"))
        self.assertIn("a PR is this org's only when its head branch starts `feature/pc-`", SKILL)
        self.assertIn("never by author alone", readme)
        # Controls: the login-only form, and a branch rule for the wrong prefix, fail.
        login_only = "gh pr list --repo X --author app/orbweaver-bugfix --state open"
        self.assertFalse(picks_by_branch(login_only, "feature/pc-"))
        self.assertFalse(picks_by_branch(read("agents", LEAD, "AGENTS.md"), "bugfix/pc-"))

    def test_the_org_acts_only_on_tickets_it_claimed_and_every_one_has_an_outcome(self):
        outside = section(SKILL, "Features outside Refinement")
        for needle in ("**The org acts only on a ticket carrying its own `[feature-org] claimed` comment.**",
                       "not the org's business: never moved, never commented on, and not in the report",
                       "**Settled today.**", "**The org is working it.**", "**Merged.**",
                       "no comment after the merge that does not start `[feature-org]`", "status CHANGED AFTER -<m>m",
                       "an older non-terminal one is left over from a stopped pass",
                       "**`org-ready` was removed by a person.** That is Warren's stop order.",
                       "close any open PR, keep every branch", "`[feature-org] stopped: org-ready removed; <repository> PR #<n> merged at <sha>`",
                       "**The org's lost claim.**", "never `cancelled`", "The third loss is a release", "**Nothing else.**",
                       "whose head branch starts `feature/pc-`"):
            with self.subTest(needle):
                self.assertIn(needle, outside)
        outcomes = section(SKILL, "Every ticket gets an outcome")
        for needle in ("**Put back, next try.**", "retaken by the first pass **six hours** after that comment",
                       "the retake takes a route the stop sentence did not",
                       "A ticket is never left waiting for a person to comment.",
                       "**Stopped by a person.**", "That is an order, not a wait.", "**Out of the org's reach**"):
            with self.subTest(needle):
                self.assertIn(needle, outcomes)
        self.assertNotIn("retaken only after a newer comment from a person", outcomes)
        self.assertEqual(len(re.findall(r"(?m)^\d+\. \*\*", outcomes)), 9)
        self.assertNotIn("Not the org's", outcomes)
        # The settle move is only for a claimed ticket, and the 72-hour rule is only for settling.
        table = section(SKILL, "Transitions: only the lead")
        self.assertIn("only a ticket carrying the org's `claimed` comment", table)
        self.assertIn("that never stops taking a ready ticket", table)
        # Control: the lead's file points at the section and says unclaimed tickets are not its own.
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("carrying the org's own `[feature-org] claimed` comment", lead)
        self.assertIn("Every other ticket the query returns is not yours", lead)

    def test_mobile_access_not_live_is_a_wait_never_a_put_back(self):
        two = section(SKILL, "Two repositories, one code base")
        for needle in ("is **not claimed**: outcome 4, no Jira write",
                       "**If access drops after the claim,** the ticket stays claimed and nothing is put back or released",
                       "`[feature-org] paused: mobile access not live at <UTC>`", "`[feature-org] resumed: mobile access live at <UTC>`",
                       "leaves that span out of the working day"):
            with self.subTest(needle):
                self.assertIn(needle, two)
        self.assertNotIn("stopped: mobile access not live", SKILL)
        outcomes = section(SKILL, "Every ticket gets an outcome")
        self.assertIn("**Waiting on mobile access.**", outcomes)
        self.assertIn("Not claimed; no write.", outcomes)
        # The paused span is part of the Limits arithmetic.
        self.assertIn("`[feature-org] paused: mobile access not live at <UTC>`", section(SKILL, "Limits"))

    def test_a_half_merged_feature_is_never_released_and_finishing_it_comes_first(self):
        two = section(SKILL, "Two repositories, one code base")
        self.assertIn("**A feature with one PR merged is never released.**", two)
        self.assertIn("It stays claimed in Development, and finishing the second PR comes before anything else.", two)
        self.assertIn("`[feature-org] stopped: half merged;", two)
        self.assertIn("continue from branch <name> at <sha>", two)
        self.assertIn("a retake starts there (**Continuing kept work**)", two)
        self.assertNotIn("the ticket is released with that said", two)
        self.assertIn("**A feature with one of its two PRs merged is here until the second is merged (unless outcome 2 stopped it)**",
                      section(SKILL, "Features outside Refinement"))
        # The retake rule exists and is for the feature org's own branches.
        kept = section(SKILL, "Continuing kept work")
        for needle in ("its name starts `feature/pc-`", "git checkout -B <branch> origin/<branch>", "`--force-with-lease`",
                       "`continuing kept work`", "no PR from it is open"):
            with self.subTest(needle):
                self.assertIn(needle, kept)

    def test_questions_are_numbered_and_never_wait_for_an_answer(self):
        q = section(SKILL, "Asking the scope questions")
        self.assertIn("Answer by number, in one or more comments; a comment answers only the numbers it names or clearly answers, and the rest stay open.", q)
        self.assertRegex(q, r"(?m)^1\. <the question")
        self.assertRegex(q, r"(?m)^2\. \.\.\.")
        self.assertIn("**The org does not wait for the answers.**", q)
        self.assertIn("claims the ticket in the same pass and builds on its recommendations", q)
        later = section(SKILL, "A later answer")
        self.assertIn("**Questions never hold a ticket.**", later)
        self.assertIn("is a scope change", later)
        # Control: the resting state is gone everywhere, not renamed.
        self.assertNotIn("Resting while a question is open", SKILL)
        self.assertNotIn("No answer is a reason to guess", SKILL)

    def test_a_bracketed_agent_marker_is_never_a_persons_answer(self):
        later = section(SKILL, "A later answer")
        for marker in ("`[feature-org]`", "`[bugfix-org]`", "`[triage]`"):
            self.assertIn(marker, later)
        self.assertIn("because agents post under a person's Jira account", later)
        self.assertNotIn("anyone whose comment does not start `[feature-org]`", SKILL)

    def test_a_conflicting_pr_gets_a_rebase_task_then_a_fresh_qa_sha(self):
        qa = section(SKILL, "QA and merge")
        for needle in ("**A PR that conflicts with `develop`**", "`CONFLICTING`", "gets no CI",
                       "The lead reads `mergeable` on every open org PR each pass",
                       "counts the ticket's earlier rebase tasks and, if fewer than three, opens an engineer task to rebase (not a fix round)",
                       "`git push --force-with-lease` on that `feature/pc-` branch only",
                       "afterwards the lead gives QA a fresh task at the new sha: an old verdict never carries over"):
            with self.subTest(needle):
                self.assertIn(needle, qa)
        self.assertIn("**three rebases** onto `develop` (a rebase is not a fix round, and a fourth conflict is a release)", section(SKILL, "Limits"))
        self.assertIn("counting the ticket's earlier rebase tasks first", read("agents", LEAD, "AGENTS.md"))
        # AGENTS.md points here instead of restating the rule.
        for slug in (ENG1, ENG2):
            doc = read("agents", slug, "AGENTS.md")
            self.assertIn("(skill, **QA and merge**)", doc)
            self.assertIn("--force-with-lease", doc)
            self.assertIn("and only that", doc)
        self.assertIn("as the skill's **QA and merge** says", read("agents", LEAD, "AGENTS.md"))
        # Control: force-pushing anything else is still forbidden.
        self.assertIn("never force-push anything else", SKILL)

    def test_finishing_beats_releasing_and_a_dead_run_is_not_a_fix_round(self):
        limits = section(SKILL, "Limits")
        for needle in ("**but finishing beats releasing**: first merge whatever meets every merge condition at the moment of the pass",
                       "a release closes a green PR",
                       "waits only on the machine proof is not released for time; it gets one more working day",
                       "**A run that dies with no product-code push is never a fix round, neither the first death nor the retry's:**",
                       "three dead runs in a row on one task is a release"):
            with self.subTest(needle):
                self.assertIn(needle, limits)
        self.assertNotIn("failed round, counted after", limits)
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("(finishing beats releasing)", lead)
        self.assertIn("count the failure as the skill's **Limits** says", lead)
        self.assertNotIn("count it as a failed round (skill", lead)

    def test_removing_org_ready_is_always_a_stop_and_is_tested_before_working_or_merging(self):
        outside = section(SKILL, "Features outside Refinement")
        order = [outside.index(m) for m in ("**Settled today.**", "**`org-ready` was removed by a person.**",
                                            "**The org is working it.**", "**Merged.**")]
        self.assertEqual(order, sorted(order))
        for needle in ("It is tested before anything else below and before any merge in the pass",
                       "whatever the ticket's tasks and PRs are doing", "it outranks finishing a half-merged feature",
                       "(unless outcome 2 stopped it)", "close any open PR, keep every branch",
                       "`[feature-org] stopped: org-ready removed; <repository> PR #<n> merged at <sha>`"):
            with self.subTest(needle):
                self.assertIn(needle, outside)
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("when `org-ready` has been removed, it is a stop", lead)
        self.assertLess(lead.index("when `org-ready` has been removed"), lead.index("Merge one now"))
        self.assertIn("except to stop it for a removed `org-ready` (outcome 2)", lead)
        # Control: the old "nothing is merged" qualifier is gone.
        self.assertNotIn("and nothing is merged", outside)

    def test_a_sixth_merge_condition_rereads_org_ready_and_the_extra_day_and_readding_are_pinned(self):
        qa = section(SKILL, "QA and merge")
        self.assertIn("6. The ticket still has `org-ready`, re-read at the moment of merging", qa)
        self.assertIn("a ready PR is not merged after it", qa)
        self.assertEqual(len(re.findall(r"(?m)^[1-9]\. ", qa.split("**The lead merges**")[1].split("Never merge without")[0])), 6)
        # Control: dropping the condition is caught by the needle above.
        self.assertNotIn("6. The ticket still has `org-ready`", qa.replace("6. The ticket still has `org-ready`", ""))
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("apply it before you merge or hand out a rebase", lead)
        limits = section(SKILL, "Limits")
        self.assertIn("which starts when the first ends, is another 480 minutes less paused time, and happens once per claim (960 minutes less paused time in all)", limits)
        outcomes = section(SKILL, "Every ticket gets an outcome")
        self.assertIn("The newest `[feature-org]` comment is `stopped: org-ready removed` and the ticket still lacks `org-ready`", outcomes)
        self.assertIn("When `org-ready` is back, it is retaken from the kept branch", outcomes)
        readme = read("README.md")
        self.assertIn("this file does not repeat the numbers", readme)
        self.assertNotRegex(readme, r"(?i)\b(one|two|three|four|\d+) (rebases?|fix rounds?|working days?)\b")

    def test_the_wording_a_stop_writes_is_the_wording_the_retake_reads(self):
        phrase = "<repository> PR #<n> merged at <sha>"
        two = section(SKILL, "Two repositories, one code base")
        outside = section(SKILL, "Features outside Refinement")
        kept = section(SKILL, "Continuing kept work")
        # Both stops write the phrase, and the retake reads exactly it.
        self.assertIn("`[feature-org] stopped: half merged; " + phrase, two)
        self.assertIn("`[feature-org] stopped: org-ready removed; " + phrase, outside)
        self.assertIn("**Any `[feature-org] stopped:` comment that names an already merged PR**", kept)
        self.assertIn("(written `" + phrase + "` by both the `half merged` stop and the `org-ready removed` stop)", kept)
        self.assertIn("keeps that merge and continues only the other repository's branch", kept)
        self.assertIn("A stopped engineer's task is settled `done` and he pushes nothing to the branch after the stop.", kept)
        # Control: a stop that wrote some other wording would not be read.
        self.assertNotIn("PR #<n> merged at <sha>", kept.replace(phrase, ""))

    def test_a_rebase_task_permits_the_force_push_and_a_fourth_conflict_is_a_release_that_nothing_outranks(self):
        qa = section(SKILL, "QA and merge")
        self.assertIn("That task permits `git push --force-with-lease` on that `feature/pc-` branch only", qa)
        self.assertIn("Separately, a fourth conflict on one ticket is a release (**Limits**): a conflicting PR cannot merge, so nothing else outranks it.", qa)
        self.assertNotIn("merge wins if the PR is otherwise green", SKILL)
        self.assertNotIn("a fourth conflict is a release (**Limits**, and", qa)

    def test_qa_names_the_checks_of_the_prs_own_repository(self):
        qa = section(SKILL, "QA and merge")
        self.assertIn("the checks its repository's row requires", qa)
        self.assertIn("`relay`, `contracts` and `tools`", qa)
        self.assertIn("never one repository's checks for the other's", qa)
        self.assertIn("`relay`, `contracts` and `tools`", read("agents", QA, "AGENTS.md"))

    def test_blocked_children_are_settled_done_by_the_lead_never_cancelled(self):
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("when the warden names a QA or architect child blocked with its answer posted, settle it", lead)
        self.assertIn("never `cancelled`; and when you put a ticket back or release it, settle its open QA and architect tasks `done` too", lead)
        self.assertIn("settle any open QA or architect task of the ticket `done` too", section(SKILL, "Putting a ticket back"))
        self.assertIn("Any open QA or architect task of the ticket is settled `done`, never `cancelled`", section(SKILL, "Claiming and releasing"))

    def test_names_inside_a_run_stay_bugfix_because_the_shims_are_shared(self):
        for needle in ("$BUGFIX_SPOOL", "$BUGFIX_GH_TOKEN"):
            with self.subTest(needle):
                self.assertIn(needle, SKILL)
                self.assertIn(needle, BUG_SKILL)
        for name, text in (("skill", SKILL), ("readme", read("README.md")), ("company", read("COMPANY.md"))):
            with self.subTest("no FEATURE_ variable in " + name):
                self.assertNotRegex(text, r"\$?FEATURE_[A-Z]")
        # Control: the scan would see one.
        self.assertRegex(SKILL.replace("$BUGFIX_SPOOL", "$FEATURE_SPOOL"), r"\$?FEATURE_[A-Z]")
        self.assertIn("`bugfix-tokens` folder", read("README.md"))

    def test_the_feature_org_never_edits_a_workflow_in_either_repository(self):
        taken = section(SKILL, "Which tickets")
        self.assertIn("a **workflow change other than a job's time limit**", taken)
        self.assertIn("The org never edits a workflow file in either repository.", taken)
        self.assertIn("A job's time limit is changed through the warden", taken)
        self.assertIn("Edit `.github/workflows/` or `.github/actions/` in either repository (a job's time limit goes through the warden", section(SKILL, "Never"))
        self.assertIn('{"verb": "workflow_timeout"', section(SKILL, "Nothing waits on a person"))
        self.assertNotIn("BUGFIX_GH_WORKFLOW_TOKEN", SKILL)
        self.assertNotIn("uses `$BUGFIX_GH_WORKFLOW_TOKEN`", read("README.md"))
        self.assertIn("never carries the workflows permission", section(SKILL, "GitHub access"))
        # Control: the bug org does have a workflow lane, so the absence is a choice.
        self.assertIn("BUGFIX_GH_WORKFLOW_TOKEN", BUG_SKILL)
        for slug in (ENG1, ENG2):
            self.assertIn("never edit a file under `.github/workflows/`", read("agents", slug, "AGENTS.md"))
        self.assertIn("never change a workflow file", read("agents", LEAD, "AGENTS.md"))

    def test_it_works_in_both_repositories_and_never_puts_a_ticket_back_for_mobile(self):
        two = section(SKILL, "Two repositories, one code base")
        for needle in ("`Uplift-Foundation/Orbweaver-Mobile`", "cloned at `mobile/`", "**A feature is never put back because it needs mobile;**",
                       "`relay`, `contracts` and `tools` green always", "`none (mobile repository)`",
                       "git -C mobile checkout -b", "`feature/pc-<change>`", "`$BUGFIX_SPOOL/access.json`",
                       "`Waiting on mobile access`", "one ticket with two PRs", "**Never on mobile:**", "no real phone or Watch"):
            with self.subTest(needle):
                self.assertIn(needle, two)
        self.assertNotIn("the mobile repository, which the feature org does not hold", SKILL)
        self.assertNotIn("Mobile access not live yet", SKILL)
        self.assertIn("Waiting on mobile access:", section(SKILL, "The pass report ends with counts"))
        self.assertIn("`$BUGFIX_SPOOL/rerun-mobile-<PR number>.json`", section(SKILL, "A red check your change did not cause"))
        self.assertIn("--repo <the PR's repository>", section(SKILL, "QA and merge"))
        # Control: the table is the bug org's shape, not a new one.
        self.assertIn("relay`, `contracts` and `tools` green always", BUG_SKILL)
        self.assertNotIn("`bugfix/pc-<change>`", two)

    def test_pool_threshold_and_paused_import_are_stated(self):
        readme = read("README.md")
        self.assertIn("**Pool threshold 70%**", readme)
        self.assertIn("Import it **paused**", readme)
        # The bug org's 90% is named only as the contrast, never as this org's setting.
        self.assertEqual(readme.count("90%"), 1)

    def test_qa_comment_format(self):
        qa = section(SKILL, "QA and merge")
        for needle in ("first line is exactly `[feature-org] QA`", "**both rids**", "`osx-arm64`", "`win-x64`",
                       "names the head sha", "`Verdict: merge` or `Verdict: fix`", "exactly one list",
                       "(not an approval"):
            with self.subTest(needle):
                self.assertIn(needle, qa)
        agent = read("agents", QA, "AGENTS.md")
        for needle in ("[feature-org] QA", "osx-arm64", "win-x64", "Verdict: merge", "Verdict: fix", "A comment, never an approval"):
            with self.subTest("agent " + needle):
                self.assertIn(needle, agent)
        # Control: the lead is not told to write QA's verdict.
        self.assertNotIn("Verdict: fix", read("agents", LEAD, "AGENTS.md"))

    def test_merge_conditions(self):
        qa = section(SKILL, "QA and merge")
        for needle in ("only when **all** hold", "ends `Verdict: merge`", "The merge gate for that repository",
                       "read by the lead, not taken from QA's word", "`Review: ok`", "touches no `.github/workflows/`",
                       "re-resolved at the moment of merging", "--squash",
                       "Never merge without QA's comment, with a red or pending check, or at a different sha"):
            with self.subTest(needle):
                self.assertIn(needle, qa)
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("all of the skill's merge conditions hold at the PR's current head sha", lead)

    def test_jira_moves_are_only_the_leads(self):
        table = section(SKILL, "Transitions: only the lead")
        self.assertIn("**Only the lead writes to Jira**", table)
        for move in ("Refinement to Development", "Development to Testing", "Testing to Done (`41`)",
                     "to Refinement (`11`)", "`[feature-org] claimed`", "`[feature-org] released`", "`[feature-org] stopped:`"):
            with self.subTest(move):
                self.assertIn(move, table)
        for slug in AGENTS:
            doc = read("agents", slug, "AGENTS.md")
            self.assertEqual("transitionJiraIssue" in doc, slug == LEAD, slug)
            self.assertEqual("createJiraIssue" in doc, False, slug)
        self.assertIn("`Feature`", read("agents", LEAD, "AGENTS.md"))
        for slug in set(AGENTS) - {LEAD, ARCHITECT}:
            self.assertIn("cannot comment on or transition a Jira ticket", read("agents", slug, "AGENTS.md"), slug)
        # The architect has no Jira write either: none of the verbs is in its file.
        for verb in ("transitionJiraIssue", "addOrEditJiraIssueComment", "createJiraIssue", "editJiraIssue"):
            self.assertNotIn(verb, read("agents", ARCHITECT, "AGENTS.md"))
        # Nobody but the lead touches a Bug or another team's ticket.
        self.assertIn("Move a ticket that is not a `Feature`, or one this org has not claimed.", section(SKILL, "Never"))

    def test_a_ticket_is_done_only_when_the_change_is_on_develop(self):
        self.assertIn("A ticket is Done when the change is on `develop`, never earlier.", SKILL)
        self.assertIn("An approved but unmerged PR stays in Testing.", SKILL)

    def test_the_finish_line_is_pointed_to_not_restated(self):
        head = SKILL.split("## Which tickets")[0]
        self.assertIn("The finish line is `CLAUDE.md`", head)
        self.assertIn("read from `origin/develop`", head)
        self.assertIn("does not restate it", head)
        # Not restated: the coverage tool and the lock-step numbers stay out.
        self.assertNotIn("coverlet", SKILL)
        self.assertNotIn("1050", SKILL)

    def test_the_real_machine_request_format_follows_the_bug_orgs(self):
        real = section(SKILL, "Real machines")
        for verb in ("machine_install", "machine_run", "machine_release"):
            self.assertIn('{"verb": "%s"' % verb, real)
            self.assertIn('{"verb": "%s"' % verb, BUG_SKILL)
        for needle in ("at most 45 minutes", "`result.json`, `stdout.txt` and `stderr.txt`", "`machine-spool/bad/`",
                       "never reused", "1 to 40 characters", "the machines need a person first",
                       "`ok: false` with `refused: null`", "never touch `/tmp/ow-install.lock`",
                       "**QA is the one install owner of a ticket.**", "negative control",
                       "three times the event's own cadence"):
            with self.subTest(needle):
                self.assertIn(needle, real)
        # The same request shapes, byte for byte, as the bug org's.
        for line in re.findall(r'(?m)^\{"verb": "machine_\w+".*\}$', real):
            self.assertIn(line, BUG_SKILL)

    def test_nothing_runs_on_a_phone_and_nobody_types_on_the_macbook(self):
        real = section(SKILL, "Real machines")
        self.assertIn("**Nothing runs on Warren's iPhone**", real)
        self.assertIn("A `machine_run` on `macbook` that would type or click is refused", real)
        self.assertIn("never run anything on a phone", read("agents", QA, "AGENTS.md"))
        self.assertNotIn("Nothing runs on a phone", BUG_SKILL)

    def test_the_pass_report_ends_with_counts_and_resting_lines_are_not_defects(self):
        rep = section(SKILL, "The pass report ends with counts")
        for line in ("Merged:", "In flight:", "Claimed this pass:", "Stopped by a person:", "Ready, queued:",
                     "Put back, next try:", "Out of reach:", "Waiting on mobile access:", "Settled:", "Waiting on another team:",
                     "Put back:", "Released:", "Drafts:", "Left untouched:"):
            with self.subTest(line):
                self.assertIn(line, rep)
        self.assertIn("**No line may say a ticket waits for a person**", rep)
        self.assertNotIn("Waiting on Warren", SKILL)
        self.assertNotIn("Not the org's", rep)
        self.assertIn("each one there is a defect of the pass", rep)

    def test_ticket_key_goes_on_the_first_description_line_never_the_title(self):
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("first line of the issue's description exactly `Ticket: CB-NNN`", lead)
        self.assertIn("never in the title", lead)
        self.assertIn("starts with the line `Ticket: CB-NNN`", SKILL)
        self.assertNotIn("Ticket: CB-NNN", read("agents", ENG1, "AGENTS.md"))

    def test_nobody_is_told_to_install_or_take_the_lock(self):
        for slug in AGENTS:
            doc = read("agents", slug, "AGENTS.md")
            self.assertRegex(doc, r"(?i)never (install|run `ssh`)|never install")
        self.assertIn("Install on any machine yourself", section(SKILL, "Never"))

    def test_engineers_build_through_the_remote_runner_and_never_on_the_mini(self):
        for slug in (ENG1, ENG2):
            doc = read("agents", slug, "AGENTS.md")
            self.assertIn("ow-remote", doc)
            self.assertIn("never on the mini", doc)
            self.assertIn("merged 4 report(s)", doc)
        self.assertIn("never run the build on the mini", SKILL)
        self.assertIn("`merged <N> report(s)` line must say 4", SKILL)

    def test_one_fix_round_per_batch_and_the_engineer_pushes_only_the_list(self):
        for slug in (ENG1, ENG2):
            self.assertIn("Push exactly that list in one commit and nothing else", read("agents", slug, "AGENTS.md"))
        self.assertIn("pushes exactly what the batch lists and nothing else", SKILL)

    def test_qa_never_detaches_its_own_worktree(self):
        self.assertIn("Never move your own worktree off its branch.", SKILL)
        self.assertIn("never your own on a detached HEAD", read("agents", QA, "AGENTS.md"))


class NoWaitTests(unittest.TestCase):
    def test_no_task_is_ever_blocked_on_the_board(self):
        # 20 Dec 2026: ORBA-136/137 sat blocked on "the board needs to Retry"
        # after their work merged another way, and their orbs read as waiting.
        for text in (SKILL, BUG_SKILL):
            self.assertIn("**No task is ever blocked on the board.**", text)
            self.assertIn("closes or cancels every task still open under it", text)

    """Nothing the org does waits on Warren or the lead (19 Dec 2026): a stop
    names its next try, questions never hold a ticket, a slow required job
    goes to the warden, and the report has no line for waiting on a person."""

    def setUp(self):
        self.rule = section(SKILL, "Nothing waits on a person")

    def test_the_rule_and_its_routes_are_in_the_skill(self):
        for needle in ("**No ticket, task or PR of this org ever waits for Warren, the lead or any other person.**",
                       "**Every stop names its next try.**", "; next try <UTC time>: <the route>",
                       "**A slow required job is not a blocker.**", '"verb": "workflow_timeout"',
                       "at most twice it and at most 120",
                       "**An input the org cannot make is made another way.**",
                       "**Out of reach is not waiting.**"):
            with self.subTest(needle):
                self.assertIn(needle, self.rule)

    def test_the_bug_org_carries_the_same_rule(self):
        self.assertEqual(self.rule, section(BUG_SKILL, "Nothing waits on a person"))

    def test_the_pass_never_blocks_on_an_answer(self):
        later = section(SKILL, "A later answer")
        self.assertIn("never uses `paperclip_block`", later)
        self.assertIn("never assigns a question to a board user", later)
        lead = read("agents", LEAD, "AGENTS.md")
        self.assertIn("You never wait for an answer", lead)
        for slug in set(AGENTS) - {LEAD}:
            doc = read("agents", slug, "AGENTS.md")
            self.assertNotIn("mark your task blocked.", doc.replace("Never mark your task blocked", ""))
        self.assertIn("Never mark your task blocked and never use `paperclip_block`", read("agents", ENG1, "AGENTS.md"))

    def test_the_routine_task_and_readme_say_the_same(self):
        self.assertIn("Nothing waits on a person", read("tasks", "run-cb-features", "TASK.md"))
        self.assertNotIn("resting state", read("tasks", "run-cb-features", "TASK.md"))
        self.assertIn("must not read a `Put back, next try` or `Out of reach` line as a stall", read("README.md"))

    def test_no_file_of_the_org_tells_it_to_wait_for_a_person(self):
        # Control for the whole change: the phrases the old rules used are gone.
        for path in ("skills/cb-feature/SKILL.md", "README.md", "COMPANY.md", "tasks/run-cb-features/TASK.md",
                     *[f"agents/{a}/AGENTS.md" for a in AGENTS]):
            doc = read(*path.split("/"))
            for phrase in ("Waiting on Warren", "until a person comments", "needs a person to look",
                           "Put back earlier, waiting", "Resting while a question is open"):
                with self.subTest(path=path, phrase=phrase):
                    self.assertNotIn(phrase, doc)


@unittest.skipIf(bug.BASH is None or bug.shutil.which("jq") is None,
                 "bash and jq are required (the hook fails open without jq)")
class PrBodyShapeTests(unittest.TestCase):
    def shape(self):
        m = re.search(r"```\n(CB-<number>.*?)```", SKILL, re.S)
        self.assertIsNotNone(m, "PR body template not found in the skill")
        return m.group(1).replace("CB-<number>", "CB-123")

    def test_template_in_the_skill_is_allowed_by_the_real_hook(self):
        self.assertEqual(bug.hook_decision(self.shape()), "allow")

    def test_hook_denies_the_template_with_each_part_removed(self):
        body = self.shape()
        for label, cut in [("key", ("CB-123", "")), ("verified", ("## Verified", "## V")),
                           ("not verified", ("## Not verified", "## N")),
                           ("installed on", ("Installed on:", "Where:"))]:
            with self.subTest(label):
                self.assertNotEqual(body.replace(*cut), body)
                self.assertEqual(bug.hook_decision(body.replace(*cut)), "deny")

    def test_template_asks_for_machines_used_or_none_with_a_reason(self):
        self.assertRegex(self.shape(), r"(?m)^Installed on: <each of windows, mini, macbook")
        self.assertIn('or "none" and why', self.shape())

    def test_template_leaves_room_for_the_phone_gap(self):
        self.assertIn("the phone surface and why no device was driven", self.shape())


if __name__ == "__main__":
    unittest.main()
