# Orbweaver Bug Fix - a Paperclip org (CB-455)

This directory is a [Paperclip](https://github.com/paperclipai/paperclip)
company package: four agents that take open `Bug` tickets from the CB board,
fix them in their own git worktrees, open PRs against `develop`, have QA review
them, merge them when both required CI checks are green, and move the ticket.
The plan and every reason behind a choice here is
`docs/plans/paperclip-bugfix-org-plan.md`; this file is the setup and the
honest state of what has been run.

| Agent | Role | Does |
| --- | --- | --- |
| Marisol Vandenberg | CTO, lead | selects and claims tickets, plans, merges, moves the ticket, releases it |
| Hana Moriyama | engineer | fixes one ticket in a worktree, opens the PR |
| Rafaela Quintero | engineer | the same, on the other ticket |
| Tamsin Oyelaran | QA | reviews one sha, posts the review comment naming both rids |

The personas are ones the triage org does not use, so no agent draws two orbs.
Their pictures live in `.profiles-assets/`, which is not checked in.

## Status: live on the mini around the clock since 2026-11-24

**Every host step below is done on the mini, and each was read back.**

- **Rulesets:** the three in `host/rulesets` are `active`.
- **GitHub App:** `orbweaver-bugfix` is owned by Uplift-Foundation and installed on Orbweaver only, with exactly the six permissions in plan section 2. `host/create_app.py` refuses any other set.
- **Warden:** running under launchd every five minutes from a detached `develop` checkout outside `~/.paperclip`, where no agent can write. It writes the company's `GITHUB_TOKEN`.
- **Claude connection:** "Claude (W Thompson)", shared with all four agents. All four passed Paperclip's verification and are `ready`.
- **Jira:** six read actions for every agent. Comment and transition are for the lead only, behind two `block` policies created before the actions were enabled.
- **Build env:** set for both engineers.

**The pilot carried one ticket through on 2026-11-24.** CB-343: claimed 17:33Z, PR #365 opened by the App, QA's review with a broken-on-purpose control, merged by the App at 18:20Z as `9515045`, ticket moved to Done, warden audit clean. That took 47 minutes, one fix round and five agent runs.

**It runs around the clock, on Warren's word.** Since 18:25Z the routine fires every 30 minutes, every day. The run caps are 120 for the lead and 48 for each of the others, and the warden's `max_runs_per_day` is 300. The other warden brakes are unchanged, including the pause after two released tickets in a row. A paused org stays paused until a person, or the lead of a session working on it, resumes it, except a pause made by the release brake alone, which the warden always lifts itself after 60 minutes (CB-484, see `host/README.md`).

**The App's lane, measured with its own installation token:**

- The token lists only `Uplift-Foundation/Orbweaver`.
- Creating and deleting `bugfix/pc-fixture-proof` were both accepted.
- Pushing `feature/pc-fixture-refused` and the tag `pc-fixture-refused` were both refused with GH013.

**Still unrun:** a stress dispatch from a spool request. The pilot's ticket was class 2. A worktree, `git`, `gh` and `dotnet` inside one, and the lead's merge and ticket moves were all measured by the pilot.

**Deviation from the plan:** appendix A.4 lists `tools/check-pr-body.sh`, the
body rules lifted out of `tools/require-team-sdlc.sh` and called by both. It was
not built. `tools/test-paperclip-bugfix-org.py` feeds the skill's PR template to
the real hook instead, with a control that the hook denies it without the
"Installed on" line, so the org's body shape is checked by the hook's own code
and cannot drift from it, but an agent has no script to check its body with
before `gh pr create`; the hook is what refuses a bad one.

**Import dry run, measured 2026-11-24 on the Mac mini** against the live
instance (Paperclip 2026.1117.0), `paperclipai company import paperclip/bugfix-org
--target new --include company,agents,projects,issues,tasks,skills --dry-run --yes --json`:
exit 0, `errors: []`, `warnings: []`, nothing written. The preview plans one
company, four agents, one project and one routine, all `create`. Read back from
its manifest, every field survived: each agent's role, title, `reportsTo` (the
three non-leads to marisol-vandenberg), model, `approve-all`, `timeoutSec: 3600`,
the three `env` bindings, `maxConcurrentRuns: 1` and the per-agent
`maxDailyRuns`; the `cb-bugfix` skill on each; the project's `git_repo`
workspace on `develop` and, while the policy was still in the YAML, its
`git_worktree` policy with `baseRef` `origin/develop` and `branchTemplate`
`bugfix/pc-{{slug}}` (see the next paragraph for why it left); the routine as
`coalesce_if_active`, `skip_missed` and a `0 10 * * 1-5` Pacific trigger, imported
**enabled** (hence setup step 1). Nothing was dropped or misread, so no field
needed changing. This says the package parses; it does not say a real import,
a worktree or a run works.

**Same dry run against the existing company, measured 2026-11-24**
(`--target existing -C f6845723-4ffd-4fab-bedc-db07c47b5bba`, the fixture company
being renamed "Orbweaver Bug Fix"). The first attempt **failed**:
`errors: ["Safe import does not allow project orbweaver-develop executionWorkspacePolicy."]`.
The CLI sends every existing-company import through Paperclip's agent-safe
route, which refuses a project's `executionWorkspacePolicy` (and workspace
`setupCommand`/`cleanupCommand`, task `executionWorkspaceSettings` and
`assigneeAdapterOverrides`, and non-schedule routine triggers); a `--target new`
import goes through the board route and had accepted it. So the worktree policy
moved out of `.paperclip.yaml` into `host/project-workspace-policy.json`, applied
after import (setup step 8). With that change both targets dry-run clean:
`errors: []`, `warnings: []`, the four agents, project and routine all `create`,
the agents with the same fields as above; the existing-company run reports the
company action as `none`, as it should. The policy JSON itself matches the
`projectExecutionWorkspacePolicySchema` keys in Paperclip's source; applying it
has **not** been run.

## Measured, assumed, and read from source

| Claim | Label |
| --- | --- |
| The YAML has no anchors, no trailing comments and no unquoted colon strings, by a reader of this repo's own | **measured** (the test), not run through Paperclip's reader |
| `heartbeat.maxConcurrentRuns` and `maxDailyRuns` are fields Paperclip's agent policy reads; `adapter.config.env` takes `{type: plain, value}` bindings; a project's `executionWorkspacePolicy.workspaceStrategy` takes `git_worktree`, `baseRef`, `branchTemplate` | **read from source** (Paperclip 2026.1117.0), not run on an import |
| `maxDailyRuns` gates assignment wakes | **measured** by Ines on the mini's live Paperclip, 2026-11-24: with a cap of 16 and three assignments, one run happened; the control with no cap ran all three. An earlier reading of `heartbeat/timer-policy` that it caps only timer heartbeats was wrong. **Deferred wakes are not dropped:** they fire when the cap resets at UTC midnight or when it is raised, so a backlog of assignments can burst later. The cap delays a burst, it does not end it. What stops a backlog burst is the warden's pause of the company (plan section 6) |
| The lead's `claude-opus-5-5` model id is accepted by the connection | **assumed**; the id appears in Paperclip's source and the import accepted it, which says nothing about the connection accepting it; the first real run settles that |
| `defaultMode: isolated_workspace` with the strategy realises one worktree per issue under the sandbox profile | **assumed** (A.7 row 2) |
| `git`, `gh` and `dotnet` run unprompted under `approve-all` with the opt-out variables set | **assumed** for a real run; `dotnet build` and four test classes passed in a shell under the profile (plan A.2, **measured**) |
| The profile's new deny stops a process under the profile creating the lock | **measured** on the MacBook, 2026-11-24: a copy of the rule with the lock's name swapped for a scratch name refused `touch` (`Operation not permitted`) while `touch` of another name in `/private/tmp` succeeded. The live lock path was deliberately not touched, and the live service profile has not been re-rendered, so this says nothing about the running service |
| The PR body shape in the skill passes `tools/require-team-sdlc.sh` | **measured**: the real hook allowed it, and denied it with the `Installed on` line removed |

## How "released" and "merged" show up in Paperclip

The host decides a ticket was released from Paperclip's API, not from what an
agent wrote. At the end of a ticket the lead sets the **engineer's Paperclip
issue** (the one titled with the change words, in the project "Orbweaver
develop") to `done` when the PR merged to `develop`, or to `cancelled` when it
released the ticket, with `PATCH /api/issues/<id>` through `call_api`. The
Jira comment `[bugfix-org] released` accompanies it for people. No label is
used. Until a ticket ends, that issue is `todo`, `in_progress` or `in_review`.
The status values are Paperclip's own (`ISSUE_STATUSES`, read from source); the
lead actually making that PATCH has not been run.

## The brakes (plan section 6)

Routine `coalesce_if_active`; `maxConcurrentRuns: 1`,
`timeoutSec: 3600` and `maxDailyRuns` (120 for the lead, 48 for each other
agent, since the org runs around the clock on Warren's word of 2026-11-24; they
bound a runaway, they are not a throttle. One ticket, CB-343, took three lead
runs, one engineer run and one QA run. The lead started at 3, which cannot
finish one ticket; it defers wakes rather than dropping them, see the table above) per agent; and the per-run and per-ticket limits in the
skill's **Limits**, the one place they are stated. The warden (host side, not in this package) pauses the company on
the conditions in plan section 6. `budgetMonthlyCents` is set but is not a
brake: on a subscription connection spend reads 0.

## Prerequisites the package cannot set

Measured by QA on the mini's live Paperclip on 2026-11-24 (not by me):

- **`GIT_CONFIG_GLOBAL`** must point at an empty file in the service's launchd
  environment, here `~/.paperclip/instances/default/gitconfig`. Without it any
  `git_repo` workspace checkout fails under the sandbox profile.
- **Two instance flags, `enableIsolatedWorkspaces` and
  `enableWorktreeRunExecution`, must be on.** `git_worktree` does nothing
  without them. Both are on now.
- **The import goes into the existing company "Orbweaver Bug Fix"**, not a new
  one, because a company's AI connection cannot be shared between companies and
  the sign-in is a browser step. Use `--target existing -C <company id>`. The
  package does not assume a new company; see the dry runs above.

## Setup on the host

Do the triage org's setup first (`paperclip/triage-org/README.md`): Paperclip
installed, the AI connection, the Jira connector, the sandbox. Then:

```bash
paperclipai company import paperclip/bugfix-org --target existing -C <company id> --dry-run
paperclipai company import paperclip/bugfix-org --target existing -C <company id>
```

Then, none of which a package can carry:

1. **Pause the routine and disable its trigger**, straight after import. It
   imports active with its schedule trigger `enabled: true`, and pausing the
   routine alone leaves that trigger enabled (measured by QA). Do both
   (`PATCH /routine-triggers/<id>` with `{"enabled": false}`, then read back
   `enabled: false` and the routine `paused`); re-enabling needs both, the
   routine back to `active` and the trigger `enabled: true`. Nothing below is in
   place yet.
2. **Sandbox profile.** Re-render `paperclip/triage-org/host/paperclip-service.sb.template`
   (the command is in the triage README) so the profile gains the deny for
   `/private/tmp/ow-install.lock`, then restart the service through its launchd
   job. The org never takes that lock itself: the machines runner (`host/README.md`)
   does, on the org's request.
3. **AI connection** bound to each of the four agents, as for the triage org.
   **Bind each agent explicitly.** Starting the sign-in with `allAgents: true`
   did not bind agents that were still `verifying`. Verification then passed
   anyway, because its probe does not need a binding, and the first real run
   failed with "Not logged in · Please run /login" (measured 2026-11-24). Set
   `runtimeConfig.aiConnection` to `{connectionId, grantId, method: "subscription",
   mode: "shared", provider: "anthropic"}` on every agent, as the triage
   agents have it, keeping `runtimeConfig.heartbeat`.
   This comes before any run: imported agents arrive `paused` with
   `lifecycleState: verifying` (measured), and verification needs the
   connection. An assignment to a verifying agent queues a run that never
   starts, so cancel it rather than waiting.
   **Check each agent's harness after binding.** An import made while the
   company had no Claude connection gives every agent
   `adapterConfig.provider: codex`. Verification then fails with
   `harness_test_failed` even with the connection bound, and pauses itself after
   three tries (measured 2026-11-24). Set
   `PATCH /api/agents/<id>` `{"adapterConfig": {"provider": "acpx", "acpxAgent": "claude"}}`
   (a merge; it keeps the env bindings), then `POST /api/agents/<id>/lifecycle/retry`.
   All four reached `ready` within a minute.
3a. **Pool the Claude subscriptions (CB-468).** Connect every subscription
   the org may use. Each one is a separate sign-in, and only one sign-in can be
   pending at a time. Then route agents through pools instead of pinning each
   to one account:
   - **Usage comes from the host.** Paperclip's own usage-aware mode can't see
     these accounts: its Claude sign-in (`claude setup-token`) grants
     `user:inference` only, and the usage API answers 403 to that (all four
     accounts measured `permission_denied`). `host/pool_usage.py` asks each
     account's own Claude Code login instead, the same `get_usage` request
     Orbweaver's account orbs use, and writes
     `~/.paperclip/instances/default/pool-usage.json`. Map each connection to
     its login in `~/.config/orbweaver-bugfix/pool-accounts.json`
     (`configDir: null` is the default login), then install
     `host/launchd/org.uplift.orbweaver-bugfix-pool-usage.plist`, which runs
     every five minutes. Match logins to connections by the account's
     organization in each `.claude.json`, not by the folder name.
   - **The router is our plugin.** Paperclip ships no router. Copy
     `host/pool-router/` to `~/.paperclip/plugins-local/orbweaver-pool-router/`,
     which is inside the sandbox where the service can read it. Link
     `node_modules/@paperclipai/plugin-sdk` there to
     `~/.paperclip/cli/current/node_modules/@paperclipai/plugin-sdk`. Then
     `PATCH /api/instance/settings/experimental {"enableAiConnectionRouters": true}`
     and `POST /api/plugins/install {"packageName": "<that folder>", "isLocalPath": true}`.
     It should report `ready`.
   - **Two pools, one per model**, because a member's profile carries the
     model: `POST /api/companies/<id>/ai-connection-pools` with
     `pluginKey: "orbweaver.pool-router"`, `mode: "usage_aware"`,
     `thresholdPercent: 90` and one member per account, each with
     `profile: {provider: "acpx", acpxAgent: "claude", model}`. Bind each agent
     with `runtimeConfig.aiConnection = {mode: "router", connectionId: <pool id>}`.
   - **Grant every pooled connection to the whole company**:
     `PUT /api/tool-connections/<id>/installs {"installs": [{"targetType": "company", "targetId": <company id>}]}`.
     Paperclip offers the router only the members that this agent may use. The
     first pooled run (04:30Z, 2026-11-25) offered the lead just two of the four
     accounts, because the other two had been granted to one agent each back
     when agents were pinned by hand. The router correctly skipped the one at
     100% and took the only other one, at 80%, while two accounts under 20%
     were never offered.
   - **What it does.** For each new task the router skips any account at or
     over 90% on its 5-hour or weekly window (or a model-scoped window for its
     own model). It picks the least loaded of the rest, and accounts within ten
     points of each other take turns. Paperclip pins the task to that account,
     so a session never switches accounts mid-task. A pinned task keeps its
     account until a window is actually reached. When every account is over,
     the task waits for the earliest reset. **A pinned task never leaves its
     account** (CB-469): Paperclip offers the router only the pin, and a
     session reset does not remove it. When the pin's account is full and
     another has room, the warden closes the task (`close_pinned` in
     `host/README.md`), and the lead re-creates a child or the next routine
     fire starts fresh. A reading over 30 minutes old
     counts as unknown: that account ranks last but stays usable.
   - **The triage company has the same four accounts, in one pool (CB-469).**
     On 2026-11-25 all four triage agents were still bound straight to one
     subscription. When it hit its weekly limit, the 17:00Z triage run failed
     in 10 s ("ACP agent reported a terminal limit failure") and no ticket was
     triaged until a person stepped in. The triage company now has its own
     connection for each of the four subscriptions, and one pool, "Claude
     Sonnet pool": `usage_aware`, 90%, `orbweaver.pool-router`, four members,
     each `claude-sonnet-5-5`. Each connection is granted to the whole company,
     and all four agents (Jennifer Voss, Nadia Okafor, Juno Abernathy, Ines
     Carvalho) are bound to the pool with `mode: "router"`. It has one pool, not
     two, because every triage agent runs Sonnet. `pool-accounts.json` lists the
     four triage connections beside the bug-fix company's, so `pool_usage.py`
     publishes eight readings, two per account, and the same plugin routes
     both companies. Read back from the live instance on 2026-11-27. The manual
     triage run at 17:07Z on 2026-11-25 (35 runs, all succeeded) is the
     measured fix; the 17:00Z single-account run is the failing control.
   - **A new company gets the same in four steps.** (1) **A connection per
     subscription, in that company.** Paperclip cannot share a connection
     between companies, so each needs its own. The normal way is one browser
     sign-in per subscription (Connectors, Anthropic, Connect). The triage
     company's three missing ones were instead created from a node script
     through Paperclip's own `aiConnectionService.save`, reusing the sign-ins
     the bug-fix company already stored, with no token printed or written to a
     file. (2) **Grant each one to the whole company**, as above. (3) **One
     pool per model the company's agents use**, with the same `POST` as above,
     and bind every agent to it. (4) **Add each new connection to
     `~/.config/orbweaver-bugfix/pool-accounts.json`** with the same
     `configDir` as that subscription's existing entry. Without it the router
     has no reading for the account, which then ranks last but stays usable.
     Check the result with the pool listing
     (`GET /api/companies/<id>/ai-connection-pools`) and the agent listing:
     every agent should show `aiConnection.mode` `router`, and
     `pool-usage.json` should gain a fresh `ok` entry per new connection within
     five minutes.
4. **Jira, block first.** Add a tool policy of type `block` naming
   `addCommentToJiraIssue` and `transitionJiraIssue` and the three non-lead
   agents, at a priority ahead of the others. Only then finish the connector
   with the six read actions (`searchJiraIssuesUsingJql`, `getJiraIssue`,
   `getAccessibleAtlassianResources`, `atlassianUserInfo`,
   `getVisibleJiraProjects`, `getJiraIssueRemoteIssueLinks`) plus those two for
   the lead. Check each agent's access afterwards: eight for the lead, six for
   the others. In that order there is no moment at which a non-lead can comment
   or move a ticket. Paperclip cannot limit a transition to Bug tickets, so the
   lead's instructions carry that rule.
   **On Atlassian's consent page, expand all three groups and leave exactly
   `read_jira`, `write_jira` and `search_jira` ticked.** Check the site says
   Uplifttech, switching account first if it offers another. Measured
   2026-11-24, three consents in a row:
   - all 11 permissions ticked: every connector call came back HTTP 400 from
     `mcp.atlassian.com`, even `atlassianUserInfo`;
   - only `read_jira` and `write_jira`: reads worked, but `searchJiraIssuesUsingJql`
     answered "tool not found", because the toolset sits under Search, not Read;
   - all three Jira toolsets: the grant matched the triage org's six OAuth scopes
     and search, read and the lead's write all answered, while a non-lead's
     transition was refused by the block policy.
   A click on an item inside a collapsed group does not register.
   The OAuth callback goes to `127.0.0.1:3100`, so a browser on another machine
   cannot complete it directly. Catch the callback path there, then replay it on
   the mini with a board session.
5. **GitHub identity.** The company secret `GITHUB_TOKEN`, written by the warden
   from the GitHub App described in plan section 2. Never a personal token.
   **The secret alone does not reach an agent's shell, and nor does binding it
   as `GH_TOKEN`.** Paperclip uses the company secret only for its own
   server-side clone and fetch. It also blanks `GH_TOKEN` and `GITHUB_TOKEN` in
   every run, even when they are bound on the agent. Measured 2026-11-24: bound
   under those names, `gh` reported no login; bound as `BUGFIX_GH_TOKEN`, the
   same secret arrived as a `ghs_` token. So bind it into every agent's
   `adapterConfig.env` as
   `BUGFIX_GH_TOKEN: {"type": "secret_ref", "secretId": "<GITHUB_TOKEN's id>", "version": "latest"}`.
   The skill's "GitHub access" section has the one-line prefix that hands it to
   `gh` and `git`. From an agent run, that prefix pushed `bugfix/pc-probe-push`,
   was refused GH013 on `feature/pc-probe-refused` and deleted the probe branch.
   A deliberate GH013 like that is a warden pause trigger, so add the run's id to
   `scanned_runs` in the warden's `state.json` before its next tick. A run reads
   the token once, when it starts, which is why the warden mints every ten
   minutes, paused or not, and writes each token to a `bugfix-tokens/`
   folder beside the spool as well (CB-489, below).

   **Make a bare `gh` or `git` work too (CB-478).** A fresh session sometimes
   skips the prefix and reads "gh auth login" as broken access (QAF-50,
   QAF-85, QAF-121, 2026-11-25). `host/shims/gh` and `host/shims/git` are stand-ins
   that do what the prefix does, only when `BUGFIX_GH_TOKEN` is set: `gh` sets
   `GH_TOKEN` when it is empty, `git` also sets the `gh auth git-credential`
   helper and the bot author when `GIT_CONFIG_PARAMETERS` is empty. Each runs
   the next real binary on `PATH`, never prints the token and never touches
   `BUGFIX_GH_WORKFLOW_TOKEN`. The skill's prefix stays and still wins. A
   person installs them, after merge, like the `ps` stand-in in the triage
   README: `cp host/shims/gh host/shims/git ~/.paperclip/tools/bin/` (that folder
   is already first on the service's `PATH`), then restart the service so runs
   inherit it. Tested by `tools/test-bugfix-gh-wrapper.py`.

   **A run's token never expires under it (CB-489).** QAF-190 and QAF-209
   (2026-11-26/27) blocked on 401 at their first `gh` call: the warden did not
   mint while the org was paused (13 hours and 71 minutes without a mint), and
   on a resume it restarted the stopped work a second before it minted, so the
   woken run copied a dead token into `BUGFIX_GH_TOKEN`. A retry read the same
   copy. Now the warden mints on every interval whether paused or not, mints
   before a resume restarts anything, and writes the everyday token to
   `bugfix-tokens/gh-token` beside the spool (never in
   it: agents write there; 0600, folder 0700, renamed into place) before it
   rotates the secret. The shims look in `$BUGFIX_TOKEN_DIR`, else that sibling
   of `$BUGFIX_SPOOL`, so no agent environment changes. The stand-ins, through
   `host/shims/bugfix-token.bash`, read that file at every call and use it
   whenever `GH_TOKEN` is empty or is the everyday start-of-run copy, so
   the skill's prefix gets the current token too; a token a caller chose is
   left alone. stdout streams as it comes (a `gh run watch` must
   not look hung). A 401 is retried once, with the newer token, only when the
   file has moved on since the call began and the attempt wrote nothing to
   stdout, since output already delivered cannot be taken back; so a `gh api`
   401, whose body goes to stdout, is left to the skill's "run it once more". The workflow
   token gets no file: every run is the same user under the same sandbox
   profile, so a file would hand it to the lead, which CB-486 keeps it from.
   An engineer's workflow push uses its start-of-run copy, which has at least
   45 minutes left at start because a resume now mints first; a 401 on one
   asks for another round. Without `bugfix-token.bash` beside them the two
   stand-ins behave as CB-478's did.

   Deploy, on the mini, from the merged `develop` (CB-478's install was never
   run, so check it):

   ```bash
   # 1. the warden: update its detached develop checkout (it mints and writes the files)
   # 2. the stand-ins, all three
   install -m 0755 host/shims/gh host/shims/git ~/.paperclip/tools/bin/
   install -m 0644 host/shims/bugfix-token.bash ~/.paperclip/tools/bin/
   # CB-494: how agents ask the remote runner to build and test on the Air
   install -m 0755 host/shims/ow-remote ~/.paperclip/tools/bin/
   # 3. restart the service so new runs inherit the PATH (bootout, then bootstrap)
   # check: each prints "same"; the folder is 0700 and both files 0600 after the next tick
   for f in gh git bugfix-token.bash ow-remote; do cmp -s host/shims/$f ~/.paperclip/tools/bin/$f && echo "$f same" || echo "$f DIFFERS"; done
   stat -f '%Sp %N' ~/.paperclip/instances/default/companies/*/bugfix-tokens ~/.paperclip/instances/default/companies/*/bugfix-tokens/*
   ```

   **One heavy `dotnet` at a time (CB-494).** The mini is the always-on
   gateway host, and passes building and testing side by side starved it.
   `host/shims/dotnet` lets one heavy command run at a time for everything the
   service runs, under `nice -n 10`, with `lockf -k` on
   `~/.paperclip/instances/default/heavy-dotnet.lock`, found from where the shim
is installed, never from `$HOME`: every agent run has its own `HOME`, so a
lock under it serialised nothing (found live, CB-494). A second one **waits**;
   nothing is refused. Heavy means a verb of `test`, `build`, `run`,
   `publish`, `pack`, `msbuild`, `restore`, `vstest`, `clean`, `format` or
   `watch`, or a `.cs`, `.csproj`, `.sln` or `.slnx` argument, found as the
   first argument that is not an option or an option's value
   (`dotnet --roll-forward Major test` locks). Everything else (`--version`,
   `--info`, `nuget locals`, `tool list`) passes straight through. A command
   holding the lock exports `BUGFIX_HEAVY_LOCK_HELD`, so a nested `dotnet`
   it starts passes through rather than waiting on itself. **Any process can
   set that variable and skip the queue**; that is an accepted limit, since
   this is a cap on load, not a security boundary. Without `/usr/bin/lockf` it
   prints one line to stderr and runs unlocked. Exit status and output are the
   real command's, streamed. The remote runner replaces it as the way builds
   run; this stays as the backstop. Tested by
   `tools/test-bugfix-dotnet-wrapper.py`, with a fake dotnet.

   ```bash
   # under the lock: waits for any heavy dotnet, old copy or new, then swaps
   /usr/bin/lockf -k ~/.paperclip/instances/default/heavy-dotnet.lock install -m 0755 host/shims/dotnet ~/.paperclip/tools/bin/dotnet
   # check: prints "same", and a light call answers at once
   cmp -s host/shims/dotnet ~/.paperclip/tools/bin/dotnet && echo "dotnet same" || echo "dotnet DIFFERS"
   ~/.paperclip/tools/bin/dotnet --version
   ```
   Install it under the lock, as above, every time. It waits for whatever heavy
   command is running, from the old copy or the new, and swaps with none
   running, so no build started under one copy makes a nested call into the
   other (the interim copy exported a different held variable, so such a call
   would wait on itself). That folder is already first on the service's `PATH`, so replacing the file
   needs no restart; a command already running keeps the copy it started with.
   `host/check_host.py` prints a `PROBLEM:` line for any of the stand-ins (`gh`, `git`, `bugfix-token.bash`, `dotnet`, `ow-remote`)
   that is missing from that folder or differs from the repo's copy. `dotnet
   add package` and `dotnet new` stay light although both can restore; the
   shim's header says why.
6. **Build environment.** In each engineer's environment set
   `NUGET_PACKAGES` to a folder inside the org's own Paperclip directory (the
   restore cache was 2.2 GB), `BUGFIX_BUILD_LOCK` to a path in that folder
   (no instruction reads it since CB-494 moved builds to the remote runner and
   `host/shims/dotnet` queues any local one; harmless to leave), and `BUGFIX_SPOOL` to the warden's
   `spool` folder from `warden.json`, which is where the skill tells an engineer
   to write a stress request. Give `BUGFIX_SPOOL` to the lead and QA as well: the
   pilot's lead read its absence in its own environment as "stress runs are
   unavailable" and skipped every flaky-test ticket for that reason
   (2026-11-24). Without `BUGFIX_SPOOL` a flaky-test fix has no
   way to get its 30-run proof, because the warden reads requests only from
   the spool. The lead needs it too for every PR that changes a workflow
   file: its token is told BLOCKED on one, so it asks the warden to merge with
   a `merge_workflow_pr` request (CB-486, `host/README.md`). Both are absolute paths, so the package
   cannot carry them. The package sets `AVALONIA_TELEMETRY_OPTOUT=1`,
   `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1` itself.
7. **Project workspace.** Import creates the project "Orbweaver develop" with a
   `git_repo` workspace on `develop`. Confirm it exists before the first run,
   and put the project's id in the lead's instructions if the `create_task`
   `projectId` is wanted explicitly.
8. **Worktree policy.** Apply it to that project (the import route refuses it):
   `paperclipai project update orbweaver-develop -C <company id> --execution-workspace-policy-json "$(cat paperclip/bugfix-org/host/project-workspace-policy.json)"`,
   then read the project back to confirm `workspaceStrategy` is `git_worktree`
   with `branchTemplate` `bugfix/pc-{{slug}}`. Run by QA on 2026-11-24 against
   the existing company and read back as expected. `defaultProjectWorkspaceId`
   did not need setting: the imported `git_repo` workspace was already primary.
9. **Persona pictures.** The import leaves each agent with Paperclip's generated
   avatar, and Orbweaver draws whatever picture Paperclip holds, so the orbs
   show generic avatars until the personas' own pictures are uploaded. Use the
   safe-for-work `<slug>.png` from `.profiles-assets/<slug>/`, never the
   `-nsfw` one. Paperclip caps an avatar at 512 KB and the source files are
   1.2–1.5 MB, so scale each to 512 px first (`sips -Z 512 -s format png`), then
   `PUT /api/companies/<id>/agents/<agent id>/avatar` with
   `{"imageBase64": "<base64 of the png>"}`. Read the agent back: `avatarUrl`
   should be `/api/assets/<id>/content`, not `/api/agent-avatars/...`. Done for
   all four on 2026-11-24. The MacBook's Orbweaver fetched the new pictures on
   its next roster poll.

## One worktree per pass (CB-482)

The routine's title is `Fix open CB bugs {{timestamp}}`, not a fixed string.
`{{timestamp}}` is one of Paperclip's two built-in routine variables (`date`
and `timestamp`; `timestamp` renders like "November 26, 2026 at 5:00 AM UTC").
The project's `branchTemplate` is `bugfix/pc-{{slug}}`, and the slug is the issue
title, so a fixed title gave every pass the same branch and the same worktree,
`bugfix/pc-fix-open-cb-bugs`. Each pass still got its own execution-workspace
record, all pointing at that one path.

**That shared path was deleted under running passes.** Paperclip's terminal
workspace reaper runs `git worktree remove --force` on a closed issue's
workspace once its issue tree is terminal, its branch counts as delivered (a
pass branch never gets a commit, so it always does) and a cooldown has passed
(`workspaceReaperCooldownDays`, default 1). It checks only the record it is
cleaning, never whether another live record uses the same path. The removals
were read back from each workspace's `workspace-operations` and match the pass
that closed 24 hours earlier to within 3 s: QAF-56 closed 2026-11-25T05:01:42Z
and the path went at 2026-11-26T05:01:45Z, under QAF-154's run; the same shape
broke QAF-110 (21:30Z) and QAF-114 (22:00Z) on 2026-11-25. The run fails at
finalize, after the agent's work is done, with `workspace_validation_failed`, and
Paperclip moves the pass to `blocked`. A later run on the same issue re-creates
the worktree (`git worktree add`) and carries on: QAF-110 and QAF-114 both did.
Every new pass also ran `git reset --hard` in that shared checkout during
preparation, under any pass still running there.

A per-fire title gives each pass its own branch and worktree. Built-in
variables are not routine variables, so they stay out of the dispatch
fingerprint and coalescing is unchanged. The cost is one fresh worktree per pass
(source only, the lead does not build), each reaped a day after its pass closes.
The reaper's missing same-path check is Paperclip's own defect; the engineers'
deliberate branch reuse across fix rounds is only safe because their branches
are reaped only after the PR merges.

## What the org does not do

Install on any of the three machines itself (it asks the machines runner, which
holds the keys and the lock; a PR that needed no machine says `Installed on: none`
and why); edit a workflow file in Orbweaver-Mobile, or add or remove an
environment, secret, permission, trigger or runner line in any workflow (such a
ticket takes another route or is counted "Out of reach"; a job's time limit goes through the warden's `workflow_timeout`);
bump the mobile build number, upload to TestFlight or deploy the relay; tag or
release; push to `develop` or `main` in either repository. Security bugs are fixed like any other, with write-ups
that describe the class of flaw and the fix, never an exploit. A bug that needs
a real captured prompt is taken: QA captures it on the real machines.

## Every bug gets an outcome (CB-480)

On 2026-11-26 two passes in a row read 18 open bugs, took none and changed
nothing, and the next pass would have said the same. Since CB-480 every ticket
the query returns leaves a pass with one outcome: fixed, closed (already fixed,
duplicate, or not reproduced after a real attempt, with the evidence in the
comment, transition `41`, no claim), waiting on triage, waiting on another team's PR (only when an open PR's title names the
key), or taken. Closes have their own cap (skill, **Limits**) so a pass
cannot sweep the board on thin evidence. The report ends with the counts and
names anything left untouched as a defect of the pass. The rules are the
skill's **Every ticket gets an outcome**.

## Two repositories and workflow files (CB-481)

Since CB-481 the org also fixes bugs in `Uplift-Foundation/Orbweaver-Mobile`
and bugs whose fix is a change to one of Orbweaver's workflow files. Both were
"leave alone" before because the App could not reach them; the installation now
covers Orbweaver-Mobile and carries the workflows permission (approved
2026-11-26).

- **Layout.** One code base, as people here lay it out: the engineer clones
  Orbweaver-Mobile at `mobile/` inside the ticket's Orbweaver worktree, on the
  same `bugfix/pc-<change>` branch name. There is no second Paperclip project.
  `/mobile/` is in the root `.gitignore` so a worktree commit never picks up
  the nested clone.
- **One process, two rows.** The skill's **Two repositories, one code base**
  table is everything that differs per repository: PR target, merge gate (mobile
  has no rids; `relay`, `contracts` and `tools` always, `android` and
  `snapshots` by path), local tests, flaky-test proof (none on mobile), the
  machines runner (desktop only), and what is always unverifiable on mobile (a
  real phone, APNs, TestFlight, the relay deploy). A fix in both repositories is
  one ticket with two PRs, and counts once against the open-PR limit.
- **Workflow files, Orbweaver only.** Smallest diff, never `release.yml` or
  `publish-screenshots.yml`, never an environment, secret, permission, trigger
  or runner line; pushed with a second token, `BUGFIX_GH_WORKFLOW_TOKEN`,
  bound to the two engineers only. A fix that needs a protected line is put
  back for a person. QA's comment carries a `Workflow change:` line the lead
  requires before merging.
- **Host side (not in this package):** the warden mints the everyday token for
  both repositories, mints the workflow token, writes `access.json`, audits
  both repositories and pauses on a protected workflow change; the machines
  runner refuses an install for a PR that touches a workflow; Orbweaver-Mobile
  gets rulesets matching Orbweaver's lane. See `host/README.md`.
- **Before the warden's wider token is live** a mobile ticket cannot be
  reached. The lead checks the token's own repository list before claiming and counts
  such tickets as "Mobile access not live yet", with no Jira write.

**Setup step for the workflow token (host, after the warden mints it):** bind
the new company secret into each engineer's `adapterConfig.env` as
`BUGFIX_GH_WORKFLOW_TOKEN: {"type": "secret_ref", "secretId": "<its id>", "version": "latest"}`,
the same way as `BUGFIX_GH_TOKEN` in setup step 5, and to nobody else.

