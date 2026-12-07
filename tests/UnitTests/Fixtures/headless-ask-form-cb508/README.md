CB-508 round 2: captures from `mini` of the four-question form (Backend, NSFW, GIF, Voice) in three
scenarios. Each scenario is a folder holding the unedited output of the recipe in the PR body:

- a-answer-55s/       form answered at ~55 s on the locked desk (`tmux -L orbweaver`)
- b-busy-desk/        the same form with 15-20 idle `claude` sessions tracked first
- c-default-socket/   the session in the user's default-socket `tmux`, not `-L orbweaver`

Each holds `pane.txt` (capture-pane -p of the waiting form), `status.json` (the session's status file while
it waited), `lock.txt` (screen-lock state) and `relay.log` (the mirror-log lines for the window).
Only scrubs of the home path, scratch folder and host name may differ from the raw output.
