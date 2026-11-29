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
