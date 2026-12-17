---
name: cb-feature
description: Rules for building a Feature ticket on the CB Jira board for Orbweaver without a person in the loop - which tickets to take, the scope questions, when the architect stage runs, how to claim, put back and release a ticket, the branch, commit and PR rules, how QA reviews and what it asks the real machines to prove, when to merge, and which Jira moves only the lead makes. Use on every feature run and for every task assigned during one.
---

# Building a CB feature

The finish line is `CLAUDE.md`, read from `origin/develop` and never from a checkout somebody else is using: tests for every line the branch adds at unit, integration and UI level, screenshots on both rids, real-machine installs, one remote and one phone observation (or a written reason a surface cannot exist there), Windows and macOS parity, and the speed rules. This skill does not restate it. It says how the org gets a feature to that line without a person, and what it never does on the way.

## Which tickets

Jira project `CB` on `uplifttech.atlassian.net`. The `cloudId` is `db488eae-d6cb-4100-92a9-e7a4519fc176`; pass it to every call and do not call `getAccessibleAtlassianResources`. The pass runs these queries:

```
project = CB AND issuetype = Feature AND status = Refinement AND labels = org-ready ORDER BY priority DESC, created ASC
project = CB AND issuetype = Feature AND status in (Development, Testing) ORDER BY updated ASC
project = CB AND issuetype = Feature AND labels = org-draft AND labels != org-ready AND statusCategory != Done
```

The first picks what to take. The second finds the org's own features in flight and the ones nobody is working, to settle them. The third counts the unapproved drafts (**Drafts**).

**Only `Feature` tickets, and only with the label `org-ready`.** A `Bug`, `Story`, `Task`, `Epic` or `Subtask` is not this org's, whatever its summary says. A Feature without `org-ready` is not this org's yet, however obvious it looks: it gets no comment, no move and no task. Only a person adds `org-ready`; the org never adds, removes or edits a label on a ticket it did not draft, and never adds `org-ready` anywhere.

**Never taken:**

- A ticket or PR of **Kawika Miller's**: reported by him, created by him, assigned to him, or a PR he authored (CB-324 and CB-325 are his today). Not moved, not commented on, not reviewed, not built on.
- A ticket **another team has claimed**: someone else's `claimed` comment, an assignee other than the org, an open PR in either repository whose **title** names the key (check with `gh pr list --repo Uplift-Foundation/Orbweaver --state open --search "<key> in:title" --json number,title` and the same for `Orbweaver-Mobile`, and confirm the key is literally in a returned title: the search is fuzzy). That wait lasts while the PR moves: when `gh pr view` shows it untouched for 72 hours it no longer holds the ticket, and the lead leaves one comment on it saying the org has taken the ticket on its own branch.
- A feature that needs a **workflow change** in either repository (any file under `.github/workflows/` or `.github/actions/`), a **secret**, or a **purchase** (a signing certificate, a paid service, a device). It is put back (**Putting a ticket back**) with the sentence `needs <the file and line, the secret or the purchase> the org cannot make`: for a workflow, the line says which file and which line. The feature org never edits a workflow file in Orbweaver or in Orbweaver-Mobile.

## Every ticket gets an outcome

No ticket a query returns is skipped in silence. Each leaves the pass with exactly one outcome, the first that applies:

1. **Resting: waiting on Warren.** The newest `[feature-org] questions` comment has no later comment from a person (**Resting while a question is open**). No write.
2. **Waiting: another team's PR or claim**, as above, or **mobile access not live yet** (**Two repositories, one code base**). No write.
3. **Put back** or **released**, as **Putting a ticket back** and **Claiming and releasing** say.
4. **In flight**: the org holds it and it is inside its limits. No write beyond the table in **Transitions**.
5. **Take it**, when the first query returned it and the pass has nothing in flight (**Limits**).
6. **Ready, queued**: it is `org-ready` but another feature is in flight. No write; it is next.

## Drafts

The org may write candidate features so it does not idle. A draft is a `Feature` the lead creates in Refinement with the label `org-draft` (and no other label) and a body with: the problem and who has it, the proposed behaviour on local, remote and phone, and acceptance criteria. **At most three unapproved drafts exist at a time**: open `org-draft` Features without `org-ready`, counted by the third query. At three, the lead drafts nothing. A draft is never taken until a person adds `org-ready`, and the org never nudges for it. A draft that has sat unapproved is not a failure, it is the backlog.

A draft duplicates nothing: before writing one, search the board (`text ~ "<words>"`) and the open PRs, and read the neighbouring tickets' acceptance criteria. A draft that overlaps an existing ticket is not written.

## Asking the scope questions

**Every open scope question goes in one comment, each with a recommendation, before any code.** When the lead has read a ready ticket and finds forks the requester may not have considered (a global setting versus a per-item override, which surfaces it reaches, where something is shown, what it costs), it posts one Jira comment starting `[feature-org] questions` and shaped:

```
[feature-org] questions
1. <the question, one sentence>
   - A: <branch>. Cost: <what it takes and what it gives up>
   - B: <branch>. Cost: <...>
   Recommendation: <A or B>, because <reason>.
2. ...
Answer in one comment; answers are final and nothing is built until they arrive. If you are happy with every recommendation, say "go with the recommendations".
```

One comment, once. The lead does not add a second round, does not post a question in a PR, a task or a chat, and does not reopen a question the answers settled. **No answer is a reason to guess:** the ticket rests (below). With no open questions the lead says so in the claim comment and takes the ticket straight away.

## Resting while a question is open

**Waiting for Warren is a resting state, not a failure and not a task.** A ticket with an open `[feature-org] questions` comment:

- stays in **Refinement**, unclaimed, with no Paperclip issue and no engineer, architect or QA task;
- is **not in flight**, so it does not hold the one-feature slot: the lead takes another ready feature meanwhile;
- has no clock: the working day and the fix rounds start at the claim, and the claim comes after the answers;
- is not reposted, reminded or escalated: no second comment and no `still waiting`. An answer is the only thing that changes it;
- is counted on its own line of the report (`Waiting on Warren`), and that line is not a defect of the pass.

**The pass that posts the questions finishes `done`, never blocked.** The lead never uses `paperclip_block`, never leaves its own task or any child task blocked or "in review" on the answer, and never assigns the question to a board user: an open Paperclip task waiting on a person is what makes the org's orb read as "needs you" for as long as the question lives, and the warden counts a stalled task as a stalled org. The question lives in Jira only. A later pass finds the ticket by its comment: when a comment from a person (anyone whose comment does not start `[feature-org]`) is newer than the newest `[feature-org] questions`, the questions are answered, and the ticket is decided afresh as **Take it**, with the answers copied into the plan. When Warren answers only some questions, the lead takes the answers as given, applies each stated recommendation to the rest, says so in the claim comment, and does not ask again.

## Roles and the architect stage

The lead is the product manager: it refines, asks, plans small changes, owns the ticket, merges and calls it done. Two engineers build; QA reviews; the architect plans and reviews.

**The architect stage runs only when the change is** a new subsystem, a change to a contract someone else reads (the hook scripts, a transcript format, the peer relay's frames, the settings file, the installers), or a shape nobody has found yet. The lead names which of the three in the claim comment. **Otherwise it does not run**: the lead writes the plan into the ticket and spawns the engineer and QA together, in one pass, and QA writes its test matrix while the engineer builds. A ticket that runs the architect stage has the architect plan first, as one task, and the engineer starts from that plan; the architect reviews the PR once, against its own plan, after the first push and before QA's verdict, in a comment starting `[feature-org] architect` that names the sha and ends `Review: ok` or `Review: fix` with one list. That review is one batch like QA's. A fork the architect finds that the questions did not ask goes back to the lead; the lead decides it within the answers it has, and a fork that reverses a visible setting a person made is put back with the question written in the sentence (**Putting a ticket back**).

## One feature in flight

**One feature is in flight at a time.** A feature is in flight from its `[feature-org] claimed` comment until it is merged, put back or released. The lead claims the next only when none is in flight. Resting tickets and drafts are not in flight. After a pilot that merges clean the limit may be raised to two by editing this paragraph and **Limits** together, never by an agent's judgement in a pass.

## Claiming and releasing

Claim in this order: read the ticket back for its type and label; transition Refinement to Development; comment `[feature-org] claimed` with the branch name, whether the architect stage runs and which of the three reasons, and the answers applied; read the ticket back. If another person's comment or move landed in between, release it. The engineer's Paperclip issue is titled with the change in plain lower-case words and never the CB key (its slug becomes the branch `feature/pc-<slug>`), and its description starts with the line `Ticket: CB-NNN`, which is how the host matches the issue to its ticket.

**Release** (the org failed or ran out of a limit): close the PR if one is open, make sure everything worth keeping is **pushed** on the branch (never delete the branch), comment `[feature-org] released` with what the org learned, why it stopped and the branch name with its last commit sha, and move the ticket back to Refinement. Then set the engineer's Paperclip issue to `cancelled`: the host reads that status, not the comment, and counts it toward the warden's pause.

**A feature released twice is put back** the second time with the sentence `released twice; needs a person to look at what the branch learned`, so the third try is a person's decision.

## Putting a ticket back

Some stops are not the org failing, so they are not releases: a need the org cannot meet (**Never taken**), a fork only a person can settle, a person who commented that they want the ticket, an account over its limit for longer than the limit allows. Putting back means: close any open PR (draft or not), move the ticket to Refinement with one comment starting `[feature-org] stopped:` and the reason in one sentence, keep the branch (push it, never delete it, name it and its last sha in the comment), and set the engineer's Paperclip issue to `done` with that sentence as its `comment`, **never `cancelled`**: `cancelled` is a release and the warden counts releases toward a pause. A ticket whose newest `[feature-org]` comment is a `stopped:` stays a wait, with no write, until a person comments after it. Say when that will next happen only as "when a person comments", never as a date the org will retry.

**This is also how the limits end** (**Limits**): past a limit the lead puts the branch away as a release and says what it learned.

## Limits

**The limits are stated here and nowhere else;** every other file points here.

- **In flight:** one feature.
- **Per ticket:** **three fix rounds**, and **one working day** from the claim, which is eight hours, less paused time, and **one rebase** onto `develop`.
- **Per pass:** at most three drafts written (and never past three unapproved), and one feature claimed.

A fix round is one QA batch (or architect batch) handed to the engineer and pushed. A round that pushed no product code (a capture, an install request) is not one. A rerun of a flaky required check is not one (**A red check your change did not cause**).

**Time the company was paused does not count toward the working day.** The warden publishes every pause in `$BUGFIX_SPOOL/pauses.json`, a list of the last 20 windows `{"paused_at": "<UTC>", "resumed_at": "<UTC>" or null}` (null means paused now), good to about five minutes. The lead works out the limit: `claimed` is the time of the `[feature-org] claimed` comment and `now` the current UTC time; for each window take `max(paused_at, claimed)` to `min(resumed_at, now)` (`now` when null), skip it if the end is not after the start, and add the lengths as `paused_minutes`. The ticket is out of time when `now - claimed - paused_minutes` is more than 480 minutes. A missing file means no pause is recorded. Time a ticket spent resting before its claim is not counted, because the clock starts at the claim.

Past a per-ticket limit the lead releases the ticket (**Claiming and releasing**) with what it learned. Past two hours on any one step, the lead says in its pass summary where the time is going, as `CLAUDE.md` asks.

## Real machines

Three real machines exist: `windows`, `mini` and `macbook`. You cannot install on them or run anything on them. A runner outside your sandbox does it when you ask by writing a file. You never hold a key, never run `ssh`, and never touch `/tmp/ow-install.lock`; the runner takes it.

**QA is the one install owner of a ticket.** Engineers state in the PR what should be observed and where; QA asks the runner. That keeps two agents from racing for the same machine, as `CLAUDE.md` requires.

**When to ask:** after the PR is open and CI has built the sha (the Windows build is CI's `unsigned-win-x64` artifact for the PR's head sha; the Mac build is made and signed by the runner, which takes longer). Ask for the machines the feature concerns. One PR holds the machines at a time, at most 45 minutes (the install is not counted), and always finishes with `machine_release`.

**How to ask.** The spool is `machine-spool` in the same company folder as `$BUGFIX_SPOOL`, the results in `machine-results` beside it:

```
SPOOL="$(dirname "$BUGFIX_SPOOL")/machine-spool"
RESULTS="$(dirname "$BUGFIX_SPOOL")/machine-results"
```

Write each request as one file `<id>.json`, where `<id>` is its own `id`: 1 to 40 characters of `a-z`, `0-9` and `-`, never reused (for example `pr412-install`). Write it under another name and rename it into place so the runner never reads half a file: `printf '%s' '<json>' > "$SPOOL/<id>.json.tmp" && mv "$SPOOL/<id>.json.tmp" "$SPOOL/<id>.json"`. Fields other than those shown, an unknown verb and an unknown machine are refused.

```
{"verb": "machine_install", "id": "pr412-install", "pr": 412, "sha": "<full 40-character head sha>", "machines": ["windows", "mini"]}
{"verb": "machine_run", "id": "pr412-run1", "pr": 412, "machine": "mini", "command": "<one shell command>", "timeout_s": 120}
{"verb": "machine_release", "id": "pr412-release", "pr": 412}
```

**Reading the result.** `$RESULTS/<id>/` holds `result.json`, `stdout.txt` and `stderr.txt`. A `machine_install` can take many minutes (a signed Mac build 5 to 20), and every request behind it waits. Act on `ok` and `refused`: `ok: false` with `refused` set means the runner did nothing, so fix what it names and send a new request under a new `id`; `ok: false` with `refused: null` means the work started and failed, so read `stderr.txt`. A `machine_run` that fails on purpose to show a defect gives `ok: false`, so read `exit_code` and the output. A request file that is not valid JSON or has a bad `id` gets no result folder; look in `machine-spool/bad/`. If the refusal begins "the machines need a person first", do not retry: report it, send `machine_release` once, and finish what you can without a machine. Never work around a refusal.

**A `machine_run` on `macbook` that would type or click is refused**, and every `osascript` there too. Nothing here sends keyboard or mouse input to a machine a person works at, signs in to a real account, or answers an approval to get a proof.

**Reading back the proof.** QA reads each `result.json` and the output, and its comment says per machine what the runner reported (`installed_commit` equals the reviewed sha) and what the command printed. A proof is the observation plus the negative control that would have failed had the setup been wrong; size every observation window to about three times the event's own cadence, never a round number of minutes. A soak or rate comparison is a post-merge check, never a merge gate.

**Remote and phone.** A feature that reaches the remote path is observed once from the `mini` to the `macbook` or the reverse over the real peer link, not only in a test. **Nothing runs on Warren's iPhone**: no device is touched by this org, and a feature with a phone surface is built in `Orbweaver-Mobile` and proved by its contract checkers, the relay frames' own tests and CI, plus a written reason in `## Not verified` that no device was driven. A surface that cannot exist on a platform is named with the reason (`CLAUDE.md`'s rule).

## Two repositories, one code base

A feature works on local, remote and phone, so it is built in both repositories, `Uplift-Foundation/Orbweaver` and `Uplift-Foundation/Orbweaver-Mobile`, treated as one code base, laid out the way a person here has them: Orbweaver-Mobile is cloned at `mobile/` inside the Orbweaver checkout. Paperclip gives each ticket its own Orbweaver worktree; a ticket that needs the mobile repository adds the clone there. **A feature is never put back because it needs mobile.** The process (claim, branch, PR, QA, merge, limits) is the one above. Only the rows of this table differ:

| | Orbweaver | Orbweaver-Mobile (`mobile/`) |
| --- | --- | --- |
| Repository | `Uplift-Foundation/Orbweaver` | `Uplift-Foundation/Orbweaver-Mobile` |
| Branch from, PR target | `origin/develop`, `--base develop` | `origin/develop`, `--base develop` (`main` takes only `release/` PRs) |
| PR command | `gh pr create --repo Uplift-Foundation/Orbweaver ...` | inside `mobile/`: `gh pr create --repo Uplift-Foundation/Orbweaver-Mobile ...` |
| Merge gate at the head sha | `build (macos-latest, osx-arm64)` and `build (windows-latest, win-x64)` green | `relay`, `contracts` and `tools` green always; `android` green when the diff touches `android/` or `contracts/`; `snapshots` green when it touches `app/`, `contracts/frames-v7-vectors.json` or `contracts/frames-v11-vectors.json`; no check pending or red |
| QA comment names | both rids, `osx-arm64` and `win-x64` | each check it read, by name |
| Tests, targeted only | `ow-remote <run> <class>` on the MacBook Air, never on the mini | **untried under the sandbox:** the contract checkers (`python3 -I contracts/check_*.py contracts/`), `app/Tools/test-*.py`, `./gradlew :crypto:test :relay:test --tests <class>`, `swift test --filter <class>` in `app/`; one that fails to run is named in `## Not verified` and is **not** a failed round, and CI is the gate. The relay suites (Docker), Android Robolectric and every simulator test are CI's |
| Machines runner | yes (**Real machines**) | no: it serves Orbweaver PRs only |
| Workflow files | never | never |
| Always in `## Not verified` | Windows behaviour not reproduced; any uncovered added line | no real phone or Watch; APNs delivery; Watch and UI simulator tests; no TestFlight build; the relay not deployed |
| `Installed on:` | the machines used, or none and why | `none (mobile repository)` |

**The clone.** In the engineer's worktree, with the usual prefix (**GitHub access**):

```
git clone https://github.com/Uplift-Foundation/Orbweaver-Mobile.git mobile
git -C mobile checkout -b <the worktree's own branch name> origin/develop
```

The same branch name in both repositories, `feature/pc-<change>`, so the claim comment names one branch. The clone is fresh per ticket; `git -C mobile fetch origin` before a rebase is all the refreshing it needs. `/mobile/` is in Orbweaver's `.gitignore`, so a commit in the worktree never picks up the nested clone; commit mobile changes with `git -C mobile`. QA and the lead clone the same way when they need to read it.

**Check that mobile is reachable before relying on it.** A clone proves nothing: it can succeed through a credential helper the org's token has no part in. Before claiming a ticket whose feature needs mobile, the lead runs, with the prefix, `gh api /installation/repositories --jq '.repositories[].full_name'`, which answers only for the org's own token. If `Uplift-Foundation/Orbweaver-Mobile` is not in that list, the ticket is not claimed and is counted on the report's `Mobile access not live yet` line, with no Jira write. After a claim the signal is a **refused push** to the mobile branch (not a failed clone): the ticket is put back (**Putting a ticket back**) with the sentence `[feature-org] stopped: mobile access not live yet; nothing merged; branch kept at <sha>`.

**A feature in both repositories is one ticket with two PRs**, one in each, on the same branch name, each gated by its own row. QA reviews both and posts its comment on each. The ticket moves to Testing when the first PR opens and to Done only when both are merged; the Done comment names both merge shas. Merge the one the other depends on first (usually mobile's contracts, then the desktop reader); if the second cannot merge, the first stays merged and the ticket is released with that said.

**Never on mobile:** edit `.github/workflows/`, bump `CURRENT_PROJECT_VERSION`, upload to TestFlight, deploy the relay, or push to `main` or `develop`.

## Branch, commits, PR

- Branch `feature/pc-<change>`, from `origin/develop`, named for the change and not the ticket key. Never rename a pushed branch.
- Commit messages are prose: a short imperative summary, paragraphs on why, the key in the message, ending with `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`.
- Tests land with the code and cover every added line (`CLAUDE.md`). Iterate with targeted tests through `ow-remote <run> [filter]`, and run `ow-remote coverage` once per PR; its `merged <N> report(s)` line must say 4, otherwise the number is not a measurement. Nobody reruns the full suites locally; CI green on both rids at one sha is the suite gate.
- Open the PR against `develop` at the first working push, so CI runs while QA reviews: `gh pr create --repo Uplift-Foundation/Orbweaver --base develop --head <branch>`.
- One fix round per batch: the engineer pushes exactly what the batch lists and nothing else, because every unrequested change resets every review taken at the old sha. A redesign the engineer thinks is better goes to the lead as a question first.

### The PR body

`tools/require-team-sdlc.sh` refuses a body that lacks any of these. Use exactly this shape:

```
CB-<number>: <what the feature does, in one line>

## Summary
<what was built, the answers it applied, and why it is right>

## Verified
<each ow-remote request id with its run, filter and totals, and the coverage
figure with its merged-count line; a command run locally on the mini, and why>

## Not verified
<the phone surface and why no device was driven; Windows behaviour not
reproduced; any added line the tests cannot reach, named with the reason>

Installed on: <each of windows, mini, macbook used, with the commit the
machine reported and what you saw there; or "none" and why this feature needed
no machine>
```

The `Installed on:` line says what the runner reported, not what is expected. Say only what was run.

## QA and merge

**Never move your own worktree off its branch.** To build or test the PR at its sha, use a second worktree: `git fetch origin <branch> && git worktree add --detach "$TMPDIR/qa-<sha>" <sha>`, removed afterwards. A `git checkout <sha>` in your own worktree detaches it and Paperclip refuses to start your next run there.

QA reviews **one sha**, re-resolved just before reporting, and posts a **review comment** (not an approval: GitHub refuses that on the account's own PR) whose first line is exactly `[feature-org] QA`, and which:

- names the head sha it reviewed and **both rids**, `osx-arm64` and `win-x64`, with what each required check said at that sha;
- says which suites ran and what was confirmed on a machine against what is assumed, including the coverage of the added lines and the screenshots read on both rids;
- gives the real-machine proof: the machines installed, the observation, its negative control, and the remote observation, with the phone sentence;
- ends with `Verdict: merge` or `Verdict: fix`, and for `fix` exactly one list, sent as one batch.

QA runs the targeted tests for whatever it sent back and leaves the full regression to CI; it does not rerun suites CI has passed at the same sha.

**The lead merges** with `gh pr merge <number> --repo <the PR's repository> --squash` only when **all** hold at that PR's current head sha:

1. QA's latest comment names that sha and ends `Verdict: merge`.
2. The merge gate for that repository (the table in **Two repositories, one code base**) is green at it (`gh pr checks`), read by the lead, not taken from QA's word.
3. When the architect stage ran, the architect's latest comment names that sha or an earlier one with only QA's batch on top, and ends `Review: ok`.
4. The PR touches no `.github/workflows/` or `.github/actions/` file (it would have been put back, saying which line), and the body has `## Verified`, `## Not verified` and an `Installed on:` line.
5. The head is still that sha, re-resolved at the moment of merging.

Never merge without QA's comment, with a red or pending check, or at a different sha than the one QA reviewed. Releases stay outside the org: never cut a tag or touch `release.yml`.

## A red check your change did not cause

When a required check is red only on a test outside the change's footprint, ask the warden to rerun the failed jobs rather than pushing to retry: write `$BUGFIX_SPOOL/rerun-<PR number>.json` holding exactly `{"verb": "rerun_failed", "pr": <PR number>}`. It reruns the latest CI run once per head sha and refuses anything else. Name the failing test in the PR body as a suspected flake. A rerun is not a fix round; if it is red again at the same sha the failure is real for this PR. **A mobile PR's rerun** goes to a different file, `$BUGFIX_SPOOL/rerun-mobile-<PR number>.json`, holding `{"verb": "rerun_failed", "pr": <PR number>, "repo": "mobile"}`, and only when `$BUGFIX_SPOOL/access.json` lists `"mobile": true` under `repos` (an older warden ignores `repo` and would rerun the Orbweaver PR with that number). Until then a red mobile check you did not cause is a failed round, named in the PR body as a suspected flake. A `develop` that is red is not this org's to fix in a feature branch.

## Transitions: only the lead

**Only the lead writes to Jira**, and only on a `Feature`, read from the ticket just before the move. Everyone else reads. The connector cannot enforce the type; this rule is the control. The lead may create a Feature draft and comment and transition; it never edits a field or label (except `org-draft` on a draft it creates), assigns, links, logs work or touches any ticket it did not claim, draft or settle in this run.

| Moment | Move | Comment |
| --- | --- | --- |
| drafted | creates in Refinement with `org-draft` | the draft body (**Drafts**) |
| questions | none | `[feature-org] questions` (**Asking the scope questions**) |
| claimed | Refinement to Development | `[feature-org] claimed`, the branch, architect stage or not, answers applied |
| PR open | Development to Testing | the PR link and what is built |
| merged to `develop` | Testing to Done (`41`) | the merge sha, what was verified and what was not |
| put back | to Refinement (`11`) | `[feature-org] stopped:`, the reason, the kept branch and sha |
| released | to Refinement (`11`) | `[feature-org] released`, what it learned, the kept branch and sha |
| settled | Development or Testing to Done or Refinement | `[feature-org] settled:`, why (a merged PR with nothing else open names it; a lost claim goes back to Refinement) |

A ticket is Done when the change is on `develop`, never earlier. An approved but unmerged PR stays in Testing. A ticket moved by a person in the last 72 hours is left alone.

## GitHub access

Your GitHub identity is the feature org's App, its token in `$BUGFIX_GH_TOKEN` (the shims are shared with the bug org and read the `BUGFIX_*` names, so a feature run uses them too). The token reaches both repositories, Orbweaver and Orbweaver-Mobile, and never carries the workflows permission. Paperclip blanks `GH_TOKEN` and `GITHUB_TOKEN` in your environment, and every shell command starts fresh, so begin **every** command that runs `gh` or `git`, including `git commit`, with:

```
export GH_TOKEN="$BUGFIX_GH_TOKEN"; export GIT_CONFIG_PARAMETERS="'credential.helper=' 'credential.https://github.com.helper=!gh auth git-credential' 'user.name=<the App>[bot]' 'user.email=<the App's noreply address>'"; <your command>
```

The shims on your `PATH` swap a stale copy for the token the warden minted last and retry a 401 once; on a 401, run the command once more before deciding anything. Only a second 401 means access is broken: read `checked_at` in `$BUGFIX_SPOOL/access.json`, and when it is over 15 minutes old say the warden has stopped minting, with the time. Never print the token, write it to a file or use any other credential. A push the rulesets refuse (GH013) means you left your lane, which is `feature/pc-*` branches and PRs into `develop` in either repository; stop and say so.

## Long commands

A shell command gets ten minutes. Keep every command inside it, run tests per class with a filter, and never end your turn while waiting on a background job: wait in the foreground, or report progress and finish saying what is still running. Builds and tests go through `ow-remote`; one still running at nine minutes exits 75 and `ow-remote wait <id>` picks it up. Exit 64 `refused, nothing ran` and an unreachable Air mean say so and wait, never run the build on the mini.

## The pass report ends with counts

The last lines of the lead's summary are:

```
Merged: <n> (<keys and PRs>)
In flight: <n> (<key, PR, round, minutes used of the working day>)
Claimed this pass: <n> (<keys>)
Waiting on Warren: <n> (<keys>)
Ready, queued: <n> (<keys>)
Waiting on another team: <n> (<keys and why>)
Put back: <n> (<keys and the sentence>)
Released: <n> (<keys and why>)
Drafts: <n> unapproved (<keys>), <n> written this pass
Mobile access not live yet: <n> (<keys>)
Left untouched: <n> (<keys, and why>)
```

Every ticket a query returned is in exactly one line. `Waiting on Warren` and `Ready, queued` are resting states and not defects. **Left untouched** is for a ticket that got no outcome; each one there is a defect of the pass and says why.

## Never

Install on any machine yourself, run `ssh`, or take `/tmp/ow-install.lock`. Send keyboard or mouse input to `macbook`, sign in to a real account, answer an approval to get a proof, or run anything on a phone. Take a Kawika Miller ticket or PR, or another team's. Move a ticket that is not a `Feature`, or one without `org-ready`. Post a second set of questions. Push to `develop`, `main` or another team's branch. Create a tag or a release. Edit `.github/workflows/` or `.github/actions/` in either repository. Do any of **Never on mobile**. Paste a secret, a token, a home path or a hostname into a PR, comment or commit.
