# Orbweaver Features: a Paperclip org that builds features

Ticket: CB-573. Status: plan, 2026-12-17. Nothing here is built. Facts marked **measured** were read from the live mini, GitHub or the code on that date; everything else is design.

## Who it is for and what changes

Warren marks a feature ready, answers one set of scope questions, and later finds it merged to `develop` with tests, screenshots and real-machine proof. Today that takes a session he starts and follows. The bug org already works this way for bugs; this gives features the same path without loosening the bug org's rules.

## Why a separate company

- **A bug has a right answer and a feature has product choices.** The bug org has no product manager or architect, and its skill only lets it move tickets of type `Bug`.
- **The brakes are per company.** The bug org pauses after two releases in a row and gives a ticket ninety minutes and two fix rounds. Features need longer limits, and a stalled feature must not stop bug fixing.
- **Bugs keep their lane.** The bug org has two engineers, and one feature could hold both.

## The team

| Role | Does | Model |
| --- | --- | --- |
| Product manager, lead | drafts candidates, refines, asks the scope questions, owns the ticket, merges, calls it done | Opus |
| Architect | plans the change and reviews it against the plan | Opus |
| Engineer (two) | build in their own worktrees, with tests | Sonnet |
| QA | reviews one sha, requests the real-machine proof, returns one batch of findings | Sonnet |

Personas no other org uses, so no agent draws two orbs: Idris Belanger (product manager), Celeste Ngata (architect), Felicity Marchetti and Ottilie Lindqvist (engineers), Wren Asare (QA).

## How a feature moves

1. **Draft.** The PM may write candidate features as tickets in Refinement, each with the problem, who has it, the proposed behaviour on local, remote and phone, and acceptance criteria. At most three unapproved drafts at a time.
2. **Ready.** Warren adds the label `org-ready`. Without it the org never starts a feature.
3. **Questions once.** The PM posts every open scope question in one comment, each with a recommendation and the cost of each branch, before any code. Answers are final. With no open questions it starts straight away.
4. **Build.** The architect stage runs only for a new subsystem, a contract someone else reads, or an unknown shape. Engineers and QA start together.
5. **Finish line.** The repo's own feature rules: tests for every added line, screenshots on both rids, real-machine installs, and one remote and one phone observation, or a written reason why a surface cannot exist there.
6. **Merge.** The PM squash-merges to `develop` when QA's comment names the head sha and both required checks are green. Releases stay outside the org.

**Never taken:** a ticket or PR of Kawika Miller's, a ticket another team has claimed, and anything that needs `release.yml`, `publish-screenshots.yml`, a secret or a purchase.

## Limits

One feature in flight, then two after the pilot. Three fix rounds. One working day from claim, less paused time, then the PM puts the ticket back with the branch kept and says what it learned. Pool threshold 70% against the bug org's 90%, so bugs get the remaining headroom.

## What has to change in the host code

1. **The warden must tell the two orgs' PRs apart. This comes first.** Measured: `merged_bot_prs` and `open_bot_prs` in `host/warden.py` select by the App's login alone. Both orgs share that App, so the bug warden would audit the feature org's merges, look for a `[bugfix-org] QA` comment, not find one, and pause the bug org. Filter both by branch prefix, and make the prefix and the QA marker configuration (`bugfix/pc-` and `feature/pc-`, `[bugfix-org]` and `[feature-org]`). With no new keys the warden behaves as it does today.
2. **Rulesets.** Measured in `host/rulesets`: agents may push only `bugfix/pc-*`; every other branch is admins only. Add `feature/pc-*` on both repositories.
3. **A second warden instance** with its own config folder, state, spool, token folder and launchd job. Config, state and launchd names default to `orbweaver-bugfix` in the warden, medic, deploy and runner. Develop-red handling stays with one warden, so the two never rerun the same CI run.
4. **Machine runner.** It serves one `company_dir`. Make it serve a list of companies in arrival order, behind the one shared install lock.
5. **Medic, pool usage and deploy** learn the second company.
6. **The package** `paperclip/feature-org`: company, five agents, one routine, and a `cb-feature` skill that points to `CLAUDE.md` for the finish line instead of copying it.
7. **Jira.** The PM can create, comment on and move `Feature` tickets; every other agent is read only.

## Proof

- Unit tests for every changed warden and runner rule. The key case: a merged `feature/pc-*` PR leaves the bug warden unpaused. Its control: the same PR against today's code pauses it.
- One live negative: the feature org's token is refused on a branch outside `feature/pc-*` and `bugfix/pc-*`. The shared App means each org could push to the other's prefix; that is accepted, because a second App only buys separation between two orgs we run.
- The pilot below, start to finish, with the bug org still working throughout.

## Pilot: CB-556

Make sessions started over SSH find `tmux` and the agent CLIs, and warn when tmux is unreachable. It is in Refinement with clear acceptance and out-of-scope lists, needs no purchase, and has no PR (measured: GitHub search, both the key and `zshenv` on `develop`). It exercises the architect, both operating systems and the remote path. One question is open: the warning's wording and where it shows.

It passes when it merges with no human repair, Warren is asked at most one set of questions, and the bug org is never paused by it.

## The backlog is the limit, not the engineers

Measured through the triage org's Jira read on 2026-12-17: 12 open Features or Stories. Six are already in Development or Testing. Of the six in Refinement:

| Ticket | State |
| --- | --- |
| CB-556 | ready to build; the pilot |
| CB-417 | buildable, but needs a general typed-answer path on Android first |
| CB-549 | blocked on choosing and buying Windows code signing |
| CB-324, CB-325 | Kawika Miller's work; not ours to take |
| CB-297 | already merged (#189, shipped in 1.0.4); should be closed |

After the pilot only CB-417 is left. That is why the PM drafts candidates: without that step this org idles like the bug org does.

## Order of work

1. Warden prefix split and rulesets. 2. Second instance, runner, medic. 3. The package, imported paused. 4. The pilot. 5. Raise to two features if it passes.
