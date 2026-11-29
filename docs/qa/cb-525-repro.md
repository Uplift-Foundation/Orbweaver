# CB-525 repro: default-account launch on Windows fails before it starts anything

Written by CB-525-qa (Ines Harrow), 2026-11-29. Before the fix; nothing here was installed on the Windows PC.

## Before evidence, observed in the wild

`C:\Users\warre\AppData\Roaming\Orbweaver\mirror-log.txt` on the Windows PC (lines 11968-12137), a phone (`ph_a74b4ce3b5aae26b`) launching through the installed app:

```
18:36:20.807 relay launch from ph_a74b4ce3b5aae26b ref=d23afd11-...
18:36:20.815 relay err d23afd11-... launch_failed        (8 ms)
18:36:24.783 ... 24.785 launch_failed (2 ms)   18:36:26.511 ... 26.513 (2 ms)
18:36:29.932 ... 29.934 launch_failed (2 ms)   18:39:32.943 ... 32.946 (3 ms)
```

Five attempts, all refused in 2 to 8 ms. A launch that got as far as a process start and a folder-trust read would take longer. The log does not say which account those launches named: that is inferred, not read.

## Seam repro on the real box, observed

Windows PC (`ssh windows`, 192.168.1.24), .NET 10.0.204, worktree of develop d65f6b0f3, outside the installed app (no app restart, no install). Probe: `tools/cb525-seam-probe` (throwaway, not for the PR). It calls the shipped `NewChatCommand.ConsoleStartInfo` / `ConsoleStartInfoForAccount` and `TerminalLauncher.StartConsole`, running `cmd.exe /c exit` in a conhost so nothing is left open.

```
cd C:\Users\warre\Source\cb525-qa
dotnet build tools\cb525-seam-probe\Cb525SeamProbe.csproj
tools\cb525-seam-probe\bin\Debug\net10.0\win-x64\RelayProbe.exe C:\Users\Public\cb525-scratch
```

```
19:13:55.078 --- default account: UseShellExecute=True
19:13:55.168 StartConsole -> null ("Couldn't open a console") in 38 ms
19:13:55.169 un-swallowed: InvalidOperationException: The Process object must have the UseShellExecute property set to false in order to use environment variables.
19:13:55.170 --- named account: UseShellExecute=False
19:13:55.177 StartConsole -> pid 17084 in 7 ms          (control: starts)
```

Cause confirmed: `AgentEnvironment.Scrubbed` touches `psi.Environment`, which .NET refuses on a shell-execute start; `StartConsole`'s bare `catch` turns it into null. The named-account control gets past it. After the run no `cmd` or `claude.exe` from the probe remained (pids 17084 and 9116 gone).

## Not yet reproduced

The end-to-end phone and peer launch (default vs named) is not reproduced before the fix. The Windows app's relay test-hook pairing is in use by CB-521 QA and the app must not be restarted. The `launch` command on `relay-probe --answer-phone` is the harness for the after run.

## After-run plan (prepared off the box, 2026-11-29; nothing here has been run yet)

Folders: fresh, outside the home tree, never trusted: `C:\cb525\trust-1` … `trust-7` (create with `mkdir`). Named accounts configured on the desk (`claudeCodeProfileDirs`, read-only): `.claude-board`, `.claude-loginid`, `.claude-sundaysky`. Row account = `.claude-board` (CB-474 already ran it, so it is the control).

Phone stand-in (rows 1, 2), on the MacBook, from the worktree. Write commands with `printf '%s\n'`, never `echo`:

```
dotnet run --project tools/relay-probe -- --answer-phone --qr @<qr file> < <fifo>
printf '%s\n' 'launch C:\cb525\trust-1' > fifo                          # row 1: default account
printf '%s\n' 'launch C:\cb525\trust-2 account=.claude-board' > fifo    # row 2: named
# trust Why arrives as launch_failed; answer on the desk, then repeat the same launch for `launched`
```

Rows 3, 4 (MacBook peer): `tools/peer-probe` has no launch command, so the choice is (a) drive the installed MacBook app's New Chat machine row by hand, or (b) a throwaway probe over `PeerLaunchClient.LaunchAsync` / `TrustAsync` (needs `--evict`, which drops the MacBook app off the link for the run). Not decided.

Rows 5, 6 (local New Chat) and 7 (team-viewer attach) are GUI on the Windows desk in session 2. They need an in-session driver (schtasks /IT task or UI automation); no harness exists yet.

How each outcome is read on the box:
- `mirror-log.txt`: the request line has `account=default|named`; the outcome line has `<code> why="…"`. Relay lines start `relay launch from`/`relay err`/`relay ok`; peer lines start `peer-launch`.
- `Get-Process conhost | select Id,SessionId,MainWindowTitle`: a new conhost in SessionId 2 with a non-empty title within a second of the launch. A claude.exe in session 2, an orb, `launched` in the log for the sessions that start.
- Redaction: grep the whole log delta for the row's folder (`cb525\trust-N`) and for any `msg=` text; both must be absent.
- Close every console and claude.exe started (by pid, not by name), then remove the folders.

Paired list at 20:30Z (names only): `iPhone` (Warren's, never touched), two `Probe iPhone` entries paired 2026-11-29 20:07 and 20:09 (ours, to be removed with the app stopped). 3 of 8 slots used.

## After the fix, observed on the Windows PC (2026-11-29, 22:18Z to 22:28Z, PR head 9ed2bc3fa)

Build: `git archive 9ed2bc3fa`, `tools/build-windows-installer.ps1` on the box, installed silently. `Orbweaver.exe` SHA-256 `791FBC0E7A7AA4F4226D2C7114C0FFA490D65010CF18CEF31026C10B3707D987`; the string "CB-525: a scrubbed start must not shell-execute" is present in it (UTF-16). Relaunched into session 2 with `ORBWEAVER_RELAY_TEST_HOOKS=1` for the run, then relaunched without it (pid 23848, session 2). Folders `C:\cb525\trust-N`, outside the home tree. Named account: `.claude-board`. Phone rows used the stand-in (`relay-probe --answer-phone`, `launch` command). Peer rows used the throwaway `tools/cb525-peer-launch` run on the mini (not committed), over the shipped `PeerLaunchClient`; the mini's Orbweaver was stopped for those two runs and restarted after (pid 17722, reconnected).

| Row | Path | Account | Outcome | Log lines (Windows `mirror-log.txt`) | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | phone stand-in | default | `launched`, session `61578f95…`, 7.3 s. claude pid 4884 in session 2; orb status file written. **No trust question was offered** for this account (see below). | `relay launch … cli=claude account=default resume=no`, `relay ok … launched` | OBSERVED |
| 2 | phone stand-in | named | `launch_failed` after 1.0 to 1.2 s with the trust Why (three folders). Pane stayed open. Answered on the desk (Down, Enter); a session started and a relaunch returned `launched` (2.6 s). | `relay launch … account=named resume=no`, `relay err … launch_failed why="Claude Code is asking whether to trust that folder. Answer it on the desk."`, `relay ok … launched` | OBSERVED |
| 3 | mini → Windows peer | default | `launched`, session `89d79fb3…`, 4.3 s. An earlier run's result was `link_lost` at the probe because the mini's running app evicted the probe; the Windows log still shows `launched` for it (claude 28660 started). | `peer-launch … request cli=claude account=default resume=no`, `peer-launch … launched` | OBSERVED |
| 4 | mini → Windows peer | named | `trust_needed` after 1.15 s; answered Yes through `TrustAsync`; `launched`, session `b44be4d8…`, 3.3 s later. A run that exited without answering logged `trust_dropped`. | `request … account=named`, `trust_needed pane=con:…`, `trust_dropped pane=con:…`, `launched` | OBSERVED |
| 5 | local New Chat | default | The New chat window opened after a Ctrl+Alt+N key event and a posted WM_HOTKEY (which of the two opened it is not known); Start was invoked through UI Automation: claude pid 35096 started 2.2 s later in session 2, prompt on screen. **The folder was `C:\cb525\trust-1`, not the `trust-9` I typed:** the combobox text took the value but its selection did not, so this row ran in the pre-filled folder. | no relay or peer lines (local) | OBSERVED, folder differs from the plan |
| 6 | local New Chat | named | not driven | | NOT VERIFIED: this path worked before the fix (CB-474, `UseShellExecute=false`); covered by the invariant unit test and the Windows integration test |
| 7 | team-viewer attach | n/a | not driven | | NOT VERIFIED: attach never calls `Scrubbed`; same cover as row 6 |

### Console placement

Rows 1, 3 and 4: claude.exe → cmd.exe → conhost.exe, all in SessionId 2, cmd created 60 to 130 ms before claude. For row 1 a window of class `ConsoleWindowClass`, title "✳ Claude Code", was visible, owned by that cmd, in session 2. A screenshot from a session-2 task came out blank (1321 bytes; the session is disconnected), so there is no picture. **Row 5 is different: claude → cmd.exe → WindowsTerminal.exe**, so `wt.exe` started under `CreateProcess` and did not fall back to cmd. That is read from the process tree; the new start note logs nothing on success, so there is no log line for it.

### Trust

The default account never showed a trust or imports question in rows 1, 3 and 5, even though `hasTrustDialogAccepted` is `false` for those folders in `~/.claude.json`. Its console showed `auto mode on` and the prompt directly. I did not find out why (assumed: permission mode or settings on the default account skip the dialog). So the planned "trust Why then Yes, then relaunch" was observed only with the named account. The named account's dialog defaults to "No, exit": a bare Enter closes the session, so the desk answer is Down then Enter. Panes left open by a refusal stay open as cmd.exe windows after claude exits; I closed them.

### Redaction

The 575 log lines from the run contain no folder path and no `msg=` text on any `relay` or `peer-launch` line. Two other lines carry the folder's last segment as a session name: `hello-unresolved:trust-5-0f name=trust-5-0f` and `…trust-6-f3…`. Those come from the mirror's hello path, not the CB-525 lines; whether they predate this branch is not checked.

### Findings for the engineer

1. Every `peer-launch` line is prefixed twice: `peer-launch peer-launch Warrens-Mac-mini …`. The new text repeats the logger's own prefix.
2. The peer `bad_frame` refusal logs no request line and no why. It came from my probe sending an empty account (the wire wants `default`), so it is a harness mistake, but the log gave no hint of the cause.
3. The peer `request` line has no `why=` field on `trust_needed`/`launched` lines; only `pane=` where there is one. The relay outcome lines do carry `why=`. Say if that difference is intended.

### Not verified

macOS and the peer path from the MacBook itself (the mini was the sender); rows 6 and 7; the trust Why for the default account; a visible screenshot; the Codex and Grok CLIs; `launch_failed` with the new exception text (no path failed this run, so the new start note was never exercised on the box).

### Cleanup

Every claude.exe, cmd and conhost I started was closed; `C:\cb525` removed. The two "Probe iPhone" entries and the run's stand-in are gone from `relay-identity.json` (Warren's iPhone is the only phone left; backup beside it as `relay-identity.json.bak-cb525qa`). `claude.json` still lists the `C:/cb525/trust-N` projects. The build tree `C:\Users\warre\Source\orbweaver-cb525-9ed2bc3` is left in place.
