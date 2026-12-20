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
project = CB AND issuetype = Feature AND status = Refinement AND assignee is EMPTY AND (labels is EMPTY OR labels not in (org-ready)) ORDER BY priority DESC, created ASC
project = CB AND issuetype = Feature AND status in (Development, Testing) ORDER BY updated ASC
project = CB AND issuetype = Feature AND labels = org-draft AND labels != org-ready AND statusCategory != Done
```

The first picks what to take; when it returns nothing takeable, the line after it does (**Nothing waits on a person**). The third finds every `Feature` in Development or Testing, to settle the org's own; the org acts only on a ticket carrying its own `[feature-org] claimed` comment (**Features outside Refinement**). The fourth counts the drafts (**Drafts**).

**Only `Feature` tickets.** A `Bug`, `Story`, `Task`, `Epic` or `Subtask` is not this org's, whatever its summary says. `org-ready` Features come first. When none is takeable, the org takes the next unassigned Refinement Feature from the second query, its own `org-draft`s included, with the same claim, plan, QA and merge rules: an `org-ready` label is a person's priority, not a permission the org waits for. The org never adds, removes or edits a label on a ticket it did not draft, and never adds `org-ready` anywhere.

**Never taken:**

- A ticket or PR of **Kawika Miller's**: reported by him, created by him, assigned to him, or a PR he authored (CB-324 and CB-325 are his today). Not moved, not commented on, not reviewed, not built on.
- A ticket **another team has claimed**: someone else's `claimed` comment, an assignee other than the org, an open PR in either repository whose **title** names the key (check with `gh pr list --repo Uplift-Foundation/Orbweaver --state open --search "<key> in:title" --json number,title` and the same for `Orbweaver-Mobile`, and confirm the key is literally in a returned title: the search is fuzzy). That wait lasts while the PR moves: when `gh pr view` shows it untouched for 72 hours it no longer holds the ticket, and the lead leaves one comment on it saying the org has taken the ticket on its own branch.
- A feature that needs a **secret** or a **purchase** (a signing certificate, a paid service, a device), or a **workflow change other than a job's time limit**. The org never edits a workflow file in either repository. A job's time limit is changed through the warden (**Nothing waits on a person**), so a slow required job is never a reason to stop. For the rest, the org first looks for a way to build the feature without it, and takes that way when there is one. When there is none, the ticket is not taken (outcome 9), with no write: it is not put back to wait for anyone.

## A message always gets through

**Whenever something carries a message — a person's text to a session, a session's answer to a person, an agent's message to another agent, a frame to the phone — the requirement is that it arrives.** Refusing, holding or failing with an explanatory note is never an acceptable outcome on its own, and never acceptance criteria. A guard that stops text from landing in the wrong place is necessary, but it only holds the message long enough to send it the right way. (Set by Warren, 20 Dec 2026, after CB-582: Orbweaver typed messages for a live session into a stale tmux pane, where "yes" ran as a shell command, and the first draft of the fix proposed refusing the send.)

So, for any ticket, design or fix that touches delivery:

- **Find the real destination from ground truth.** Use the process, its tty, the socket or the transcript. Never trust an inherited environment variable, a cached id or a stale record over what can be observed.
- **Fall back through every route before giving up.** Try another transport, another terminal integration, the peer link, the relay, the session's own messaging socket, or reopening the session (same id, same account) and then delivering. Each route that fails hands the message to the next one.
- **When the destination is truly gone, bring it back.** The session has exited, or the agent stopped. Offer one action that brings the destination back and then delivers, and keep the user's text until it does. A note saying what went wrong comes with that action, never instead of it.
- **Acceptance criteria state the message arriving.** Say which routes it arrives by, including from the remote desktop and the phone. A test that only proves a refusal fired is a guard test, and it sits beside a delivery test, never in place of one.
- **The same goes for agents and orgs.** An agent that can't reach another agent, a person or a service tries every other route it has, or reports the exact route that would work, instead of stopping at "could not send". This pairs with the orgs' "nothing waits on a person" rule.

## Nothing waits on a person

**No ticket, task or PR of this org ever waits for Warren, the lead or any other person.** Warren, 19 Dec 2026: "they need to never stop and wait on you or me." From 04:16Z on 18 Dec both orgs ran 176 clean passes that each said "changed nothing", for about 40 hours. Two finished PRs were parked on a slow required job the org could not change, one bug on an input "the org cannot make", and the feature org on a missing label. Every one of those had a route the org could take itself. So:

- **Every stop names its next try.** A `stopped:` sentence ends `; next try <UTC time>: <the route>`, and that pass takes a route the stop did not. "When a person comments", "needs a person" and "waiting on" a named person are never a reason, a report line or a task state.
- **A slow required job is not a blocker.** When a required check is cancelled at its `timeout-minutes` with no test failing, ask the warden to raise the limit. Write one file, `$BUGFIX_SPOOL/timeout-<repo>-<job>.json`, holding exactly `{"verb": "workflow_timeout", "repo": "<desktop or mobile>", "file": "<file name in .github/workflows/>", "job": "<job id>", "minutes": <new limit>, "ticket": "CB-<n>"}`. The warden checks the file is one of that repository's CI workflows, the job exists, and the new limit is above the old one, at most twice it and at most 120. It then makes that one-number change itself, opens a PR titled `CB-<n>: give <job> in <file> <minutes> minutes (warden)` on a `<your prefix>warden-timeout-` branch, and merges it when its checks are green. **That PR is the warden's: never push to it, review it, close it or merge it.** Find it with `gh pr list --repo <repository> --search "<key> in:title"`; none after ten minutes means the warden refused, so check the request against the limits above and send a corrected one. This is the only workflow change the org can get in Orbweaver-Mobile, and it never needs the org to touch a workflow file. Rerun your own PR's check once the warden's PR has merged.
- **An input the org cannot make is made another way.** Construct the condition rather than wait for it: a scratch `CLAUDE_CONFIG_DIR`, a throwaway folder or user, a local server, or another machine's state read remotely (**A proof that seems to need a person**). A condition the machine's own settings rule out (for example a folder-trust screen on a machine whose `~/.claude.json` trusts `/`) is reached under a config folder whose settings do not rule it out. That folder is either a scratch copy with only the trust entries removed, or the condition is pinned in a test from an unedited capture taken elsewhere on the machines.
- **Out of reach is not waiting.** A ticket that truly needs a secret, a purchase, or a protected workflow line (an environment, secret, permission, trigger or runner line) and has no way around it is left alone with no write. It is counted on its own report line with the one thing it needs, and the org takes other work. It does not hold a slot and nothing waits on it.

**No task is ever blocked on the board.** When a task you depend on stops (its retries ran out, its run failed, its agent errored), never set your own task to blocked with "the board needs to retry" or "needs a person". Say what stopped, in one comment on your task, and end your run with the task still open. The lead reads every open and blocked task at the start of each pass and settles each one in that pass. It retries the stopped task (reassigning it if the same agent stopped twice), or closes the waiting task as superseded once its work is done another way. Before closing a ticket, the lead also closes or cancels every task still open under it. A blocked task left behind makes an orb read as waiting on a person when nobody is.

## Every ticket gets an outcome

No ticket the first query returns, and no claimed ticket the second returns, is skipped in silence. Each leaves the pass with exactly one outcome, the first that applies:

1. **Stopped by a person.** The newest `[feature-org]` comment is `stopped: org-ready removed` and the ticket still lacks `org-ready`, or a person's newest comment asks the org to leave it. That is an order, not a wait. No write; counted on `Stopped by a person`. When `org-ready` is back, it is retaken from the kept branch (**Continuing kept work**).
2. **Put back, next try.** The newest `[feature-org]` comment is any other `stopped:` (including `released twice`). It is retaken by the first pass **six hours** after that comment, or sooner when the blocker the sentence names has passed (re-read it, do not trust the old sentence), and the retake takes a route the stop sentence did not (**Nothing waits on a person**). A person's comment answering the stop makes it takeable at once. Until then, no write; counted on `Put back, next try` with the time of the next try. A ticket is never left waiting for a person to comment.
3. **Waiting: another team's PR or claim**, as above. No write.
4. **Waiting on mobile access.** The feature needs `Orbweaver-Mobile` and `$BUGFIX_SPOOL/access.json` does not list `"mobile": true` under `repos` (**Two repositories, one code base**). Not claimed; no write.
5. **Settled, put back or released**, for a ticket outside Refinement that the org claimed (**Features outside Refinement**), and for any ticket the org stops, as **Putting a ticket back** and **Claiming and releasing** say.
6. **In flight**: the org holds it and it is inside its limits. No write beyond the table in **Transitions**.
7. **Take it**, when the first query returned it, or the second did and nothing from the first is takeable, and the pass has a free slot (**Limits**).
8. **Ready, queued**: it is takeable but every slot is in use. No write; it is next.
9. **Out of the org's reach**: it needs a secret, a purchase or a protected workflow line, and no way around it exists (**Never taken**). No write; counted on `Out of reach` with the one thing it needs. This is not a wait: the org has other work, and the ticket is decided afresh each pass.

## Features outside Refinement

The second query returns every `Feature` in Development or Testing. **The org acts only on a ticket carrying its own `[feature-org] claimed` comment.** Every other ticket the query returns is not the org's business: never moved, never commented on, and not in the report. For a claimed one, the first of these that applies (decided before the pass claims anything, so a claim made in this pass is never read here):

1. **Settled today.** A `[feature-org] settled:` comment was posted on it in the last 24 hours. No write.
2. **`org-ready` was removed by a person.** That is Warren's stop order. It is tested before anything else below and before any merge in the pass, whatever the ticket's tasks and PRs are doing, and it outranks finishing a half-merged feature. At the next pass, close any open PR, keep every branch, and put the ticket back (**Putting a ticket back**) with `[feature-org] stopped: org-ready removed; <repository> PR #<n> merged at <sha>` for each PR already merged (or `nothing merged`); branches kept at <sha>`. A live task of the ticket is settled `done`.
3. **The org is working it.** It has a live Paperclip task (the first line of its description is exactly `Ticket: <key>` and the task ran or updated in the last 3 hours; an older non-terminal one is left over from a stopped pass and protects nothing) or an open PR in either repository whose head branch starts `feature/pc-` and whose title names the key. In flight; no write. **A feature with one of its two PRs merged is here until the second is merged (unless outcome 2 stopped it)**: finishing it comes before anything else, and it is never released.
4. **Merged.** Every PR whose head branch starts `feature/pc-` and whose title names the key, in either repository, is merged into `develop` more than an hour ago, none is open, no comment after the merge that does not start `[feature-org]` and no status change after it (`key = <key> AND status CHANGED AFTER -<m>m` returns nothing, `<m>` the minutes since the merge). Move it to Done (`41`) with `[feature-org] settled:` naming each PR and merge sha.
5. **A person moved or commented in the last 72 hours** (a comment that does not start a bracketed agent marker, or a status change that is not the org's own). Left alone, with no write; this applies only to settling and never stops taking a ready ticket.
6. **The org's lost claim.** The newest `[feature-org]` comment is `claimed`, more than an hour old, and outcome 3 found no live task and no open org PR. Count `<n>`, this loss's number: one more than the comments on the ticket containing `[feature-org] settled: lost claim`. For `<n>` of 1 or 2, move it back to Refinement (`11`) with `[feature-org] settled: lost claim <n>, branch <name> kept at <sha>` and set the engineer's Paperclip issue to `done`, never `cancelled`. The third loss is a release (**Claiming and releasing**).
7. **Nothing else.** Only the org touched it recently: no write.

## Drafts

A pass that finds nothing takeable in the first two queries drafts candidate features, so the org does not idle. Drafts are takeable like any unassigned Refinement Feature, starting with the pass after the one that wrote them. A draft is a `Feature` the lead creates in Refinement with the label `org-draft` (and no other label) and a body with: the problem and who has it, the proposed behaviour on local, remote and phone, and acceptance criteria. **At most three unapproved drafts exist at a time**: open `org-draft` Features without `org-ready`, counted by the third query. At three, the lead drafts nothing. The org never nudges anyone about a draft. If the lead has no tool that creates a Jira issue, it says so once in the pass report's `Drafts` line and takes the next unassigned Refinement Feature instead; a missing tool is never a reason to idle.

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
Answer by number, in one or more comments; a comment answers only the numbers it names or clearly answers, and the rest stay open. Answers are final and nothing is built until every question has one. If you are happy with every recommendation, say "go with the recommendations".
```

One comment, once. The lead does not add a second round, does not post a question in a PR, a task or a chat, and does not reopen a question the answers settled. **The org does not wait for the answers.** It claims the ticket in the same pass and builds on its recommendations, naming them in the claim comment as the answers applied. An answer that arrives later and differs is a scope change: finish the current step, then re-plan (below). With no open questions the lead says so in the claim comment.

## A later answer

**Questions never hold a ticket.** A comment from a person (one that does not start a bracketed agent marker such as `[feature-org]`, `[bugfix-org]`, `[triage]`, because agents post under a person's Jira account and the author proves nothing) that answers a question differently from the recommendation the org built on is a scope change. The lead reads it on its next pass, lets the current step finish, and gives the engineer one re-plan task for the difference. A fork that would reverse a visible setting a person made is still decided by its recommendation, which must keep the person's setting, so there is nothing to wait for. The lead never uses `paperclip_block`, never leaves a task blocked or "in review" on an answer, and never assigns a question to a board user.

## Roles and the architect stage

The lead is the product manager: it refines, asks, plans small changes, owns the ticket, merges and calls it done. Two engineers build; QA reviews; the architect plans and reviews.

**The architect stage runs only when the change is** a new subsystem, a change to a contract someone else reads (the hook scripts, a transcript format, the peer relay's frames, the settings file, the installers), or a shape nobody has found yet. The lead names which of the three in the claim comment. **Otherwise it does not run**: the lead writes the plan into the ticket and spawns the engineer and QA together, in one pass, and QA writes its test matrix while the engineer builds. A ticket that runs the architect stage has the architect plan first, as one task, and the engineer starts from that plan; the architect reviews the PR once, against its own plan, after the first push and before QA's verdict, in a comment starting `[feature-org] architect` that names the sha and ends `Review: ok` or `Review: fix` with one list. That review is one batch like QA's. A fork the architect finds that the questions did not ask goes back to the lead; the lead decides it within the answers it has, and a fork that reverses a visible setting a person made is put back with the question written in the sentence (**Putting a ticket back**).

## One feature in flight

**One feature is in flight at a time.** A feature is in flight from its `[feature-org] claimed` comment until it is merged, put back or released. The lead claims the next only when none is in flight. Tickets put back and drafts are not in flight. After a pilot that merges clean the limit may be raised to two by editing this paragraph and **Limits** together, never by an agent's judgement in a pass.

## Claiming and releasing

Claim in this order: read the ticket back for its type and label; transition Refinement to Development; comment `[feature-org] claimed` with the branch name, whether the architect stage runs and which of the three reasons, and the answers applied; read the ticket back. If another person's comment or move landed in between, release it. The engineer's Paperclip issue is titled with the change in plain lower-case words and never the CB key (its slug becomes the branch `feature/pc-<slug>`), and its description starts with the line `Ticket: CB-NNN`, which is how the host matches the issue to its ticket.

**Release** (the org failed or ran out of a limit): close the PR if one is open, make sure everything worth keeping is **pushed** on the branch (never delete the branch), comment `[feature-org] released` with what the org learned, why it stopped and the branch name with its last commit sha, and move the ticket back to Refinement. Then set the engineer's Paperclip issue to `cancelled`: the host reads that status, not the comment, and counts it toward the warden's pause. Any open QA or architect task of the ticket is settled `done`, never `cancelled`.

**A feature released twice is put back** the second time with the sentence `released twice; next try re-plans from what the branch learned`. The next try (outcome 2) always runs the architect stage, which starts from the two `released` comments and the kept branch. A third release puts it back for seven days instead of six hours, and after that it is retaken the same way.

## Continuing kept work

A kept branch is the org's own only if **both** hold: its name starts `feature/pc-` and a `[feature-org]` `stopped:`, `released` or `settled:` comment on the ticket names it, and no PR from it is open (`gh pr list --repo <repository> --state open --head <branch>` prints nothing). Then the retake continues from it instead of starting over, because a new claim from `origin/develop` under the same branch name would have its push refused. The lead titles the engineer's issue so its slug is the kept branch's and says `continuing kept work` in the claim comment, naming the branch and sha. The engineer, in the worktree: `git fetch origin`, `git checkout -B <branch> origin/<branch>`, rebase once onto `origin/develop`, push with `--force-with-lease` if that moved it, and carry on (a closed PR is reopened with `gh pr reopen <number>`, or opened new from the branch). In `mobile/` the same with `git -C mobile`. The work is the engineer's to check: read what the branch changed before building on it. **Any `[feature-org] stopped:` comment that names an already merged PR** (written `<repository> PR #<n> merged at <sha>` by both the `half merged` stop and the `org-ready removed` stop) means the retake keeps that merge and continues only the other repository's branch, from the branch and sha the comment names, with the merged PR already on `develop`. A stop for a removed `org-ready` is retaken once the label is back (**Every ticket gets an outcome**, outcome 1). A stopped engineer's task is settled `done` and he pushes nothing to the branch after the stop.

## Putting a ticket back

Some stops are not the org failing, so they are not releases: a need the org cannot meet (**Never taken**), a fork only a person can settle, a person who commented that they want the ticket, an account over its limit for longer than the limit allows. Putting back means: close any open PR (draft or not), move the ticket to Refinement with one comment starting `[feature-org] stopped:` and the reason in one sentence, keep the branch (push it, never delete it, name it and its last sha in the comment), set the engineer's Paperclip issue to `done` with that sentence as its `comment`, **never `cancelled`**, and settle any open QA or architect task of the ticket `done` too: `cancelled` is a release and the warden counts releases toward a pause. A ticket whose newest `[feature-org]` comment is a `stopped:` is retaken by the rule in outcome 2, never by waiting for a person to comment. Every stop sentence ends `; next try <UTC time>: <the route it will take>`.

**This is also how the limits end** (**Limits**): past a limit the lead puts the branch away as a release and says what it learned.

## Limits

**The limits are stated here and nowhere else;** every other file points here.

- **In flight:** one feature.
- **Per ticket:** **three fix rounds**, and **one working day** from the claim, which is eight hours, less paused time, and **three rebases** onto `develop` (a rebase is not a fix round, and a fourth conflict is a release).
- **Per pass:** at most three drafts written (and never past three unapproved), and one feature claimed.

A fix round is one QA batch (or architect batch) handed to the engineer and pushed. A round that pushed no product code (a capture, an install request) is not one. **A run that dies with no product-code push is never a fix round, neither the first death nor the retry's:** the lead re-creates the engineer's task with the same title, and three dead runs in a row on one task is a release. A rerun of a flaky required check is not one (**A red check your change did not cause**).

**Time the company was paused does not count toward the working day.** The warden publishes every pause in `$BUGFIX_SPOOL/pauses.json`, a list of the last 20 windows `{"paused_at": "<UTC>", "resumed_at": "<UTC>" or null}` (null means paused now), good to about five minutes. The lead works out the limit: `claimed` is the time of the `[feature-org] claimed` comment and `now` the current UTC time; for each window take `max(paused_at, claimed)` to `min(resumed_at, now)` (`now` when null), skip it if the end is not after the start, and add the lengths as `paused_minutes`. The ticket is out of time when `now - claimed - paused_minutes` is more than 480 minutes. A missing file means no pause is recorded. Time a ticket spent resting before its claim is not counted, because the clock starts at the claim. Spans between a `[feature-org] paused: mobile access not live at <UTC>` comment and its `[feature-org] resumed: mobile access live at <UTC>` comment (**Two repositories, one code base**) are paused time too, and are added to `paused_minutes` the same way.

Past a per-ticket limit the lead releases the ticket (**Claiming and releasing**) with what it learned, **but finishing beats releasing**: first merge whatever meets every merge condition at the moment of the pass, because a release closes a green PR. A PR with QA's `Verdict: merge` and green checks that waits only on the machine proof is not released for time; it gets one more working day, which starts when the first ends, is another 480 minutes less paused time, and happens once per claim (960 minutes less paused time in all), and is then put back (**Putting a ticket back**).

Past two hours on any one step, the lead says in its pass summary where the time is going, as `CLAUDE.md` asks.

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

A feature works on local, remote and phone, so it is built in both repositories, `Uplift-Foundation/Orbweaver` and `Uplift-Foundation/Orbweaver-Mobile`, treated as one code base, laid out the way a person here has them: Orbweaver-Mobile is cloned at `mobile/` inside the Orbweaver checkout. Paperclip gives each ticket its own Orbweaver worktree; a ticket that needs the mobile repository adds the clone there. **A feature is never put back because it needs mobile;** it waits before the claim when the org's token cannot reach the mobile repository, and stays claimed with its clock stopped if access drops afterwards. The process (claim, branch, PR, QA, merge, limits) is the one above. Only the rows of this table differ:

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

**Check that mobile is reachable before claiming.** Read `$BUGFIX_SPOOL/access.json`: mobile is live when it lists `"mobile": true` under `repos` (a clone proves nothing, since it can succeed through a credential helper the org's token has no part in). A feature that needs mobile (any acceptance criterion on the remote or phone surface) and finds it not live is **not claimed**: outcome 4, no Jira write, counted on the report's `Waiting on mobile access` line. **If access drops after the claim,** the ticket stays claimed and nothing is put back or released: the engineer finishes what needs no mobile push, the lead comments `[feature-org] paused: mobile access not live at <UTC>` when it sees it and `[feature-org] resumed: mobile access live at <UTC>` when it is back, and **Limits** leaves that span out of the working day.

**A feature in both repositories is one ticket with two PRs**, one in each, on the same branch name, each gated by its own row. QA reviews both and posts its comment on each. The ticket moves to Testing when the first PR opens and to Done only when both are merged; the Done comment names both merge shas. Merge the one the other depends on first (usually mobile's contracts, then the desktop reader). **A feature with one PR merged is never released.** It stays claimed in Development, and finishing the second PR comes before anything else. If it truly cannot finish, it is put back (**Putting a ticket back**) with `[feature-org] stopped: half merged; <repository> PR #<n> merged at <sha>; <the other repository> PR #<m> not merged because <why>; continue from branch <name> at <sha>`, and a retake starts there (**Continuing kept work**).

**Never on mobile:** edit `.github/workflows/`, bump `CURRENT_PROJECT_VERSION`, upload to TestFlight, deploy the relay, or push to `main` or `develop`.

## Branch, commits, PR

- Branch `feature/pc-<change>`, from `origin/develop`, named for the change and not the ticket key. Never rename a pushed branch. A rebase of your own `feature/pc-*` branch is pushed with `git push --force-with-lease`; never force-push anything else.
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

- names the head sha it reviewed and the checks its repository's row requires: **both rids**, `osx-arm64` and `win-x64`, on an Orbweaver PR, and `relay`, `contracts` and `tools` (plus `android` and `snapshots` where the row requires them) on a mobile one, with what each said at that sha;
- says which suites ran and what was confirmed on a machine against what is assumed, including the coverage of the added lines and the screenshots read on both rids;
- gives the real-machine proof: the machines installed, the observation, its negative control, and the remote observation, with the phone sentence;
- ends with `Verdict: merge` or `Verdict: fix`, and for `fix` exactly one list, sent as one batch.

QA runs the targeted tests for whatever it sent back and leaves the full regression to CI; it does not rerun suites CI has passed at the same sha.

**A PR that conflicts with `develop`** (`gh pr view <n> --json mergeable` says `CONFLICTING`) gets no CI, so its checks stay pending and nothing merges. The lead reads `mergeable` on every open org PR each pass. On a conflict it counts the ticket's earlier rebase tasks and, if fewer than three, opens an engineer task to rebase (not a fix round). That task permits `git push --force-with-lease` on that `feature/pc-` branch only, and afterwards the lead gives QA a fresh task at the new sha: an old verdict never carries over, because a rebase changes the sha and condition 1 below needs a verdict at it. Separately, a fourth conflict on one ticket is a release (**Limits**): a conflicting PR cannot merge, so nothing else outranks it.

**The lead merges** with `gh pr merge <number> --repo <the PR's repository> --squash` only when **all** hold at that PR's current head sha:

1. QA's latest comment names that sha and ends `Verdict: merge`.
2. The merge gate for that repository (the table in **Two repositories, one code base**; `build` for Orbweaver, the named checks for mobile, never one repository's checks for the other's) is green at it (`gh pr checks`), read by the lead, not taken from QA's word.
3. When the architect stage ran, the architect's latest comment names that sha or an earlier one with only QA's batch on top, and ends `Review: ok`.
4. The PR touches no `.github/workflows/` or `.github/actions/` file (it would have been put back, saying which line), and the body has `## Verified`, `## Not verified` and an `Installed on:` line.
5. The head is still that sha, re-resolved at the moment of merging.
6. The ticket still has `org-ready`, re-read at the moment of merging: its removal is Warren's stop order (**Features outside Refinement**, outcome 2), and a ready PR is not merged after it.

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
| mobile access lost or back | none | `[feature-org] paused: mobile access not live at <UTC>`, later `[feature-org] resumed: mobile access live at <UTC>` |
| settled | Development or Testing to Done or Refinement | `[feature-org] settled:`, why (only a ticket carrying the org's `claimed` comment; a merged PR with nothing else open names it; a lost claim goes back to Refinement) |

A ticket is Done when the change is on `develop`, never earlier. An approved but unmerged PR stays in Testing. When settling a claimed ticket (**Features outside Refinement**), one a person moved or commented on in the last 72 hours is left alone; that never stops taking a ready ticket.

## GitHub access

Your GitHub identity is the App the bug org also uses (bot login `orbweaver-bugfix[bot]`, shared, installed on both repositories), with a token minted for this company in `$BUGFIX_GH_TOKEN` (the shims are shared with the bug org and read the `BUGFIX_*` names, so a feature run uses them too). The token reaches both repositories, Orbweaver and Orbweaver-Mobile, and never carries the workflows permission. **The login is shared, so it never tells you whose PR it is:** a PR is this org's only when its head branch starts `feature/pc-`, and a `bugfix/pc-` one is the bug org's, whatever its author. Paperclip blanks `GH_TOKEN` and `GITHUB_TOKEN` in your environment, and every shell command starts fresh, so begin **every** command that runs `gh` or `git`, including `git commit`, with:

```
export GH_TOKEN="$BUGFIX_GH_TOKEN"; export GIT_CONFIG_PARAMETERS="'credential.helper=' 'credential.https://github.com.helper=!gh auth git-credential' 'user.name=orbweaver-bugfix[bot]' 'user.email=360784342+orbweaver-bugfix[bot]@users.noreply.github.com'"; <your command>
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
Stopped by a person: <n> (<keys>)
Put back, next try: <n> (<keys, the time of the next try and its route>)
Out of reach: <n> (<keys and the one thing each needs>)
Waiting on mobile access: <n> (<keys>)
Settled: <n> (<keys and the outcome>)
Ready, queued: <n> (<keys>)
Waiting on another team: <n> (<keys and why>)
Put back: <n> (<keys and the sentence>)
Released: <n> (<keys and why>)
Drafts: <n> unapproved (<keys>), <n> written this pass
Left untouched: <n> (<keys, and why>)
```

Every ticket the first query returned, and every ticket the second returned that carries the org's `claimed` comment, is in exactly one line. `Stopped by a person`, `Put back, next try`, `Out of reach`, `Waiting on mobile access` and `Ready, queued` are not defects. **No line may say a ticket waits for a person**: a pass whose report needs one is reporting a defect in these rules, and the lead says so in its summary. **Left untouched** is for a ticket that got no outcome; each one there is a defect of the pass and says why.

## Never

Install on any machine yourself, run `ssh`, or take `/tmp/ow-install.lock`. Send keyboard or mouse input to `macbook`, sign in to a real account, answer an approval to get a proof, or run anything on a phone. Take a Kawika Miller ticket or PR, or another team's. Move a ticket that is not a `Feature`, or one this org has not claimed. Post a second set of questions. Push to `develop`, `main` or another team's branch. Create a tag or a release. Edit `.github/workflows/` or `.github/actions/` in either repository (a job's time limit goes through the warden, **Nothing waits on a person**). Do any of **Never on mobile**. Paste a secret, a token, a home path or a hostname into a PR, comment or commit.
