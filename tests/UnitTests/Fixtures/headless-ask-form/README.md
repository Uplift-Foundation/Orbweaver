CB-508: a real capture of a four-question AskUserQuestion form (Backend, NSFW,
GIF, Voice, the shape /profile-gen asks) waiting in a Claude Code session on
the locked Mac mini (`mini`), started the way the phone starts one, on the
desk's own `tmux -L orbweaver` server. NOT YET CAPTURED: QA makes it from the
draft PR (see the PR body), and it is committed here unedited.

- pane.txt     `tmux -L orbweaver capture-pane -p` of the waiting form
- status.json  the session's status file, as the hook wrote it (waiting)
- lock.txt     the lock state, read before the capture
- relay.log    the desk's `relay prompt` and `no-prompt` lines for that session

Only scrubs (home path, host name, user name) may differ from the raw output.
