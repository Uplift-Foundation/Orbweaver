CB-508 capture, for QA on `mini` (screen locked, installed app NOT reinstalled).

1. Read the lock state and save it: `lock.txt`
   (`ioreg -n Root -d1 -a | grep -A1 CGSSessionScreenIsLocked`, `pmset -g | grep -i display`).
2. Start the session the way the phone starts one (relay-probe stand-in if that is
   how a launch is made), inside the desk's own server: `tmux -L orbweaver new-session -d -s cb508 -x 140 -y 50 'claude'`.
3. Prompt it to ask a four-question AskUserQuestion form, Backend, NSFW, GIF, Voice
   (the /profile-gen shape), and leave the form pending. Never answer it.
4. Wait ~20 s, then `tmux -L orbweaver capture-pane -p -t cb508 > pane.txt`, copy the
   session's status file (`<session-id>.txt` in the status dir) to `status.json`.
5. Read the desk log for that session: `grep -E "relay prompt|no-prompt" <log>` > `relay.log`
   (a `relay prompt` line is the pass; a `no-prompt <session> <reason>` line names the exit).
6. Kill the tmux session and say so. Release the machines.
