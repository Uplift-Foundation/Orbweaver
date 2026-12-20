CB-508: a real capture of a four-question AskUserQuestion form (Backend, NSFW,
GIF, Voice, the shape /profile-gen asks) waiting in a Claude Code session on
the locked Mac mini (`mini`), started the way the phone starts one, on the
desk's own `tmux -L orbweaver` server. Captured by QA on mini at f9593f4b (QAF-802, results pr520b-install, pr520b-cap1..3, pr520b-release; the pane, status file, lock state and desk log are pr520b-cap2's stdout.txt); scrubbed of two strings only: the scratch folder /private/var/folders/.../T/tmp.KOpkd0ZhM0 -> /private/tmp/SCRATCH (also its dash form in the transcript path -> -private-tmp-SCRATCH) and the mini user's home folder -> /Users/USER.

- pane.txt     `tmux -L orbweaver capture-pane -p` of the waiting form
- status.json  the session's status file, as the hook wrote it (waiting)
- lock.txt     the lock state, read before the capture
- relay.log    the desk's relay lines for that capture (`relay prompt`, push, push-ack; no `no-prompt`)

Only scrubs (home path, host name, user name) may differ from the raw output.
