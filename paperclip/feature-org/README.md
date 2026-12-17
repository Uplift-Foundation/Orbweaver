# Orbweaver Features (Paperclip package)

A five-agent Paperclip company that builds `Feature` tickets from the CB board once a person labels them `org-ready`. `COMPANY.md` says what it is, `skills/cb-feature/SKILL.md` is the rulebook every agent follows, and `docs/plans/paperclip-feature-org-plan.md` is the plan and the reasons (CB-573). It is modelled on `paperclip/bugfix-org`, and most of the host setup is that org's, not repeated here.

| Agent | Role | Model |
| --- | --- | --- |
| Idris Belanger | product manager, lead | `claude-opus-5-5` |
| Celeste Ngata | architect | `claude-opus-5-5` |
| Felicity Marchetti, Ottilie Lindqvist | engineers | `claude-sonnet-5-5` |
| Wren Asare | QA | `claude-sonnet-5-5` |

No persona is shared with `paperclip/bugfix-org` or `paperclip/triage-org`, so no agent draws two orbs; `tools/test-paperclip-feature-org.py` checks it.

## What is in the package, and what is deliberately not

In the package: `COMPANY.md`, `.paperclip.yaml`, the five `agents/*/AGENTS.md`, the project `orbweaver-develop`, the routine `run-cb-features` (every 30 minutes at :15 and :45, offset from the bug org's :00 and :30), the skill, and `host/project-workspace-policy.json` (a git worktree per issue on `feature/pc-{{slug}}`).

**Not copied, because they are shared with the bug org and live in `paperclip/bugfix-org/host/`:**

- the `gh`, `git`, `dotnet` and `ow-remote` shims and `bugfix-token.bash` (`host/shims/`), installed into `~/.paperclip/tools/bin/`;
- the connection-pool router (`host/pool-router/`), installed as a Paperclip plugin;
- the sandbox profile template, which is `paperclip/triage-org/host/paperclip-service.sb.template`.

Copies would drift, and a drifted shim is a security surface. The feature org uses the same files and sets different environment variables and thresholds (below).

## Import

```bash
paperclipai company import paperclip/feature-org --target new --dry-run
paperclipai company import paperclip/feature-org --target new
paperclipai project update <orbweaver-develop id> --execution-workspace-policy "$(cat paperclip/feature-org/host/project-workspace-policy.json)"
```

Import it **paused**. `.paperclip.yaml` mirrors the quirks recorded at the top of the bug org's file (no anchors, comments on their own line, colon-bearing strings quoted, `schemaVersion` present, no `executionWorkspacePolicy` in the YAML), and the test checks all of them. Importing is the lead's step: this package was not imported by whoever wrote it.

## What the host has to provide (for the lead; none of it is in this package)

These are the places the package follows the bug org's shape because the architect's note decides the detail. Each is a name or path in the skill or an agent file that the lead confirms before import:

- **App and token.** The feature org's own GitHub App, covering both repositories and never the workflows permission. Inside a run the names stay `BUGFIX_*` (`BUGFIX_GH_TOKEN`, `BUGFIX_SPOOL`, and the `bugfix-tokens` folder beside the spool), because the shims are shared and unchanged; the values are the feature company's, so bind `BUGFIX_GH_TOKEN` and `BUGFIX_SPOOL` on this company's agents to its own secret and its own spool folder. No `BUGFIX_GH_WORKFLOW_TOKEN` is bound: the feature org never edits a workflow file.
- **Spool.** `$BUGFIX_SPOOL` in the feature company's folder (with `pauses.json`, `access.json` and `rerun-<PR>.json`, `rerun-mobile-<PR>.json`), and `machine-spool` and `machine-results` beside it. The runner serving two companies is host item 4 of the plan.
- **Warden.** The second instance reads `feature/pc-` as its prefix and `[feature-org] QA` as its QA marker, and the bug warden must not count this org's merges (plan item 1). A ticket resting on Warren's answers has no Paperclip issue at all, so the warden has nothing to count as stalled; the warden must not read a `Waiting on Warren` line as a stall either.
- **Rulesets.** `feature/pc-*` pushable by the feature App on both repositories.
- **Pool threshold 70%** (the bug org's is 90%) is a router setting, not part of the package.
- **Jira.** Only Idris creates, comments and transitions, on `Feature` tickets; the rest are read only. Per-agent connector policy is the control, and the skill's type rule is the second.
- **`org-ready` and `org-draft`** labels exist on the board; only a person adds `org-ready`.
- **The phone surface.** The skill says nothing runs on a phone and that the phone observation is the relay's frame tests plus a written reason, following the standing rule that nothing touches the device without a per-run go from the lead. The lead ruled this final (2026-12-17).
- **Mobile repository.** The org works in `Orbweaver` and `Orbweaver-Mobile` as one code base, as the bug org does (the skill's **Two repositories, one code base**). The App must be installed on `Orbweaver-Mobile` (the skill checks `gh api /installation/repositories` before claiming a mobile feature), and `feature/pc-*` must be pushable there too. A feature is never put back for needing mobile; workflow files are never edited in either repository, and a feature needing one is put back naming the line.

## Limits

One feature in flight, three fix rounds, one working day (eight hours) from the claim less paused time, one rebase. They are stated in the skill's **Limits** and nowhere else.

## One worktree per pass

A pass's task title carries `{{timestamp}}`, so each pass gets its own worktree. The branch is `feature/pc-<slug of the title>`, and a fixed title put every pass of the bug org in one worktree whose reaper then deleted it under a running pass (CB-482). Do not tidy the title back to a fixed one.

## Tests

```bash
python3 tools/test-paperclip-feature-org.py
```

CI runs it beside the bug org's. It pins the YAML quirks, the brakes, the roles and personas, the skill's rules (labelled Features only, Kawika Miller, the draft cap, one set of questions, the architect stage, one in flight, the limits, put back, QA's format, the merge conditions, the Jira moves, the resting state) and the PR-body shape against the real `tools/require-team-sdlc.sh` hook, each with a negative control. It does not show that Paperclip imports the package or that any agent follows the skill: that is the pilot's job (CB-556).
