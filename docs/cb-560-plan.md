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
| `seen/<session_id>` | helper `hello` | Empty. This session has the hook loaded. |

`<id>` is 32 lowercase hex characters from the OS random source, made by the
helper per invocation. Every file is written to `.<name>.tmp` in the same
directory and renamed into place, so a reader never sees half a file.

### Request (helper to app)

One JSON object on one line. `payload` is Claude Code's stdin, byte for byte:
the helper concatenates and never parses it.

```json
{"v":1,"id":"5f1c0a9e7b3d4c2e8a6f0d1b2c3e4f5a","pid":41197,"at":1797372478,"deadline":1797376048,"payload":{"session_id":"4a9c4185-5f5d-4718-bdac-fdefe3f177cc","transcript_path":"/Users/me/.claude/projects/proj/4a9c4185-5f5d-4718-bdac-fdefe3f177cc.jsonl","cwd":"/Users/me/proj","prompt_id":"5f0bb8db-d995-4cbd-ab97-85a59e635525","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"A warm, bold red that stands out clearly against most backgrounds."},{"label":"Blue","description":"A cool, calm blue that reads as steady and dependable."}],"multiSelect":false}]}}}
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
  labels joined with `, ` (**assumed**, confirm against the spike's `answer.py`
  call) **(Ines)**.
- Approval, allow: `{"behavior":"allow"}` (measured for Bash).
- Approval, deny: `{"behavior":"deny","message":"<note>"}` (measured). With no
  note the message is the fixed text `Declined from Orbweaver.`
- `ExitPlanMode`: `allow` with `updatedInput` = `tool_input` (what the spike's
  script sent; the ticket lists it as not measured) **(Ines)**.

### What the helper does

`OrbweaverAsk.sh ask <seconds>` (the `PermissionRequest` hook):

1. Resolve `<status dir>/ask`. Create it mode 700. If it or its parent is a
   symlink, is not owned by this user, or cannot be set to 700: exit 0.
2. Read `.app`. If it is missing or its `pid` is not alive: exit 0. This is the
   "Orbweaver is not running" case and the terminal form carries on as today.
3. Write `<id>.req.json` (umask 077), then poll every 250 ms for `<id>.ans`.
4. A verdict counts only if it is a regular file, not a symlink, owned by this
   user, and line 1 holds this `id`. `answer`: print line 2. `withdrawn`: print
   nothing. Anything else: print nothing.
5. Every 10 s, re-read `.app`. Exit when its pid is gone, or its content has
   not changed for 30 s (a crashed app whose pid was reused).
6. Exit at `deadline` (`at` + `<seconds>`, which the installer sets 30 s under
   the hook's `timeout`).
7. On every exit, signals included: delete `<id>.req.json` and `<id>.ans`.
   **The request file disappearing is the helper's acknowledgement.**

Always exit 0, never write stderr, and print at most that one line. No verdict,
a bad verdict or any error means "print nothing", which Claude Code treats as
no decision (measured: the terminal form stays and works).

`OrbweaverAsk.sh hello` (on `SessionStart` and `UserPromptSubmit`): read
`session_id` from stdin, and if it matches `^[A-Za-z0-9_-]+$`, touch
`seen/<session_id>`. Print nothing, exit 0. It does not check `.app`.

### What the app does (`AskRequests`)

- Starts by setting `ask/` to mode 700 (refusing the channel if it cannot, so
  it writes no `.app` and every helper exits at step 2), then writes `.app`.
- Adopts every `*.req.json` whose name matches `^[0-9a-f]{32}\.req\.json$`,
  whose `id` equals its name, whose helper `pid` is alive and which is under
  1 MiB. That is also the restart case: a new app instance picks up questions
  still waiting, from their first step.
- Per session, the **oldest** open request is the one shown. Later ones queue.
- Withdraws a request (writes `kind: withdrawn`) when any of these holds:
  the transcript shows a result for the matching tool call; the session's
  status file is gone or says `idle`; the session's process is dead.
- Drops a request when its file is gone or its helper pid is dead.
- Never writes a verdict nobody asked for. There is no default answer.

### The interface slices B and C share

```csharp
internal interface IAskRequests
{
    AskRequest? OpenFor(string sessionId);   // the oldest open request, at its current step
    bool Answers(string sessionId);          // seen/<session_id> exists
    event Action<string>? Changed;           // session id: a request opened, moved a step, or closed
    Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer);
}

// Kind is "question" or "permission". Form is non-null for a question and has the
// same shape AskFormTranscript.ReadForm gives today, option keys "1".."n".
internal sealed record AskRequest(string Id, string SessionId, string Tool, string Kind,
    AskForm? Form, ChatPrompt Prompt, IReadOnlyList<string> Preview, string StepHash, string? Plan);

// Exactly one of: Key (an option), Keys (a multi-select's whole selection),
// Commit, Text (typed into FreeTextKey), or Key + Note (deny with a reason).
internal sealed record AskAnswer(string? Key = null, IReadOnlyList<string>? Keys = null,
    bool Commit = false, string? Text = null, string? Note = null);

internal enum AskOutcome { Took, Advanced, Changed, NoEffect, Refused }
```

`Took`: verdict written and the helper acknowledged within 2 s. `Advanced`: a
multi-question form moved to its next question, nothing written yet. `Changed`:
`stepHash` is not the current step, or the request is gone. `NoEffect`: verdict
written, no acknowledgement. `Refused`: not an option of this step.

`StepHash` is base64url SHA-256 over `ask`, the request id, the step index and
the step's title, options and ticks. It goes out as the relay's `screen_hash`
and the mirror's `fp`. The desktop near side only stores and echoes `fp`
(read in `RemoteControlChatSession.Prompts.cs`). That the phones only echo
`screen_hash` is **assumed** from the frame's design and was not read in the
mobile code: slice B checks it before relying on it.
