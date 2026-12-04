CB-508: a real capture of a four-question AskUserQuestion form (Backend, NSFW,
GIF, Voice, the shape /profile-gen asks) waiting in a Claude Code session on
the locked Mac mini (`mini`), started the way the phone starts one, on the
desk's own `tmux -L orbweaver` server. Captured by QA on mini at 4df96b37 (QAF-794, results pr520-cap1..8); scrubbed of two strings only: /private/tmp/hq.vpjmWR -> /private/tmp/SCRATCH (also -private-tmp-hq-vpjmWR -> -private-tmp-SCRATCH) and /Users/warrenthompson -> /Users/USER.

- pane.txt     `tmux -L orbweaver capture-pane -p` of the waiting form
- status.json  the session's status file, as the hook wrote it (waiting)
- lock.txt     the lock state, read before the capture
- relay.log    the desk's `relay prompt` and `no-prompt` lines for that session

Only scrubs (home path, host name, user name) may differ from the raw output.
