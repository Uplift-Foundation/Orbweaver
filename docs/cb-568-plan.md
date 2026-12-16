# CB-568: a teammate's approval without reading the lead's screen

Plan for showing and answering an agent-team teammate's approval from the
request it writes to the lead's mailbox. Code was read from `develop` at
`258e29da1`. The mailbox and hook behaviour is the ticket's (Claude Code
2.1.348, macOS, tmux teammates); the architect re-measured nothing and ran no
session. **ASSUMED** marks a statement nobody has measured; each one has an
owner in the last section.

The mailbox message format is not documented by Claude Code. Everything read
from it is treated as untrusted, and Orbweaver only ever reads under `teams/`:
it never writes, locks or deletes there, and never writes a
`permission_response`.

## 1. How a teammate's request enters the store

A second source behind IAskRequests, not new entries in AskRequests. AskRequests is a file protocol (Entry.File, Written, .ans, ack, twins); a teammate's request has none of that and every rule there would need an "unless teammate" arm.

- `TeammateAskRequests.cs` (idris): `internal sealed class TeammateAskRequests : IAskRequests`. In memory only. Fed by the watcher with parsed mailbox messages, closed by rule 2. Seams record like AskSeams (clock, pid alive, tail lines, team facts, log) so every rule runs with no thread and no file.
- `AskRequestSources.cs` (idris): `internal sealed class AskRequestSources : IAskRequests` over an ordered list of sources. `AskRequests.Shared` becomes this in StartShared. OpenFor = first of merged AllOpenFor; AllOpenFor = union, ordered as in rule 3; Withdraw and AnswerAsync go to the source that owns the id; Refresh, JustLetGo, Answers = any/all sources; Changed is forwarded. Nothing that consumes IAskRequests changes its type.
- Ids: `"tm-" + request_id`, with request_id accepted only as `^[A-Za-z0-9_-]{1,80}$`. It can never collide with the helper's 32 hex. SessionId is the LEAD's session id, taken from that team's config.json `leadSessionId` (shape-checked with AskRequestFile.SessionShape), never from the message.
- New on AskRequest (init-only, like TerminalOnly):
  - `string? Teammate` : the sender's name, through AgentTeam.SanitizeName. It is the message's `from`, and the request is dropped unless `from` == the JSON's `agent_id`.
  - `bool KeyOnly` : Yes AND No are the dialog's own keys. There is no verdict to write for either. A KeyOnly request also has `TerminalOnly = true` and `ToolInput` set, so today's Allow branches already route it to the key procedure.
  - `string? ToolUseId` : for the ending rule, never shown.
- Shape of the request: Kind permission; Tool = tool_name; options exactly `1` Yes and `2` No (no "don't ask again", no "No, and tell": a note has nowhere to go); Prompt.Title = `Allow <Tool> for <teammate>?`; Preview = AskPrompts.PreviewOf(tool, input) with a first line `From teammate <name>`. StepHash as BuildPermission does it. ASSUMED: OptionKinds.Classify reads labels, not the title. Idris, confirm before relying on it.
- TeammateAskRequests.AnswerAsync always returns Refused. Callers must route first: in FormAnswer and PromptPipeline.AnswerAskAsync, `request.KeyOnly` and the option's kind is Approve or Deny -> `AskKeyAnswer.AnswerAndWithdrawAsync(status, request, kind, store, seams)` (tamsin adds it; AllowAndWithdrawAsync becomes the Approve case). A note on a KeyOnly request is refused (ErrBadKey / existing refusal code).
- `tool_name == "AskUserQuestion"` (and ExitPlanMode): parsed, not opened. The store marks the lead JustLetGo instead (rule 5). That is the hook CB-562 picks up.
- Opening a card needs, always: the lead's process alive, and no tool_result for the request's ToolUseId already in the teammate's transcript when that transcript is known. A request that did not arrive as a live event (found by the watcher's read at switch-on or after dropped events), or whose time is missing or more than 10 s old when first seen, also needs the lead's Claude record to say `waiting`; until it does the request is kept aside unopened, looked at again on the 2 s pass for up to 30 s, then forgotten. A live request does not wait for `waiting`, because the record lags the dialog. Reason: a lead that died with a request in its mailbox leaves it there for the next launch.
- The watcher's events only enqueue under the store's lock. Config reads, transcript tails and Changed happen on the store's own pass, never on the watcher's thread, and Changed is raised outside the lock.
- A switch like AskSeams.AlwaysAskTools: `TeammateRequests` on AskSeams-equivalent, so the whole source can be turned off in one place.

## 2. Every way a request ends

Ends it (each one alone is enough):
a. A `permission_response` with the same request_id AND tool_use_id seen in `inboxes/<teammate>.json`. success or error both end it. We never check the lead's signature and never read its list of tools.
b. A tool_result whose tool_use_id is this request's in the teammate's own transcript. Match by id, not by AskOverRule's input match. A denied call also writes a result: ASSUMED, QA to confirm from log/transcripts.
c. An `idle_notification` from the same teammate with a timestamp newer than the request: its turn is over, so the call is. ASSUMED (seen once after a deny).
d. The lead's process is gone (config `leadProcess.pid` dead, or AskSessionFacts says ProcessDead/StatusGone for the lead), or the teammate's session process is gone. Two looks in a row, 2 s apart, like _goneStrikes.
e. The team folder or its config.json is gone. Two looks in a row.
f. Our own key press was seen to take (AwaitGone) -> Withdraw(id).

Must NOT end it:
- the lead's inbox emptied, missing, unreadable, or rewritten with `read: true`. That happens within a second every time.
- the teammate's inbox emptied.
- any read or parse failure, a watcher error or overflow (those only trigger a rescan).
- the lead's status going idle or generating, or the lead's Claude record no longer saying `waiting` (SessionPark: only a positive `waiting` is evidence).
- a teammate the app has no session for yet (no transcript path): unknown, never over.
- time. No deadline: an approval can wait for hours.
- a newer request from the same teammate. One message can carry two calls (two WebFetch, say) and both may need approval, so two requests from one teammate stay open side by side. QA measures that case.
- an app restart is the one honest loss: memory is gone, the fallback (rule 4) takes over.
Bound: at most 32 open per team; beyond that a new one is not opened and the lead is marked JustLetGo.

## 3. Two requests open on one lead

- NotOnlyRequest goes for KeyOnly requests. What ties a key to a request is the dialog's content, not a count. The new check, before the first key and again before the last: of the lead's open KeyOnly/TerminalOnly requests (AllOpenFor after Refresh), EXACTLY ONE matches the dialog on screen, and it is this one. Zero -> "not on screen yet" refusal. Two or more -> refuse (the same command from two teammates with no legible name).
- A match needs all of: the dialog's tool is the request's tool; the drawn command/field values spell the request's input exactly (RowsSpell, whole, case kept); and where a `from the <x> agent` name is legible it must equal Teammate. A legible different name is OtherAgent. No legible name (24 columns, measured to wrap) means zoom first and read again. Only if the name is still not legible after the zoom does the input match alone decide, and then only when it is unique among open requests. A cut value is never a match: zoom, read again, refuse if still cut.
- The lead's own hook-held request does not count against a teammate's key: while our helper holds it, Claude draws no dialog for it. It keeps its verdict path untouched. Refuse the key when JustLetGo(lead) is true or the lead has an open non-KeyOnly TerminalOnly request (always-ask MCP): then a second dialog of unknown order may be in the pane.
- `1 of 2` is not parsed for identity. It may be read only to report.
- Card order (OpenFor, AllOpenFor): one merged list, oldest first. Teammate requests by the message's `timestamp`, then arrival sequence; helper requests by At, as today. Seen oldest first in two trials; still not relied on for identity. If the card in front is not the dialog in front, the key is refused with "Another teammate's approval is in front of this one at the terminal", nothing is pressed, and the card stays.
- No: one digit, the number of the row whose label is exactly `No`, read off the screen and pressed after the second read. Not Down then Enter: measured, the next dialog is up within 0.05 s with Yes highlighted, so a late Enter could approve it, while a late digit can at worst refuse something. For WebFetch only, the row labelled exactly `No, and tell Claude what to do differently` counts as No (its digit was seen to deny). Any step unsure -> no key, and say so.
- Before any key, Yes or No, the store confirms the request's tool_use_id is still unanswered in the teammate's transcript. Not confirmed (no transcript, unreadable, already answered) means no key. The screen alone cannot tell a wrapped row from a real line break.
- With the name legible and the id confirmed, a tab in the input may match a run of spaces on screen and trailing spaces may be missing. Nothing else is loosened.
- One teammate CAN have two requests open: measured, two WebFetch calls from one teammate were both in the mailbox 0.38 s apart and the lead showed `1 of 2` then `2 of 2`, both from that teammate (writes came one at a time; read-only Bash is not measured). So the name plus "this id is unanswered" never proves which dialog is on screen. "Exactly one open request matches" counts every open request for the lead, the same teammate's others included, and if two open requests differ only in whitespace (so both fit under the allowance above) the key is refused.
- An Edit with `replace_all` gets a card with no Yes or No (the dialog does not show every place it changes).
- After our key, if the verdict that arrives is for a different request id, the person and the log are told exactly that, not "did not take".
- A dialog taller than the zoomed pane (a 90-line new file): see rule 3T.

### 3T. A dialog taller than the zoomed pane

The top is cut, heading and teammate's name included. A wrong Yes is what this rule exists to prevent, so it is tried in this order and stops at the first that holds:

T1. Grow the window for the read (tamsin's proposal, accepted). Measured, one run, Claude Code 2.1.348 full-screen renderer, a 90-line new file: the pane's history is empty (alternate screen), so reading history cannot work; but after the zoom, `resize-window -y` to a taller size makes Claude Code draw the whole dialog, heading included, and one capture holds it. Then it is an ordinary rule 3 match with nothing loosened: name, whole content, options, id. It covers Edit and Bash as well as Write, and wrapped lines need no special case. Conditions:
  - only when the zoomed dialog is still cut and shows `↑ N more lines`; grow by N plus a margin, never past 500 rows. A dialog that would need more falls to T2.
  - no key is sent to the dialog to see more of it (PageUp and Ctrl+Home work, and are not used).
  - before growing, record the window's size, its `window-size` option (set or unset) and `#{window_layout}`. The whole read, key and restore run under the pane's hold.
  - the second read must show the heading and no `↑` row. If it does not, restore and fall to T2.
  - restore in a `finally`: the option, the size and the layout, then read them back. A restore that cannot be confirmed equal is logged as a warning with what differs, and the answer already given stands.
  - a timed restore is also left inside tmux itself before growing, so the window recovers if the app dies in between, and is cancelled or harmless after a normal restore.
  - where the window cannot grow (an iTerm2 `tmux -CC` client, no tmux, a resize that is refused), fall to T2.
  Cost, accepted: a person looking at that window sees it jump for about a second and its other panes may redraw.
  Not measured yet: a window with no client attached, a window with several panes (that the layout comes back the same), a file of several hundred lines, a tall file with long lines, the other renderer.
T2. If T1 cannot be had (the window cannot grow, or the dialog is past the cap), T2 is required, not optional: today's build answers a teammate's 90-line new file at 44 columns (measured: rows 79 to 90 shown under `↑ 82 more lines`, no heading, Yes and No both worked from the phone), and the new build must keep that. Match on the visible end. ALL of:
  - the rows above the question row are content rows and nothing else; the `↑ N more lines` row that Claude Code draws itself sits below the options (measured at 44 and 24 columns) and is the only extra row allowed there;
  - N plus the content rows shown must be at least the request's content line count plus 3 and at most that plus 6. Measured on a 90-line file: 82 + 12 = 94 at 44 columns and 89 + 6 = 95 at 24, so the hidden rows are the content plus a heading of 4 or 5 drawn rows that wraps with the width. A count outside that range refuses: it is the one thing on a cut dialog that speaks for the part nobody can see. The range is from two captures of one file whose lines do not wrap; so when any content line is wider than the pane the count check is skipped and every other condition still applies (the lead's ruling: most real files wrap, and refusing them would be a step back from today's build). Wrapped rows are still compared by the content they spell, never skipped. If tamsin's measurement makes the count reliable for wrapped lines, it comes back for them;
  - every option row is whole after the zoom. Measured at 24 columns on today's build: option 2's cut label read as a second plain Yes. A cut label is never classified, and nothing is pressed;
  - those rows spell the END of the request's content exactly and contiguously, finishing at its last character, with at least 8 content rows, line numbers agreeing where the dialog draws them;
  - the question row names the request's file (`Do you want to create <name>?`), whole;
  - the options and footer are whole, as in any match;
  - the tool_use_id is confirmed unanswered (above);
  - this is the ONLY open request for the lead, from any source, of any kind; JustLetGo(lead) is false; and the lead's own transcript does not end in an unanswered tool call of its own. A second open request, even a different tool, refuses: with no heading nothing says whose dialog this is.
  - Write (a new file) only. Edit and Bash stay refused when cut: an edit's meaning is in the lines above, and a command's start is where the harm is.
T3. Otherwise no key, and the card says the dialog is too tall to check and must be answered at the terminal.

Not ruled out by T2, accepted by the lead and to be said in the PR: a dialog the store has never heard of (a subagent's, let go more than 5 s ago) for a file of the same name whose last 8 rows are identical. T1 has no such gap.

## 4. The fallback, exactly

It ships WITHOUT touching OrbweaverHook or the installers. Reason: the lead's `waiting` comes from Claude Code's own session record (SessionPark.RecordStatus), not from our hook, and without the notice's text persisted nothing can name the right teammate anyway.

F1. A fallback entry exists for lead L while ALL hold: L is the leadSessionId of a live team (rule 6); L's Claude record says `waiting`; no request is open for L in any source; JustLetGo(L) is false; at least one tmux member (config member `backendType` not `in-process`) has, as the last tool_use of its transcript tail, a call with no tool_result; that has held for two looks 2 s apart; and the screen check F5 says the reader has nothing to offer.
F2. The entry is a request with `Teammate = null`, `KeyOnly = true`, NO options, title `A teammate is waiting for approval at the terminal`, preview naming the candidates when there are three or fewer (`May be: tina, omar`). No command. No Yes, no No. Id `tm-wait-<lead session id>`.
F3. The command is shown from the fallback NEVER in this ticket. Measured: an approved `sleep 45` leaves the same unanswered tool_use as a pending approval, and the lead can be `waiting` on its own overlay, so "exactly one candidate" can still be the wrong command. The acceptance line is "never shows the wrong command".
F4. It ends when any F1 condition stops holding, or a real mailbox request opens for L (which replaces it).
F5. The fallback never hides a prompt the screen reader can show. Three surfaces stop reading the screen while the store has a request open for the session (PromptPipeline.ReconcileAsk, LocalCliChatSession.ShowAsk, RemoteMirrorServer.OpenAsk), so a buttonless entry would take the place of a full card with Yes and No. The check therefore sits in one place, inside TeammateAskRequests' own fallback pass (the 2 s pass of rule 6), before the entry is created and on every pass while it exists: a seam `ScreenOffers(lead status)` captures the lead's pane and returns true when the reader finds a dialog it can offer (PaneScreen.Read gives Dialog and ChatTranscript.ParseDialog gives at least one option). True: no entry, and an existing one is removed with Changed raised, so the surfaces read the screen again on their next scan. False, or the pane cannot be captured: the reader has nothing to offer and the entry may exist. The pass is skipped while a key procedure holds the pane (TypingGate.IsAnswering). So the entry goes within one 2 s pass of the reader being able to show the dialog, not in the same instant. ASSUMED: that predicate is the one the three surfaces use to decide a dialog is offerable. Idris, confirm and use theirs if it differs. No surface is changed.
ASSUMED: a prompt with no options is an existing shape on the panel and the phone (ChatPanel.axaml.cs ~3796, AnswerGate.cs ~68 "Open on desk"). Idris, confirm with one UiTests case and one pipeline case before building on it. If the phone cannot carry it, tell me: the fallback then stays desktop-only and the PR says so.

Rejected for this ticket, to file as a follow-up Feature: registering `Notification` / `worker_permission_prompt` in install-macos-hooks.sh and install-windows-hooks.ps1 and having OrbweaverHook persist `message`. It would let the fallback name one teammate and tool, but it changes the hook (the exit-0-prints-nothing contract Codex depends on), both installers, the Inno path and the migration tests, and it only ever names the FIRST of two askers (measured). Not worth it inside a bug.

## 5. Typing safety

Today's `waiting` record does not cover it alone:
- it lags the dialog (CB-560 measured about 0.4 s for a subagent's dialog; for a teammate's it is NOT measured);
- GuardedTypeAsync has routes with neither recordStatus nor capturePane wired, where only the store refuses.
So: an open teammate request refuses typing into the LEAD through the existing `OpenRequest(ask, sessionId)` check, at any pane size, for free, because SessionId is the lead's. The fallback entry refuses the same way. A parsed-but-not-opened request (a question, a plan, over the cap, from != agent_id) marks JustLetGo(lead) for LetGoWindow, after which the record carries it. TypingGate itself needs no new rule; it needs tests: one per case above, plus that a teammate's request does NOT refuse typing into the teammate's own session or another lead.
Also: IsAnswering(status) already holds the pane during the key procedure. Keep the Hold seam required for No as for Yes.

## 6. Which folders to watch

- Roots: `<dir>/teams` for every dir in LocalPersona.UserConfigDirs() (what RelayService.UserConfigDirs returns). Add to them the root derived from each live Claude session's transcript path (as AgentTeamFiles.ConfigPath does), which covers a config dir the list does not know. The set is handed to the watcher on every scan; a root that appears later is picked up and one that is gone is let go.
- One FileSystemWatcher per root that exists, IncludeSubdirectories, filter `*.json`, through the DeferredWatcher pattern already in the repo. No watcher per team: 23 and 12 stale team folders sit on this machine today and they must cost nothing.
- On an event for `teams/<team>/inboxes/<name>.json`: read that one file at once (FileShare.ReadWrite|Delete, bounded at 1 MiB, no retry loop: an empty or half file is just "nothing"), parse, hand to the store. `team-lead.json` carries requests; any other name carries responses for that teammate. Events for other paths are ignored.
- A team's config.json is read only when a request arrives for it, and cached by (length, mtime). A team that appears later needs nothing: the recursive watch already sees it. A team that ends is rule 2e.
- Safety net, cheap: every 2 s, for teams that have an open request or a live lead only, re-read the two relevant inbox files and run the ending rules. Never a sweep of all team folders. On watcher Error: recreate it and do one pass over teams whose leadProcess.pid is alive.
- Team name and member name go into paths, so both are shape-checked (AgentTeam.Sanitize; `^[A-Za-z0-9_-]+$` for the inbox name) and a link anywhere under teams/ is not followed. Open read-only. Never create, write, lock or delete under teams/.
- Windows: same code, ReadDirectoryChangesW buffer set to 64 KiB. WSL config dirs (`\\wsl.localhost\...`) get no watch in this ticket (FileSystemWatcher is not reliable there): say so in the PR as not covered.

### 6M. Measured: what reads a message in time

On one Mac mini (macOS 27.2), 2026-12-15. Another process wrote 200 messages a run the way Claude Code does, a temp file renamed over the mailbox, then emptied it after the hold. All readers ran side by side on the same messages. "Load" is ten busy loops and one process rewriting small files, a load average of 22 to 32. The slowest read is counted from the rename.

| Run | FileSystemWatcher on `teams/`, recursive | kqueue on the folder | Poll every 20 ms |
| --- | --- | --- | --- |
| idle, held 70 ms | 200 of 200, slowest 12.4 ms | 200 of 200, slowest 0.6 ms | 200 of 200 |
| idle, held 20 ms | 200 of 200, slowest 12.5 ms | 200 of 200, slowest 3.5 ms | 199 of 200 |
| load, held 70 ms | 200 of 200, slowest 12.2 ms | 200 of 200, slowest 5.8 ms | 200 of 200 |
| load, held 20 ms | 200 of 200, slowest 30.8 ms | 200 of 200, slowest 3.8 ms | 200 of 200 |

Claude Code 2.1.348 held four real requests for 0.07 to 0.71 s. FileSystemWatcher was chosen: it missed none, and it is one watch per account with nothing to do for a team made later.

Limits. Switching a FileSystemWatcher on took 0.4 to 2.6 s (kqueue 6 to 75 ms), and a request written and emptied in that time is missed. Windows was not measured. Neither was a stalled disk, or a real build as the load. The messages came from a test writer, not from Claude Code.

### 6B. Where the code differs from the rulings above

- No name filter on the watcher. It was measured without one, and macOS reports the temp file's name as well as the mailbox's for one write.
- The list of folders is made again every 10 s from the accounts and the status files, not on every scan, so it also works where no scan runs.
- The two-second look reads the mailboxes of teams with a request open, not of every team with a live lead. The ending rules have nothing to do for the others, and a look every 2 s would seldom see a message that is there for less than one.
- A config that is there and cannot be read ends nothing. Only one that is gone does (2e).
- A watcher that breaks within 10 s of being started is tried again when the list is next made, not at once.
- The fallback is a third source of its own (`TeammateWaitCards`), last in the list, and asks at every look whether another source has something for the session. So a real request takes its place at once and not on the next pass.
- F1's unanswered call is any call of the teammate's latest message that made one, not only the last: the first of two can be the one that waits.
- F2's names are those of the moment the card is made. A card that changed with the teammates' calls would be a new push each time.
- F5 asks `PromptFingerprint.Of` with the lead's transcript, not `PaneScreen.Read` with `ParseDialog`. Over 596 pairs of a captured screen and a transcript in `tests/`, `ParseDialog` missed the question forms of small and narrow panes, which the phone and the peer link both offer. `PromptFingerprint.Of` found everything the others found.
- A prompt with no options is confirmed as an existing shape: read in the phone app's source (its `develop` at e8cbb3a draws "Open on desk" and no buttons), and pinned here by a panel test and a pipeline test. It has not been looked at on a phone.

## Not proven by me
Windows, WSL and iTerm2 panes; the order of Claude's dialog queue beyond one trial; that a denied call writes a tool_result; the lag of `waiting` for a teammate's dialog; how often the watcher catches a request Claude Code itself wrote (6M used a test writer).

## Rejected

| Option | Why not |
| --- | --- |
| Teammate entries inside `AskRequests` | That store is a file protocol with a helper: a verdict file, an acknowledgement, twins, a deadline. A teammate's request has none of them, so every rule would grow an "unless teammate" arm in the one class where a wrong arm answers for a person. |
| Writing the `permission_response` ourselves | The lead signs it, and Claude Code refuses an unverified verdict. The ticket rules it out. |
| Keeping `NotOnlyRequest` | Two teammates asking at once is ordinary, and the dialog says `1 of 2`. A count cannot say which one is on screen; the dialog's own rows can. |
| Reading `1 of 2` to pick the request | The order of the queue is known from one trial. Content matching needs no order. |
| Polling the mailbox | It was there for 0.07 to 0.71 s. A 250 ms scan misses some; a file watch is told. |
| A watcher per team | Stale team folders pile up (dozens on the machine this was planned on). One recursive watch per account costs the same with one team or fifty. |
| Showing the command from the fallback when one teammate fits | An approved long command leaves the same unanswered `tool_use` as a pending approval, and the lead can be `waiting` on its own overlay, so one candidate can still be the wrong command. |
| Registering `Notification` / `worker_permission_prompt` now | It changes `OrbweaverHook`, both installers and the migration tests, for a notice that names only the first of two askers. A follow-up Feature, not part of a bug. |
| Ending a request when the lead's record stops saying `waiting` | Only a positive `waiting` is evidence (see `SessionPark.RecordStatus`). |
| Ending an older request when the same teammate sends a newer one | One message can carry two calls that both need approval. Out until QA shows it cannot happen. |
| Letting the surfaces prefer the screen over a fallback entry | Three surfaces would each need the rule. One check inside the store's fallback pass keeps the entry out instead, and no surface changes. |
| A deadline on a teammate's request | An approval can wait for hours, and nothing is harmed by a card that outlives it until one of the ending rules fires. |
