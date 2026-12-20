# CB-525: Windows launches with the default account never open a console

Plan by Felicity Marchetti (CB-525-architect), 2026-11-29, against `origin/develop` at d65f6b0f3. Bug against CB-476. Branch: `bugfix/windows-remote-launch-trust`.

## What happened

Warren started a Claude Code session on the Windows PC from Orbweaver mobile. No session started. One launch (18:07:19 UTC) reported the folder-trust refusal after 1.27 s. After a reboot, six more launches (18:36:20 to 18:39:32 UTC) came back `launch_failed` 2 to 8 ms after the request. `mirror-log.txt` records only `relay err <ref> launch_failed`, with no reason.

## Root cause

**CB-413 (37e3b0033, 2026-11-22) made every Windows launch under the default account throw before any process starts, and the throw is swallowed.**

1. `LaunchRunner.Start` on Windows builds `NewChatCommand.ConsoleStartInfo(...)` when `profileDir` is null. That covers the designated (default) account, or no account at all, because `RelayAccounts.TryResolve` returns null for the CLI's own default folder. That builder sets `UseShellExecute = true`. A named, non-default account goes through `ConsoleStartInfoForAccount`, which sets `UseShellExecute = false` (CB-474).
2. `TerminalLauncher.StartConsole` calls `Process.Start(AgentEnvironment.Scrubbed(start))`. `Scrubbed` reads `psi.Environment` to remove the agent-identity variables, and reading it creates the environment block.
3. .NET refuses a shell-execute start once that block exists: `InvalidOperationException: The Process object must have the UseShellExecute property set to false in order to use environment variables.`
4. `StartConsole` has `catch { return null; }`. `LaunchRunner.Start` turns that null into `(launch_failed, "Couldn't open a console for Claude Code.")`. `RelayRemote.Err` sends that Why to the phone but logs only the code.

### Evidence

| Claim | Status | How |
| --- | --- | --- |
| A shell-execute `ProcessStartInfo` whose `Environment` was touched throws the exception above | **measured** | On the Windows PC, pwsh 7.6.10 on .NET 10.0.15 (the app's runtime): `cmd.exe /c exit` with `UseShellExecute=true` started (control). The same object with `.Environment.Count` read first threw `InvalidOperationException` with the message above. |
| `claude` on the box is a real `.exe`, so the "script shim" refusal can't fire | **measured** | `where.exe claude` gives `C:\Users\warre\.local\bin\claude.exe` (403 MB). |
| The null-`StartInfo` refusal can't fire for Claude Code | **read** | `ConsoleStartInfo` never returns null. `ConsoleStartInfoForAccount` can, but only for an unsafe config dir, model or parent id. Claude carries no prompt in argv (`PromptAsArgument` is Codex/Grok only). |
| The failures took 2 to 8 ms, which fits a throw before `CreateProcess`, not a console that opened | **measured** (lead, mirror-log) | No `claude.exe` started after 10:35:15 local. |
| The 18:07 launch used a named, non-default account, which is why it got as far as the trust read; the 18:36+ launches used the default account | **assumed** | Fits the code exactly. The relay log records neither the account nor the Why, so I can't confirm it. That gap is part of this bug. |
| Warren saw "stuck at folder-trust" because the phone kept showing the 18:07 reply, not because the later launches reached trust | **assumed** | Every later launch failed before a console existed, so none could have reached the trust read. |
| The trust relay (CB-476 `TrustPolicy.Report` for the phone, `Ask` for a desk) works once a console opens | **not yet measured on this build** | The 18:07 refusal text matches CB-476's Report wording, which is indirect evidence that the console read works. The fix's real-machine proof must observe it directly (see below). |

### The same defect on the other two CB-435 paths (by code reading, not yet observed in the app)

- **Local New Chat on Windows, default account.** `NewChatLauncher` (lines 71 and 222) calls `TerminalLauncher.StartWindowsProcess(...)` with `NewChatCommand.WindowsProcessStartInfo`. With no `configDir`, that leaves `GeneralWindowsStartInfo`'s `UseShellExecute = true`. `StartWindowsProcess` calls `Scrubbed` on the wt.exe attempt, which throws, falls back to cmd.exe, which throws the same way, and returns false. New Chat on Windows with the default account should be broken on develop since CB-413.
- **AgentTeamViewer's Windows attach is not affected.** It builds from `GeneralWindowsStartInfo` (`AgentTeamViewer.cs:752`) but calls `Process.Start` directly (lines 723 and 731), without `Scrubbed`. It does inherit the builder's `UseShellExecute` change below, so it must be checked once on the box: an attach window still opens.
- **Remote desk → Windows (peer link).** `PeerLaunchServer` runs the same `LaunchRunner` with `TrustPolicy.Ask`, so a MacBook → Windows launch under the default account fails identically and logs only `peer-launch <machine> launch_failed`.

Those are the only two builders where shell execute meets `Scrubbed`. Every other `UseShellExecute = true` in the app (`FileLinkLauncher`, `CloudSessionLink`, `SettingsWindow`, `OpenClawMedia`, the update notices) opens a URL or document and never goes through `Scrubbed`. **Why CI missed it:** CB-413's tests (`AgentEnvironmentTests`, `ScrubbedLaunchEnvTests`) exercise tmux on the Mac and never call `Process.Start` on a Windows start info. `NamedAccountConsoleTests` builds its own `UseShellExecute=false` cmd from the account builder, so it never met the default builder either.

**Environmental or code? Code.** The install is a post-1.0.14 develop build, but any build containing 37e3b0033 behaves this way. A reinstall won't fix it.

## The fix

### 1. Never shell-execute a scrubbed Windows launch

- `NewChatCommand.ConsoleStartInfo`: `UseShellExecute = false`. This is the same shape as `ConsoleStartInfoForAccount`. A WinExe with no console of its own gives a console child (conhost) a fresh console on `CreateProcess`, so the window still appears. CB-474's named-account launches already run exactly this way on the Windows PC.
- `NewChatCommand.GeneralWindowsStartInfo`: `UseShellExecute = false` for both wt.exe and cmd.exe. `WindowsProcessStartInfo` already flips it to false for a named account, so wt.exe without shell execute is the existing named-account path. **Assumed, to be measured:** wt.exe, an app-execution alias under `WindowsApps`, starts through `CreateProcess` from the installed app in session 2. If it doesn't, the cmd.exe fallback in `StartWindowsProcess` still opens a window, and the plan accepts that.
- Remove the now-redundant `start.UseShellExecute = false` line in `WindowsProcessStartInfo` (it is a no-op now), and update the comments on both builders. They currently explain shell execute as "inherited from the general builder".
- **Defence in `AgentEnvironment.Scrubbed`:** if `psi.UseShellExecute` is true, throw `InvalidOperationException("CB-525: a scrubbed start must not shell-execute")` *before* touching `Environment`. A future builder that gets this wrong then fails with a message that names the cause instead of .NET's generic one. Considered and rejected: silently flipping it to false inside `Scrubbed`. That changes launch semantics at a distance and hides the mistake from whoever made it.

### Where the console lands with `UseShellExecute=false`

- `Process.Start` with `UseShellExecute=false` and `CreateNoWindow=false` calls `CreateProcess` with no `CREATE_NO_WINDOW`/`DETACHED_PROCESS`. The parent, Orbweaver.exe, is a GUI-subsystem (WinExe) process with no console attached, so Windows gives the console child a new console instead of sharing one. The child inherits the parent's session and window station/desktop, so the window opens on **Warren's interactive desktop in the session the app runs in: session 2 today (pid 36560)**. We launch `conhost.exe` by name, as CB-316 already does, so Windows 11's "default terminal = Windows Terminal" handoff doesn't apply and the window is a plain conhost. The pid `StartWindows` returns is still conhost's own, so `WindowsConsolePane.For(host)` and the CB-476 console read are unchanged.
- **Status:** the mechanism is read from the docs and from the existing named-account path (`ConsoleStartInfoForAccount`, which already starts conhost with `UseShellExecute=false`; CB-474's comment records it as measured on the Windows PC). That it holds for the default-account path in this build is **assumed until QA sees it**.
- **How QA confirms it on the box:** (a) `tasklist /v /fi "imagename eq conhost.exe"` (or `Get-Process conhost | select Id,SessionId,MainWindowTitle`) shows a new conhost in **session 2** with a non-empty window title within a second of the launch; (b) a screenshot of session 2's desktop, taken from a task in that session (`schtasks /IT`, the same route the remote-install recipe uses), shows the window; (c) the trust read works through `WindowsConsolePane`, proven by the relay or peer outcome carrying CB-476's trust Why (`... is asking whether to trust that folder ...`) in the newly logged `why="..."`. That line can only exist if the pane was read.

### 2. Stop swallowing the reason

- `TerminalLauncher.StartConsole(ProcessStartInfo start, Action<string>? note = null)`: catch `Exception e` and call `note?.Invoke($"{e.GetType().Name}: {e.Message}")` before returning null. The `LaunchSeams.StartWindows` seam passes the runner's logger through. Simplest shape: `DefaultLaunchSeams(Action<string>? log)`, or have `LaunchRunner.Start` log through its own `_seams.Log` from a `(int? Pid, string? Error)` result. The engineer picks one; both must be covered.
- `TerminalLauncher.StartWindowsProcess(..., Action<string>? note = null)`: same for both the wt and the cmd attempts. `NewChatLauncher` passes `Diagnostics.Log` (or whatever the local New Chat failure path uses today), so a local failure leaves a line in `diagnostics.log`.

### 3. Log the code and the Why on every launch outcome

- **Relay** (`RelayRemote.Err`, `RelayRemote.Ok`, and `RunErr` for refusals): log `err <ref> <code> why="<why>"` when a Why exists. Use the same `RelayLink.Safe` treatment for the ref. The Why is app-authored text (CLI display name, a dialog title read off the console). Collapse it to one line, cap it at about 200 characters, and quote it. Also log the launch's non-sensitive fields once, on the `relay launch from` line: `cli=`, `account=default|named`, `resume=yes|no`. **Never log the cwd, first message or account folder path.** "default vs named" is the fact this bug needed, and the category is enough.
- **Peer** (`PeerLaunchServer`, lines 101, 130, 149, 203 and 217): `peer-launch <machine> <code> why="<why>"` on every outcome that has one, plus the same `cli= account= resume=` triple on the request line.
- **LaunchRunner** itself logs the start exception (from step 2) under whichever log it was given, so relay and peer both get it for free.

## Paths to test (CB-435)

| Path | Default account | Named account | Untrusted folder |
| --- | --- | --- | --- |
| Local New Chat on Windows | must open a window (broken today) | regression check | trust prompt is the user's own, in the window |
| Remote desk MacBook → Windows (peer, `TrustPolicy.Ask`) | must start (broken today) | regression check | desk is asked, answer Yes, session starts |
| Phone → Windows (relay, `TrustPolicy.Report`) | must start (broken today) | regression check | phone gets the trust Why, answered on the desk, session starts |
| Mac paths (tmux) | unchanged, but run the existing suites | | |

## Tests covering 100% of the changed lines

**Unit (`tests/UnitTests`)**
- `NewChatCommandTests`: flip the existing `Assert.True(start.UseShellExecute)` (lines 150 and 259) to `Assert.False` for `ConsoleStartInfo` and `GeneralWindowsStartInfo` (wt and cmd), and keep the named-account cases asserting false.
- New, `AgentEnvironmentTests`: `Scrubbed` on a `UseShellExecute=true` info throws the CB-525 message and has not created `Environment`. Control: a false one is scrubbed as before.
- New invariant test: every Windows launch builder (`ConsoleStartInfo`, `ConsoleStartInfoForAccount`, `GeneralWindowsStartInfo` wt/cmd, `WindowsProcessStartInfo` with and without a config dir, and `AgentTeamViewer.WindowsAttachStartInfo` wt/cmd) has `UseShellExecute == false` and goes through `AgentEnvironment.Scrubbed` without throwing. The attach doesn't call `Scrubbed` today, but it shares the builder, and walking it means a later scrub there can't regress. This is the test that would have caught CB-413. **The invariant, stated once: every `ProcessStartInfo` that reaches `Scrubbed` has `UseShellExecute=false`.** The builder fixes are how develop meets it, this test pins it, and the guard in `Scrubbed` (throw, chosen over log, because a logged-and-continued scrub would still hit .NET's throw one line later) enforces it at run time.
- `LaunchRunnerTests`: a `StartForTests` fake whose `StartWindows` returns null with an error asserts that the outcome is `launch_failed` with the console Why, and that the log line carries the exception text. One case for the default account and one for a named account.
- `RelayRemote` launch tests (`RelayV4RuleTests` or wherever `LaunchAsync` is driven): the log line for `err` carries `why="..."`; one-line collapse and cap; no cwd or first message in any logged line (negative assertion with a distinctive cwd and message); the request line carries `account=default` and then `account=named`.
- `PeerLaunchServerTests` / `PeerLaunchServerTrustTests`: the same Why, triple and redaction assertions on the `peer-launch` lines for launched, launch_failed, trust_needed and the trust answers.

**Integration (`tests/IntegrationTests`, Windows-only cases that return early elsewhere, like `NamedAccountConsoleTests`)**
- `DefaultAccountConsoleTests`: take `ConsoleStartInfo(...)`, pass it through `AgentEnvironment.Scrubbed`, and run it for real the way `NamedAccountConsoleTests.RunWithoutConhost` does (cmd `/c`, no conhost window on a runner). Assert that it starts and exits 0. **Negative control:** the same info with `UseShellExecute=true`, scrubbed with the guard bypassed (touch `Environment` directly), throws .NET's `InvalidOperationException`, which proves the test can see the bug.
- `StartConsole` with a `note` callback, given an info whose `WorkingDirectory` does not exist: returns null, and `note` received a `Win32Exception: ...` line. That covers the catch arm with a real OS refusal.

**UI (`tests/UiTests`)**
- The New Chat window's Windows failure path, if `NewChatLauncher`'s false result surfaces as a visible message: drive it with a start seam that fails and assert the text the user sees. If New Chat has no seam above `StartWindowsProcess` today, add one (the CB-413 pattern of `StartForTests` fits). No new screenshot is needed unless the visible text changes.

Lines that can't be covered must be named in the PR body: the real `Process.Start` of conhost/wt in `StartConsole`/`StartWindowsProcess` is `[ExcludeFromCodeCoverage]` today and stays so. The integration cases cover the start info it is handed.

## Real-machine proof (needs a coordinated install on the Windows PC; ask the lead first, because CB-521 shares the box)

Before trusting what the box runs, string-check `Orbweaver.dll` for the CB-525 guard message, because the CB-521 team installs there too. Use a fresh, never-trusted folder under `C:\Users\warre\` for each row.

| # | From | Account | Expect |
| --- | --- | --- | --- |
| 1 | Phone stand-in (`tools/relay-probe --answer-phone` / CB-339 stand-in) | default | conhost in session 2; `launch_failed` with the trust Why logged; answer Yes on the desk; relaunch gives `launched` + session id + orb |
| 2 | Phone stand-in | named (e.g. `.claude-board`) | same, and the session runs under that account's folder |
| 3 | MacBook peer (New Chat machine row → Windows) | default | `trust_needed` on the MacBook; answer Yes there; `launched`; session + orb; `peer-launch ... launched` in the Windows mirror log |
| 4 | MacBook peer | named | same |
| 5 | Local New Chat on Windows | default | window opens; the trust question is answered in it; session appears |
| 6 | Local New Chat on Windows | named | same (regression check) |
| 7 | Team viewer attach on Windows | n/a | window opens (shares the builder) |

Every row must also show the new log lines: `account=default|named` on the request and `code why="..."` on each outcome, with no cwd or message text in the logs. Nothing goes to Warren's real iPhone.
