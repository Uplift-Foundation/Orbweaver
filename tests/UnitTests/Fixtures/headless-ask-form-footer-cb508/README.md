CB-508 round 2: the pane and status file of the four-question AskUserQuestion form (Backend, NSFW, GIF, Voice)
waiting in Claude Code 2.1.339 on the locked Mac mini, on the desk's `tmux -L orbweaver` server, 50 s after it was
drawn. Captured by QA (QAF-986, result folder pr531-a1-run; pane, lock state and status file are its stdout.txt).
Scrubbed of one string only: the mini user's home folder -> /Users/USER, in status.json's transcript_path.
The pane (50 rows, the form's footer last) is `tmux capture-pane -p` unedited, rows trimmed of nothing.

- pane.txt     the waiting form
- status.json  the session's status file (waiting)
- lock.txt     the lock state (CGSSessionScreenIsLocked true)

The footer of this form is "↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to cancel".
