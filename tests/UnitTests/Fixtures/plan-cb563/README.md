CB-563 capture, made by QAF-1449 on `mini` at c94f931a0: the real CLI in tmux, the installed OrbweaverAsk.sh hook, model turns from a throwaway
127.0.0.1 stub, no account. Four `ExitPlanMode` approvals left pending: A24/A80 started in plan mode, B24/B80 started in default mode then
EnterPlanMode; 24 and 80 are the pane widths. `capture-stdout.txt` is the whole result file; the other files are its sections, split
mechanically and not edited: `pane-*.txt`, `payload-*.json` (the PermissionRequest hook stdin), `rows-*.txt` (the transcript's
`permission-mode` rows, as the capture printed them: the JSON members of each row, without the braces). Nothing was scrubbed: the only
paths are a temp folder, no home path, host or user name. The request files were not captured.
B's transcript printed two separate `-- B24` (and `-- B80`) blocks, `auto,plan` then `plan`; each is its own file, `rows-B24.txt` and
`rows-B24-second.txt` (likewise B80), one verbatim section each. The tests join them.
