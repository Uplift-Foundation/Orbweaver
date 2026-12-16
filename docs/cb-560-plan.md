# CB-560: questions and approvals without the screen

Plan for answering Claude Code's questions and approvals through its
`PermissionRequest` hook. Code was read from `origin/develop` at `a72cbf99d`.
The hook's behaviour is the ticket's table (Claude Code 2.1.348, macOS); nothing
here was re-measured. Anything marked **(Ines)** waits on QA's measurements.

## 1. The contract (engineers start here)

### Pieces

- **Helper**: `OrbweaverAsk.sh` (macOS, Linux) and `OrbweaverAsk.ps1` (Windows,
  and WSL through `powershell.exe`, the way the WSL snippet already calls
  `OrbweaverHook.ps1`). Installed beside `OrbweaverHook.*`. A separate script,
  so `OrbweaverHook.*` is not touched and keeps printing nothing for Codex.
  It is registered for Claude Code only, never in Codex's or Grok's config.
- **Directory**: `<status dir>/ask/`, where `<status dir>` is exactly what
  `OrbweaverHook` and `StatusDirectory.Path()` resolve today
  (`ORBWEAVER_STATUS_ROOT`, else the per-user temp dir, else `TMPDIR`, `/tmp`;
  on Windows the baked `-TempDir`).
- **App side**: one store, `AskRequests`, which owns the directory.

### Files in `ask/`

| File | Written by | Meaning |
| --- | --- | --- |
| `.app` | app, rewritten every 5 s | `{"v":1,"pid":<app pid>,"beat":<counter>}`. The app is running and speaks this contract. |
| `<id>.req.json` | helper, once | One open request. |
| `<id>.ans` | app, once | The verdict for that request, and only that one. |
| `seen/<session_id>` | helper `hello`, touched each time | Empty. Its mtime is when this session last ran the hook. |

`<id>` is 32 lowercase hex characters from the OS random source, made by the
helper per invocation. Every file is written to `.<name>.tmp` in the same
directory and renamed into place, so a reader never sees half a file.

### Request (helper to app)

One JSON object on one line. `payload` is Claude Code's stdin, byte for byte:
the helper concatenates and never parses it.

```json
{"v":1,"id":"5f1c0a9e7b3d4c2e8a6f0d1b2c3e4f5a","pid":41197,"at":1797372478,"deadline":1797458878,"payload":{"session_id":"4a9c4185-5f5d-4718-bdac-fdefe3f177cc","transcript_path":"/Users/me/.claude/projects/proj/4a9c4185-5f5d-4718-bdac-fdefe3f177cc.jsonl","cwd":"/Users/me/proj","prompt_id":"5f0bb8db-d995-4cbd-ab97-85a59e635525","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"A warm, bold red that stands out clearly against most backgrounds."},{"label":"Blue","description":"A cool, calm blue that reads as steady and dependable."}],"multiSelect":false}]}}}
```

(The payload is a real one from the spike with the home path shortened and four
fields the app does not read left out. `pid` is the helper's own pid, `at` and
`deadline` are Unix seconds.)

### Verdict (app to helper)

Two lines. Line 1 is Orbweaver's envelope. Line 2 is what the helper prints to
stdout, verbatim, and exists only when `kind` is `answer`.

```
{"v":1,"id":"5f1c0a9e7b3d4c2e8a6f0d1b2c3e4f5a","kind":"answer"}
{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow","updatedInput":{"questions":[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"A warm, bold red that stands out clearly against most backgrounds."},{"label":"Blue","description":"A cool, calm blue that reads as steady and dependable."}],"multiSelect":false}],"answers":{"Which colour?":"Blue"}}}}}
```

A withdrawal (the question ended some other way) is line 1 alone with
`"kind":"withdrawn"`. The helper prints nothing for it.

Line 2 shapes, all built by the app in C#:

- Question: `allow` with `updatedInput` = the request's `tool_input` plus
  `answers`, a map from each question's text to the answer string (measured).
  A typed answer is the typed string (measured). A multi-select answer is its
  labels joined with `, ` (measured: the spike sent `Saw, Tape` and Claude
  read back both).
- Approval, allow: the bare `{"behavior":"allow"}` (measured for Bash).
  `updatedInput` is sent only where it is needed: a question's answers, and
  `ExitPlanMode`, which a bare allow does not approve (measured: the form
  stayed and the tool never ran; with its input echoed it ran). It is not
  echoed for other tools: the hooks docs say a modified input is checked
  again against deny and ask rules, which is an untested path that could
  prompt twice, and for a Write it would copy the whole file content.
- Approval, "don't ask again": that allow plus `"updatedPermissions":[<the one
  entry of permission_suggestions the person picked, verbatim>]`. Measured:
  a Bash `addRules` entry is written to `.claude/settings.local.json`, for
  that exact command, and persists; a Write's `setMode acceptEdits` entry
  switches the session's mode and later Writes fire no hook. Only the picked
  entry is ever forwarded, and never without that pick.
- Approval, deny: `{"behavior":"deny","message":"<note>"}` (measured for Bash
  and `ExitPlanMode`; the text reaches the model as an error result). With no
  note the message is the fixed text `Declined from Orbweaver.`
- `ExitPlanMode`: its plan is `tool_input.plan` and it has no suggestions.
  A hook allow lands the session in default mode (measured), where the
  terminal lets the person pick the mode. Someone who runs in bypass would be
  asked about every edit after approving a plan from a phone. A `setMode` in
  `updatedPermissions` on the same allow does set the mode (measured). Even
  so, **plan approvals are not answered through the hook in this ticket**:
  the terminal's choices depend on the mode the session was in before plan
  mode, and the payload does not carry it, so Orbweaver would offer fewer
  choices or land in a different mode. The store withdraws an `ExitPlanMode`
  request as soon as it reads it, so the helper exits, no request is open,
  and today's reader handles the plan. The follow-up is CB-563.

  The PR's named gaps are three: teammates' questions and approvals
  (CB-562), plan approvals (CB-563), and always-ask approvals, which reach
  the panel and phone through the hook and still need a readable dialog for
  Yes.

### What the helper does

`OrbweaverAsk.sh ask <seconds>` (the `PermissionRequest` hook):

1. Resolve `<status dir>/ask`. Create it mode 700. If it or its parent is a
   symlink, is not owned by this user, or cannot be set to 700: exit 0.
2. Read `.app`. If it is missing or its `pid` is not alive: exit 0, writing
   nothing. This is the "Orbweaver is not running" case and the terminal form
   carries on as today. The grace period in step 5 is for a request already
   open, never for this first check.
3. Write `<id>.req.json` (umask 077), then poll every 250 ms for `<id>.ans`.
4. A verdict counts only if it is a regular file, not a symlink, owned by this
   user, and line 1 holds this `id`. `answer`: print line 2. `withdrawn`: print
   nothing. Anything else: print nothing.
5. Every 10 s, re-read `.app`. It is live when its pid is alive and its
   content has changed in the last 30 s (an unchanged beat is a crashed app
   whose pid was reused). The first check that finds it not live starts one
   grace period of 10 minutes. A live `.app` inside that time, from the same
   app or a new one, cancels it. Exit only when the grace period runs out. An
   update or a relaunch never loses an open question.
   At the same check, exit at once if the helper's parent process is gone:
   Claude Code has ended and nobody is left to read an answer. No grace
   applies to that. Under WSL this check is switched off by `-NoParentCheck`
   in the WSL command: what the parent of `powershell.exe` is there has
   not been measured, and a short-lived one would end every question in
   seconds. WSL is listed as not verified in the PR.
6. Exit at `deadline` (`at` + `<seconds>`). The installer passes `86400`
   (24 hours) and sets the hook's `timeout` to `86430`, so a question asked
   in the evening is still answerable in the morning. That Claude Code accepts
   a timeout that long is unmeasured **(Ines)**.
7. On every exit, signals included: delete `<id>.req.json` and `<id>.ans`.
   **The request file disappearing is the helper's acknowledgement.**

Always exit 0, never write stderr, and print at most that one line. No verdict,
a bad verdict or any error means "print nothing", which Claude Code treats as
no decision (measured: the terminal form stays and works).

`OrbweaverAsk.sh hello` (on `SessionStart` and `UserPromptSubmit`): read
`session_id` from stdin, and if it matches `^[A-Za-z0-9_-]+$`, touch
`seen/<session_id>`. Print nothing, exit 0. It does not check `.app`. Its
hook entries are `async`, so it never slows a prompt.

Esc needs no mode of its own. Claude Code signals the waiting helper when the
person presses Esc (QA's case 6, as relayed by the lead; I have not seen the
capture), the helper's exit path deletes its request file, and the app drops
the request on the missing file. An `Interrupt` hook was planned for this and
is not used.

### What the app does (`AskRequests`)

- Starts by setting `ask/` to mode 700 (refusing the channel if it cannot, so
  it writes no `.app` and every helper exits at step 2), then writes `.app`.
- Adopts every `*.req.json` whose name matches `^[0-9a-f]{32}\.req\.json$`,
  whose `id` equals its name, whose helper `pid` is alive and which is under
  1 MiB. That is also the restart case: a new app instance picks up questions
  still waiting, from their first step.
- Per session, the **oldest** open request is the one shown. Later ones queue.
- Withdraws a request (writes `kind: withdrawn`) only on a signal that means
  this question is over:
  - the transcript holds the matching tool call **and** a result for it; or
  - the session has ended: its process is dead or its status file is gone.

  Subagent requests are not held as built (see "Subagent approvals are let
  go at once" below), so the next paragraph applies only with that switch
  on.

  A subagent's calls are not in the session's transcript. Measured from logs
  on one Mac: across 12 subagents, 140 of 141 tool calls were absent from
  the main file and were in `<session>/subagents/agent-<agent_id>.jsonl`,
  the file name matching the agent id every time. The payload carries
  `agent_id` and only the main `transcript_path`, so for a request with an
  `agent_id` the store builds that path and reads it. Identical requests are
  told apart by `agent_id` as well. A missing file is "unknown". Not
  checked: agents started by a workflow or by another subagent, which may be
  stored deeper.

  Identical requests. Among open requests with the same session,
  `agent_id`, tool and input, only the newest can be live, so only the
  newest is offered, and when it closes the older ones are withdrawn with
  it so their helpers exit. The reason, measured on 2.1.348 with one trial
  each for an MCP tool and Bash: two identical 30-second calls in one turn
  raised the second hook only when the first call had finished (0.14 s
  later for Bash). So a first call's result always predates the second
  request, the "newer than the request" rule cannot close the second card
  on the first call's result, and no count of earlier requests is needed.
  Not tested: a different tool overlapping, which the input comparison
  tells apart, and a subagent's call overlapping the main session's, which
  `agent_id` does. If hooks ever do overlap for identical calls, the older
  one is answerable only at the terminal and nothing wrong is approved.

  A result only counts if its transcript row is newer than the request's
  `at`. An identical call made earlier in the session (the same command run
  twice, the same MCP call repeated) has a result that predates the request
  and says nothing about it. The request's time is whole seconds, so a
  result counts only from the following second on.

  A tool call that is not in the transcript means "unknown", never "over":
  an MCP approval was seen waiting for minutes with no row for its call.
  The status file saying `idle` is **not** a signal: a teammate or background
  subagent can need an approval while the main session is idle. The
  transcript rule is what closes a request answered in the terminal, which
  leaves its helper running (measured). The call's row may be written late
  (seen with an MCP approval), so the transcript is read again on every check
  and the request is matched whenever its row and result appear.
- Drops a request when its file is gone or its helper pid is dead.
- Counts a session as ended only when two checks in a row say so; one
  missed read of a status file ends nothing.
- When a verdict is written and not taken within the wait, waits five
  seconds more and then takes the verdict back by rename before reporting
  "try again". If the verdict is already gone, it was taken. "Taken" means
  the helper removed its request; Esc at the desk in the same instant looks
  the same, and that ambiguity is accepted.
- On the phone, a request's card is minted again quietly when its prompt
  lifetime runs out: still answerable, no second push.
- Writes `withdrawn` for a request it reads and will not present (too large,
  unparseable, or a tool it does not show), so the helper does not wait out
  its deadline. A file that is a link or not this user's is left alone.
- Never writes an `answer` nobody gave. There is no default answer.

### The interface slices B and C share

```csharp
internal interface IAskRequests
{
    AskRequest? OpenFor(string sessionId);   // the oldest open request, at its current step
    bool Answers(string sessionId, DateTimeOffset processStart); // seen/<session_id> is newer than the session's process
    event Action<string>? Changed;           // session id: a request opened, moved a step, or closed
    Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer);
}

// Kind is "question" or "permission". Form is non-null for a question and has the
// same shape AskFormTranscript.ReadForm gives today, option keys "1".."n".
internal sealed record AskRequest(string Id, string SessionId, string Tool, string Kind,
    AskForm? Form, ChatPrompt Prompt, IReadOnlyList<string> Preview, string StepHash, string? Plan)
{
    // An always-ask tool: Yes can only be given by the verified key press.
    public bool TerminalOnly { get; init; }
    // The MCP server's name from the payload, and the tool's input as sent, for the
    // key procedure to compare with the dialog. Never compared through Preview.
    public string? McpServer { get; init; }
    public JsonElement? ToolInput { get; init; }
}

// Exactly one of: Key (an option; on a multi-select step it toggles that box and the
// step stays), Keys (a multi-select's whole selection, set at once), Commit (a
// multi-select step moves on with its ticks), Text (typed into FreeTextKey), or
// Key + Note (deny with a reason). The phone sends Keys; the mirror sends Key then Commit.
internal sealed record AskAnswer(string? Key = null, IReadOnlyList<string>? Keys = null,
    bool Commit = false, string? Text = null, string? Note = null);

internal enum AskOutcome { Took, Advanced, Changed, NoEffect, Refused }
```

`Took`: verdict written and the helper acknowledged within 2 s. `Advanced`: a
multi-question form moved to its next question, nothing written yet. `Changed`:
`stepHash` is not the current step, or the request is gone. `NoEffect`: verdict
written, no acknowledgement. `Refused`: not an option of this step.

`Answers` is true only when `seen/<session_id>` was touched after the session's
process started. A marker left by an earlier run of the same session id (a
session resumed without the hook) does not count, so that session is never
typed into blind. A caller that cannot name the process start gets false.

`StepHash` is base64url SHA-256 over `ask`, the request id, the step index and
the step's title, options and ticks. It goes out as the relay's `screen_hash`
and the mirror's `fp`. The desktop near side only stores and echoes `fp`
(read in `RemoteControlChatSession.Prompts.cs`). That the phones only echo
`screen_hash` is **assumed** from the frame's design and was not read in the
mobile code: slice B checks it before relying on it.

## 2. Decisions

**1. Channel: files, with a separate helper.** An http hook to a loopback port
was the alternative. Files win on four counts: a question survives an app
restart (the helper is still waiting and the new instance adopts its file);
there is no port to choose, collide on or discover; WSL works unchanged through
`powershell.exe`; and "who may answer" becomes directory ownership rather than
whoever bound the port first. An http hook also leaves "does Claude Code drop
the request when the terminal answers" unmeasured, where a helper we wrote ends
when we say.

**2. How the helper learns its question is over.** Claude Code does not stop it
(measured), so every case has an owner:

| Case | What ends the helper |
| --- | --- |
| Answered from Orbweaver | The `answer` verdict. |
| Answered at the desk | The app sees the matched tool call get a result in the transcript and writes `withdrawn`. |
| Esc | Claude Code signals the helper, which deletes its request file on exit; the app drops the request. |
| Session ended | The app sees the session's process or status file gone and writes `withdrawn`. |
| App not running | `.app` missing or its pid dead: exit before writing anything. |
| App quits or crashes mid-question | `.app` not live for 10 minutes. The terminal form is untouched throughout. |
| App restarted or updated mid-question | Nothing: a live `.app` inside the 10 minutes cancels the grace period and the new instance adopts the request from its first step. |
| Hook timeout | The helper's own `deadline`, 30 s earlier. If Claude Code kills it first, the app drops the request on the dead pid. How Claude Code kills at timeout is unmeasured **(Ines)**. |

The payload has no `tool_use_id`, so the app finds the call in the transcript by
`tool_name` and an equal `tool_input`, taking the newest call with no result,
and remembers its id. Until a match is found the request is "unknown" and only
the session-ended rule can withdraw it. Whether the transcript already holds the call when the hook fires
is known for `AskUserQuestion` (CB-327, CB-557) and known to be **false** for
at least one MCP approval.

Who can reach the hook, measured on 2.1.348 (tmux teammate mode; in-process
teammate mode not measured):

| Asker | Question | Approval |
| --- | --- | --- |
| Main session | Hook fires. | Hook fires. |
| Subagent | Cannot ask (refused at spawn). | Hook fires with the parent's `session_id` plus `agent_id` and `agent_type`. The store withdraws it on read; see below. |
| Agent-team teammate | **No hook fires anywhere.** The form is drawn in the lead's pane. | **No hook fires anywhere** (re-measured with the dialog's "from the … agent" header read; an earlier result that said the lead's hook fires was withdrawn). |

**Subagent approvals are let go at once** (lead's ruling). On 2.1.348 every
subagent runs in the background, and Claude Code waits for the hook before
it shows a background subagent's dialog. Measured by Ines:

- With no hook installed: the dialog is up in the main view within 3 s, the
  session record says `waiting`, a `permission_prompt` Notification follows,
  and the screen reader finds all four options in a wide pane.
- While our hook holds the request: none of that happens. No dialog
  anywhere in the terminal, the record stays `busy`, no Notification.
- After the helper is released: all of it happens within about 2 s.

So holding the request makes the terminal look frozen for as long as it is
held, up to the 24 hours, and letting go loses nothing compared with today.
The store therefore withdraws a request that carries an `agent_id` as it
reads it, as it does a plan, behind a switch that ships off
(`AskSeams.HoldSubagentRequests`). A subagent's
approval stays on the screen reader's path, with that path's pane-size
limits. An earlier line in this plan, that such an approval leaves the
record `busy` and fires no Notification, was one measurement taken under
our own hold and described the hold, not Claude Code.

**Nothing is typed for five seconds after a request is let go.** On the
shipped path the subagent's dialog was on screen about 0.4 s before the
session record said `waiting` (one trial at cbf52a1ff, 100 ms samples), and
in a 12x23 pane the screen read as Unknown with no dialog mark, so for that
moment the typing check would have allowed text, and an Enter, into an
approval. Two things close it, each on its own: the store says
`JustLetGo(session)` for 5 s and every typing path refuses on it, the
phone's included, and the two marks a 12-column pane leaves of that dialog
(` ↑ 55 more …`, ` · esc to…`) now count as a dialog. Over 95 samples of one
real run the marks are found in all 49 with the dialog up and in none of the
46 idle or busy ones.

Considered and not built: holding for a fixed short time and then
releasing (any hold freezes the terminal, and a short one still strands a
phone), and a manual release from the panel's "Answer in the terminal"
link (only needed if there is a hold). The full answer is **CB-566**: the
dialog at the terminal and a clean card at the same time, answered by a
checked key press.

So a teammate's question or approval can only come from the screen reader,
on the lead's session, and stays there. Esc in the lead dismisses it with no
hook involved.

Teammates' questions and approvals are a named gap in this ticket: they stay
on the screen reader, so a small lead pane can still hide one. Measured, for
the follow-up: `PreToolUse` fires in the teammate's own session with the full
input and the `tool_use_id` before the form, and `Notification` fires in the
lead about a second after. A `PreToolUse` hook held open
for them was considered and rejected: it would keep the form off the terminal
while it waited. The follow-up is CB-562.

**3. One answer, one request.** The helper reads only `<its own id>.ans` and
checks the id inside it. The id is random per invocation, so two sessions, a
teammate, or the same question asked twice can never share one. On the wire,
each step's `StepHash` includes the request id, so a panel or phone holding an
older identical question is refused `prompt-changed` / `stale_prompt`, which is
stricter than today's screen hash. A leftover helper cannot take the next
question's verdict, which is the fault the spike showed.

**4. Who may write a verdict.** Only this OS user. On macOS the directory is
under the per-user temp dir, which is mode 700 (checked on this Mac mini only;
`orbweaver/` inside it is 755, so `ask/` sets its own 700). Under the `/tmp` fallback the
helper requires `ask/` and its parent to be real directories it owns, mode 700,
and requires the verdict to be a regular file it owns: another user cannot make
a file owned by us. If any check fails the helper exits silently and never
falls back to a looser place. On Windows and WSL the directory is in the user's
profile and its ACL is the control; the ownership test means nothing on a WSL
`/mnt/c` mount, so it is not relied on there. A process already running as the
same user is out of scope: it can type into the terminal today. Nothing is ever
allowed by absence, by timeout, or by a file that fails a check.

**5. Feeding the panel, peers and phones. No frame changes.** The rule every
choice below is held to: answering from Orbweaver never gives the person fewer
choices, or a different result, than the same answer in the terminal. `AskRequests`
holds one form state per request and is the single source all three read, the
role the shared screen plays today.

- A question becomes the same `AskForm` the screen reader produces, one
  question per step, so a multi-question form still goes out as one prompt per
  question and, with more than one question, ends on the same review step.
  Keys, `multi`, `text`, tabs and `commit` keep their meanings. The answers are
  collected in memory and written as one verdict at the end.
- An approval becomes a `permission` prompt with options the app writes:
  `Yes`, then one option per usable entry in `permission_suggestions`, then
  `No` and `No, and tell Claude what to do differently`, numbered in that
  order. `OptionKinds.Classify` already reads those as approve, always, deny
  and tell. Which entries are usable, and their words:
  - `addRules` with destination `localSettings`:
    `Yes, and don't ask again for <the exact command> in this project, from
    now on`. The command is shown whole, never shortened, because the rule is
    written to the project's `.claude/settings.local.json` and outlives the
    session. An `addRules` with any other destination is not offered until
    measured.
  - `setMode` with mode `acceptEdits` and destination `session`:
    `Yes, allow all edits during this session`, the terminal's own wording,
    which phones can already press today (`OptionKinds.Classify` reads it as
    `always`, and `OptionModes.IsMode` does not call it a mode).
  - Any other `setMode` (auto, bypass, plan), `addDirectories`, and any type
    not listed here: not offered. Add one when a measurement shows what it
    does.

  The scope the phone signs is what `ScopeOf` makes of the label, so for both
  the whole label is the scope. Read on the desktop side: the frame carries
  `scope` as a free string, the phone signs it, and rule 7 picks the `always`
  option whose scope equals the signed one, so two such options need only
  differ, which they do. Both rulings are expressible as they are. One limit:
  the sealed push is capped (`PushSeal.MaxE`), and a very long command is a
  long scope that `FitPush` may not fit, in which case the prompt still
  arrives and the alert carries less. That is how a long always-allow label
  behaves today. The mobile side is being read by B. With no usable suggestion the option is
  absent. The preview is the tool name and its whole input (command, path and
  content, the plan from `tool_input.plan`, or an MCP tool's arguments). No
  option is ever preselected: `CursorKey` is null on every approval.
  A surface with a length limit (the mirror cuts a label at 200 characters)
  never shows a "don't ask again" label cut: if it would be cut there, that
  option is left out on that surface. Tool input that is cut says it was cut.
- Relay: `PromptFrames.Prompt`, `resolved`, the refusal codes and the sealed
  push are unchanged. `AnswerGate` rules 1 to 5, 7 and 8 are unchanged; rule 6
  ("a fresh capture hashes to the pending one") becomes "the request is still
  open at this `StepHash`" for hook-fed prompts.
- Mirror: `PROMPT` returns the same `WirePrompt`, built from the form with
  `fp` = `StepHash`; `ANSWER` carries the same `fp`, `key`, `act` and text.
- "Don't ask again" is in this ticket: case 3 confirmed `updatedPermissions`
  for Bash and Write (one trial each). It uses today's always-allow path
  unchanged (read in `AnswerGate.Classified` and `Rule7`): the option's label
  is classified by `OptionKinds.Classify`, which gives kind `always` and the
  scope; the phone signs that scope; and rule 7 compares it with a fresh
  classification of the request's own options. So the label must be written
  so that `Classify` gives `always`, and must avoid the phrase `start with`,
  which `ScopeOf` would read as a prefix when the rule is the exact command.
- A tool that always asks (an MCP tool marked
  `anthropic/requiresUserInteraction`). Measured on 2.1.348: the hook fires,
  and **a hook allow is ignored**, bare or with `updatedInput`; the dialog
  stays and the tool does not run. A hook deny with a message **is** honoured
  (measured: the model got the message).
  - Recognised as: an `mcp__` tool whose `permission_suggestions` is empty or
    absent. In QA's recordings an ordinary MCP approval carries one
    suggestion and an always-ask one carries none; `mcp_server` is on both
    and tells nothing. A wrong guess is harmless: the path below also works
    on an ordinary MCP dialog.
  - Shown from the payload like any approval (tool, whole input, `Yes` and
    `No`, nothing preselected, no "don't ask again"). **An allow verdict is
    never written for one.**
  - Allow presses one key, Enter, and only when everything below holds:
    capture the pane; confirm the dialog is this request's (the rule below);
    confirm `Yes` is highlighted; capture again and confirm the same dialog
    with `Yes` still highlighted; then Enter. A highlight anywhere else is
    refused: no arrow key is pressed, since only Down has been measured.
    Then withdraw the request as soon
    as a successful capture no longer shows that dialog, or the transcript
    shows the result, whichever is first: an open request blocks typing, and
    a tool can run for minutes. A failed capture is not "gone". If the same
    dialog is still up after the retry window, the card stays and the answer
    is reported as not taken.
  - Measured keys on the numbered form (`1. Yes` preselected, `2. No`):
    Enter or `1` is Yes, Down moves to No, `y` and typed text do nothing,
    Esc cancels. The procedure reads the highlight off the screen both
    times; it never assumes what is preselected.
  - What ties the dialog to the request. The dialog's heading shows the
    tool's display title, not its name, so a name check alone would refuse
    real connector tools. The rule: the dialog names the same server, this
    is the session's only open request, and every field of the input
    matches whole, compared exactly (case kept, a whole value, not a
    substring) and only against the dialog's own rows, from its heading down
    to its last option, never text above it. Reading the whole screen breaks
    on a real case: a request answered at the desk is still open for a
    moment while a second call to the same tool raises its dialog, with the
    first call's values still drawn above. A tool with no input fields is
    the one exception to dropping the name: there the heading's title must
    contain the tool's name, because nothing else ties the dialog to the
    request.
    One more refusal closes the hole this leaves: a dialog whose heading
    says it is from another agent is a teammate's, which never becomes a
    request (CB-562), and could show the same server and values for a
    different tool. It is refused, and the "from the … agent" text is
    looked for on every row of the dialog's block, since where it sits on
    an MCP dialog is not yet captured. The heading must be readable whole and
    end in `(MCP)`: the "from the … agent" text has only been seen on a Bash
    approval so far, and a heading that is cut could hide it.
  - Values are compared row by row, exactly, with whitespace optional only
    where a long value wraps onto the next row. Ignoring whitespace
    everywhere would let `a b` pass for `ab`.
  - Two limits, named in the PR if this procedure ships:
    - A value containing a quote, a backslash or a line break cannot be
      approved from Orbweaver. How Claude Code draws such a value has not
      been captured, so it never matches and the press is refused. A long
      email body is the usual case.
    - After a request is answered at the desk it stays open for up to two
      seconds, and the next call's dialog can be up before that call's own
      request file exists. If the new call is identical in every detail, a
      Yes given on the first card in that moment approves the new call.
      Accepted (lead's ruling): it is the same call the person agreed to.
  - After Enter, the dialog counts as gone only on two captures in a row
    that do not show it.
  - Just before Enter the store re-reads its folder, and the press is
    refused if this request has closed or another has opened for the
    session.
  - One shared class holds the per-pane lock and can zoom under it; the
    typing gate and this procedure both go through it, so neither can act
    on a pane without the lock.
  - Refuse, and keep the card, if any step fails or if the dialog could
    belong to more than one open request. Two calls to the same tool in one
    turn is a real case (two permanent deletes asked for together), and a Yes
    on the wrong one cannot be undone. Two identical calls cannot be told
    apart and are both refused. Measured: Claude Code shows such calls one
    dialog and one hook at a time, the second hook starting only after the
    first is resolved, so two open always-ask requests for one session is
    not expected; the refusal stays as the guard.
  - An input value cut off on screen is accepted only when all of these
    hold: this is the session's only open request, the tool name matches,
    every visible part of each value matches the payload, and the dialog
    itself marks the cut. The terminal shows a person no more than that.
    Otherwise refuse. The card always says when it hides part of the input.
    Whether the dialog marks a cut clearly is unmeasured **(Ines)**; if it
    does not, a cut value is refused.
  - A small pane drops the dialog's footer line while the options stay
    visible (measured at 55x11 and 24x23), so the reader must not require
    the footer. The title is cut there too. The tool name is still
    required: a pane that does not show it whole is zoomed, and refused if
    the zoomed read does not show it either.
  - Every measurement in this section is one trial on 2.1.348.
  - **A time limit** (lead's ruling). This procedure is the only code here
    that can approve something by pressing a key, and it has to pass two
    reviews. If it has not when the rest is ready for CI, the ticket ships
    without it: the store withdraws an always-ask request on read, as it
    does a plan, those approvals stay on today's screen path, and the key
    press moves to its own ticket. The marker on the request makes that one
    switch.
  - **The switch is off as built** (a constant, `AlwaysAskToolsOn`), and
    this ticket ships with it off (lead's ruling). Switching it on is its
    own ticket, with these conditions:
    - one shared path for the panel, the peer and the phone, built on the
      panel's version. As built there are two: the phone's in
      `PromptPipeline` and the panel's and peer's in `FormAnswer`;
    - Yes decided by the option classifier's kind, not by the label's text;
    - a refused Yes tells the person on the phone or a peer to answer at
      the terminal. As built only the panel shows the reason; the phone and
      the peer get a generic refusal and the reason goes to the log;
    - a missing key seam refuses everywhere, so a test can never press real
      keys;
    - exceptions from the key press and the withdrawal caught on the phone
      path too;
    - both reviews of the callers, and the procedure checked against a
      real tmux pane, not only its fakes.
  - A phone is not offered a "don't ask again" option whose label is longer
    than 120 characters, because the push cuts there and a label is shown
    whole or not offered. The desktop panel shows more, so it offers more.
  - A pane too small to show the dialog whole is zoomed for the read and the
    key press and then restored, reusing the typing gate's zoom and its
    per-pane lock. The lock is held from the first capture to the restore, so
    a typed message and this sequence can never interleave.
  - Deny is the ordinary hook deny verdict, with the note if one was given.
    No screen is read for it.
  - The dialog reader and the key sequence are **one shared procedure** that
    the panel, the mirror and the phone pipeline all call. Fixtures are real
    captures. The numbered form with Yes preselected is captured. The
    unnumbered form with No first and preselected appeared on a live session
    for a permanent delete. It comes from a Claude Code flag, `defaultToNo`,
    whose own description (read in the 2.1.348 binary) says the ask must not
    be approvable by a single stray keystroke, that the prompt opens on its
    decline option and takes no digit, and that a host should not preselect
    approve. **So refusing that layout is final for this ticket, not a
    stopgap**: the procedure recognises it and presses nothing. The card
    still offers `No`, through the hook, and says that `Yes` has to be
    answered at the terminal. What sets the flag is not known.

- A gain: answering no longer needs a route that can press keys, so sessions
  that went out "Open on desk" because `CanPress` was false can be answered.

For a session with an open request, the screen is never read for prompts.
With no open request, every consumer runs exactly today's code.

**6. The typing check.** `TypingGate.JudgeAsync` takes two new facts from
`IAskRequests`: an open request, and `Answers(session)`.

- A request is open: refuse with `DialogWhy(title)`, before any screen read.
- `Answers` is true, none is open, and the screen read as neither prompt nor
  dialog: go to `JudgeBlind` at any pane size, not only a too-short one.
  A capture that fails outright (null, or it throws) is different: retry
  inside the existing window, then refuse and keep the text. A small pane
  still captures, and with no capture the dialog-mark check has nothing to
  read.
  `JudgeBlind` gets one new rule after its hook-waiting rule: a session that
  answers through the hook is allowed and never zoomed. The record, dialog-mark
  and latch rules above it still apply, and the blind-send receipt still
  confirms the message arrived. This rule refuses when there is no
  receipt to confirm with: no probe, or a probe whose receipt is null. A
  fresh session with no transcript file yet still has one (a missing file
  reads as length 0); the receipt is null only when there is no transcript
  path or the read fails. Each case has a test.
- `Answers` is false: today's code, unchanged.

**"A hook session with no open request" does not mean "no question is up".**
A teammate's question or approval fires no hook and is drawn in the lead's
pane. So for a hook session
the blind path runs `JudgeBlind`'s existing order first, unchanged: the
`waiting` record, then the dialog marks, then the latch. The hook rule only
replaces the zoom and the final refusal below them. Two things this needs:

- `UnreadableAsync` reads the dialog marks only for a too-short pane today.
  The marks must be read for every pane that goes to `JudgeBlind`.
- `PaneScreen.ShortDialogEvidence` gets a mark for the unnumbered `No` / `Yes`
  dialog. Read from the code, not tested: `❯ No` is not a numbered option, so
  the `option` mark misses it, and in a narrow pane the footer can wrap so
  `esc to cancel` sits on a row without the ` · ` the `hint` mark requires.
  The control that must stay clean is the existing one, the reply "Press
  enter to continue or esc to close." on an idle pane. Fixtures are real
  captures **(Ines)**. `PaneScreen.cs` belongs to slice C.

Measured: while a teammate's question or approval is open in the lead's
pane, Claude Code's own record for the lead (the per-pid file the gate reads
through `SessionPark`, confirmed by the lead) reads `waiting`, and goes back to
`busy` after Esc. So the first rule in `JudgeBlind`'s order catches it at any
pane size, and the blind allow is not withheld from a session that leads a
team. A background subagent's approval is withdrawn on read, its dialog
then appears and the record turns to `waiting` within about 2 s (measured),
so the same rule catches it. In the time before the dialog is drawn
neither an open request nor the record refuses typing, and that is
harmless: a message typed then goes into the normal prompt box. The risk
would be a dialog that is up while the record does not yet say `waiting`.
Measured by Ines, one trial with no PermissionRequest hook, the record
and then the pane sampled about every 100 ms: the record already said
`waiting` in the same sample that first showed the dialog, 2.24 s after
the prompt was sent, and the sample before had neither. So no gap at that
resolution. Not measured: under load, in a pane other than 110x45, or with
our hook installed and the request withdrawn on read.

There is a gap of one helper start (tens of ms in bash, up to about a second
in PowerShell) between a dialog appearing and its request file existing; the
existing retry window and the `waiting` record cover it.

The reader stays for what the hook never sees: the trust-folder and other
first-run screens, `/login`, `/exit` and other slash-command menus, overlays
such as `/mobile`, the teammate view, MCP elicitation dialogs (unmeasured
**(Ines)**), and everything Codex and Grok show.

**7. Sessions without the hook, and upgrades.** No hook means no request and no
`seen` marker, so those sessions run today's code untouched. That covers Codex,
Grok, a Claude Code too old for `PermissionRequest`, and a session that has not
loaded the new settings. Whether a running session picks up a newly installed
hook is unmeasured **(Ines)**; `seen` makes the design correct either way.

- New installs: the three snippets and both installers gain a
  `PermissionRequest` entry (`ask`, matcher `*`, `timeout` T), the `hello`
  entries, and copy the helper beside `OrbweaverHook.*`. `tools/Orbweaver.iss`
  and `build-macos-app.sh`'s Resources copy ship it. T is 86430 (24 hours plus 30 s), which Claude Code accepts (measured, one trial; a full-length wait is not
  measured).
- Windows and WSL upgrades: `Orbweaver.iss` runs `install-windows-hooks.ps1`
  after install when `wirehooks` is selected (read at its `ssPostInstall`
  step). That an update run keeps that task selected is Inno's default and is
  **assumed**; slice A confirms it on the Windows PC, and if it does not hold
  the app-side upgrade below covers Windows too.
- macOS upgrades: nothing re-runs the installer, so the app does, at startup,
  beside `HookFreshness`: if a settings file already invokes `OrbweaverHook`
  and has no `OrbweaverAsk` entry, run the bundled installer in a new
  `--upgrade` mode that only adds the missing entries to files already wired
  and copies the helper. This is a deliberate exception to `HookFreshness`'s
  "never touches settings.json"; the alternative is asking every DMG user to
  re-run "Install Hooks.command". Its limits:
  - only a settings file that already invokes the hook, under its current
    name or the old `ClaudeBuddyHook` one, never an unwired machine or
    profile. A machine with only the old hook copy is included (lead's
    ruling: those people would otherwise keep this bug without knowing). It
    gets the new entries and the helper and nothing else; the rest of its
    migration still waits for the installer;
  - only our own entries are added, and everything else in the file is kept;
  - a backup copy is written first, and the new file is written atomically;
  - a file that does not parse is left exactly as it is;
  - once per settings file, recorded in Orbweaver's own data directory by the
    file's path. A user who later removes the entry is not overruled at the
    next launch.
  - a settings file that is a symbolic link is followed and the real file is
    written, so the link survives. On macOS before 12.3 there is no
    `readlink -f`; there the link is skipped with a warning and that person
    is upgraded when they next run the installer;
  - the backup is taken first and compared with the checksum taken at the
    start, and the real file is compared again right before the rename, so
    the backup is exactly what the new file was built from;
  - the file is read again just before the rename, and the upgrade is
    abandoned if it changed meanwhile;
  - nothing is done when `ORBWEAVER_SETTINGS_DIR` is set, so a test instance
    never edits a real settings file.

  **There is no app-side upgrade on Windows** (lead's ruling, reversing an
  earlier one). The app's updater runs Setup silently, and Setup's
  wire-hooks task re-runs the installer on every update when it was chosen
  at install, which is how Windows hooks are already refreshed. So nothing
  new edits a settings file there. Someone who wired Windows or WSL by hand
  and did not choose that task re-runs the installer once; the README says
  so. The app still refreshes an installed copy of the helper script. The
  existing Mac installer replaces a linked `settings.json` with a plain
  file; that is older behaviour, out of this ticket, filed separately.
- An unknown hook event in settings on an older Claude Code is **assumed**
  harmless and not measured.

**8. What screen-reading code goes.** Nothing is deleted in this ticket: every
reader still serves a session with no hook. Record it as three lists.

- Becomes fallback-only now: `AskFormTranscript` (footer, form and transcript
  pairing), `FormAnswer`'s typed read-back, the tick-and-commit presses in
  `PromptPipeline`, `TypingGate.JudgeZoomedAsync` and `BlindCall.Zoom`.
- Deletable once hook-fed sessions are the only supported Claude Code (a
  later ticket, with a floor version named): that same list.
- Stays: `ChatTranscript.ParseDialog` for Codex and Grok, `FirstRunDialogs`,
  `LoginScreen` and `LoginAnswer`, `OverlayScreen`, the teammate-view check.

## 3. Slices

Three engineers on one branch. **A file belongs to one slice.** Anyone who
needs a change in another slice's file asks its owner; nobody edits across.
B commits `AskRequestTypes.cs` (section 1's interface, plus an `AskRequests.Shared`
accessor that is null until startup sets it) before anything else, and C
builds against a fake of it.

**A. Helper and install (wren-asare).**

- New: `OrbweaverAsk.sh`, `OrbweaverAsk.ps1`,
  `tests/IntegrationTests/AskHelperShTests.cs`,
  `tests/IntegrationTests/AskHelperPs1Tests.cs`.
- Edits: `claude-hooks-snippet-macos.json`, `claude-hooks-snippet-windows.json`,
  `claude-hooks-snippet-wsl.json`, `tools/install-macos-hooks.sh` (entries,
  copy, `--upgrade`), `tools/install-windows-hooks.ps1`, `tools/Orbweaver.iss`,
  `tools/build-macos-app.sh`, `tools/build-macos-dmg.sh` if its text names the
  hooks, `HookFreshness.cs` (refresh the helper, start the macOS upgrade),
  `README.md` install section, and the existing
  `tests/IntegrationTests/HookInstaller*Tests.cs`, `HookFreshnessTests.cs`,
  `tests/UnitTests/HookFreshnessDecideTests.cs`,
  `HookInstallerWiredTextTests.cs`.
- Not edited: `OrbweaverHook.sh`, `OrbweaverHook.ps1`, anything for Codex or Grok.
- Helper tests, each as a real subprocess: no `.app` prints nothing and writes
  nothing; a matching verdict prints line 2 only; `withdrawn`, a wrong id, a
  symlinked or foreign-owned verdict print nothing; a stale `.app` ends it; the
  request file is gone after every exit; exit code 0 and empty stderr always.

**B. Store, model and phones (juno-abernathy).**

- New: `AskRequestTypes.cs`, `InMemoryAskRequests.cs` (the test fake), `AskRequests.cs` (the directory, `.app`, adoption,
  withdrawal, acknowledgement), `AskPrompt.cs` (pure: payload to `AskForm` /
  `ChatPrompt` / `StepHash`, the step function, the verdict JSON),
  `tests/UnitTests/AskPromptTests.cs`, `tests/UnitTests/AskPipelineTests.cs`,
  `tests/IntegrationTests/AskRequestsTests.cs`, fixtures under
  `tests/UnitTests/Fixtures/ask-hook/`.
- Edits: `PromptPipeline.cs`, `AnswerGate.cs`, `RelayClient.cs` (hands the
  store to the pipeline and scans on `Changed`), `Program.cs` (creates the
  store), and the existing `PromptPipelineTests.cs`, `AnswerGateTests.cs`.
- For an always-ask tool, B marks the request as one (the recognition rule
  in decision 5, in one function) and calls slice C's shared procedure; B
  never writes an allow verdict for it.
- An approval's "No, and tell Claude what to do differently" option is built
  with `FreeText: true`, so the desktop panel and a peer panel draw the box
  that carries the reason.
- The unnumbered `No` / `Yes` dialog in the fallback reader (`ChatTranscript`'s
  dialog parser, which B owns for this), with real captures as fixtures.
  Likely needed: the hooks docs say, for `PreToolUse`, that a hook cannot
  skip the approval of a tool marked `anthropic/requiresUserInteraction` with
  `allow`, and `PermissionRequest` is expected to behave the same until
  measured **(Ines)**. Start now on what does not depend on the result:
  reading the dialog and matching it to the tool. The verified press and which
  outcome it serves wait for her. B and C share one set of captures, so the
  reader and the typing mark agree on what the dialog looks like.
- Fixtures: the spike's seven payloads with home paths scrubbed, plus Ines's
  as they arrive. Pane captures from a real session are never committed
  unscrubbed.
- A test per approval option, for every suggestion type in the fixtures:
  **what the verdict grants is exactly what the option's label says.** One
  option forwards one suggestion; a label never names less than is granted.
- A multi-question form ends on the review step and writes nothing before
  Submit. Cancel is a deny with `interrupt: true`, which is what the
  terminal's Cancel does (measured); its message is not passed on, and a deny
  with only a message lets Claude carry on. A plain `No` on an approval
  from the main session is also a deny with `interrupt: true`: measured on
  2.1.348, the terminal's plain No stops the turn, which a deny without
  interrupt does not. `No` with a reason carries the reason and does not
  interrupt. A subagent's plain `No` stays a deny without interrupt, since
  what interrupt stops there has not been measured; as built those
  requests are withdrawn on read anyway.

**C. Panel, peers and typing (celeste-ngata).**

- New: `AskPromptView.cs` (a request as the prompt a panel draws), and
  `AskKeyAnswer.cs`, the shared procedure for an always-ask tool: read the
  dialog in either form, confirm, move the highlight, confirm, Enter, with
  capture, key and zoom as seams. The zoom is lifted out of
  `TypingGate.JudgeZoomedAsync` so both can call it. The panel, the mirror
  and the phone pipeline all go through this one procedure.
- Edits: `FormAnswer.cs` (the store-backed answer beside the screen one),
  `LocalCliChatSession.cs`, `SessionManager.cs` (passes the store to
  the session; the orb's `waiting` colour if section 4 needs it),
  `RemoteMirrorServer.cs` (`PROMPT`/`ANSWER`; `DialogSessionAsync` must not
  refuse `no-pane` while a request is open), `PeerMirrorHost.cs` (seams),
  `MirrorProtocol.cs` (a `WirePrompt` from a form with a given `fp`),
  `TypingGate.cs`, `PaneScreen.cs` (the new dialog mark) and the gate's callers `RelayInput.cs`, `RunControlsHost.cs`,
  `MirrorSlashHost.cs`, `ShadowSwitch.cs`, `PaneProbe.cs`.
- Tests: new `tests/UiTests/AskRequestPanelTests.cs` and
  `tests/UnitTests/AskTypingGateTests.cs`, a fake `IAskRequests` in each
  project, edits to `TypingGateTests.cs`, `BlindTypingGateTests.cs`,
  `ShortPaneTypingGateTests.cs`, and a mirror case in
  `tests/IntegrationTests/MirrorRoundTripTests.cs`. A `tests/UiScreenshots`
  capture of an approval with its tool input and "don't ask again" option,
  since that is a new visible surface.

Real-machine proof (QA): a question in a 24x23 pane and in a 12-column pane
answered from the panel, a peer and the phone with no capture and no key in the
logs, paired with the control that the same session with the hook removed
still shows the bare "AskUserQuestion".

## 4. Waiting on Ines

| Measurement | What it changes |
| --- | --- |
| MCP approvals for an ordinary tool | Which tools B presents; any that fail are named in the PR. Edit behaves like Write (measured). |
| Teammate and subagent questions | Whether the transcript match in decision 2 works for them. |
| A full-length wait and the timeout kill | Whether exit-on-deadline is ever reached. The 86430 s value itself is accepted. |
| In-process teammate mode | Whether the table in decision 2 holds there. |
| The always-ask MCP approval, and the keys that choose `Yes` | Which of the three outcomes in decision 5 applies, and so whether B builds the reader rule. |
| The parent of the `.ps1` helper under WSL | Whether the parent-gone exit can be turned on there. |
| Whether running sessions load a new hook | Only what the release notes say; `seen` already handles both. |
| Whether `Notification(permission_prompt)` still fires while the hook waits | If not, the orb's `waiting` colour must come from an open request instead of the status file (B). |
| Windows and WSL | Slice A's `.ps1`, and PowerShell's start-up delay. |

Measured on the mini, Ines's second run (a real Claude session in a
12-column pane, the real store in a test copy of the app): a question, a
two-question form, and Allow, No and No with a note each reached Claude as
answered. The store was killed and restarted and picked the same open
request up again. With the hook entries taken out, both of the old screen
readers found nothing in that same pane. Not part of that run: the panel
and the phone as a person sees them.

Measured after that, each once:
- The real chat panel and the peer path each answered a real Claude session
  in a 12-column pane: a question, a Bash Yes and a Bash No (Celeste).
- At 12 columns the old screen reader does not always fail. Ines's question
  gave it nothing; Celeste's shorter one gave a garbled card that could
  still be answered. So "the old path finds nothing there" is true of one
  question, not of the pane width.
- The installed app on the mini upgraded four real settings files at
  startup. Each differs from its backup by exactly the three entries. This
  is the only check of the real path list and the real `--upgrade` call;
  no automated test covers them.
- On the mini a real request reached a paired phone and was approved from
  it. Claude ran the command 2.8 s after the answer.

Measured on Windows (2.1.346, `claude -p`, the real `.ps1` and a stand-in for
the app, one trial each): the hook fires and the helper writes the request
with the payload inside; an allow ran the command; a deny stopped it and its
message reached Claude; the helper's parent is Git Bash, which lives as long
as the hook, so the parent check is safe there; when `claude.exe` was killed
the helper was gone within a second.

Not verified, for the PR: on Windows, the interactive dialog, Esc, plans and
always-ask tools; WSL altogether, since the Windows PC has no WSL setup with
Claude in it.
