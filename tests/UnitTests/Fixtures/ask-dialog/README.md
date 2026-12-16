Real captures of Claude Code 2.1.348's always-ask MCP approval dialog (the numbered form, Yes preselected),
taken by QA for CB-560 with the `echo` MCP server's `shout` tool and `text: "sz"` / `"abc"` as input.
`dialog-80x23-yes-preselected-mark-raw.txt` is 80x23, `dialog-55x11.txt` is 55x11 (the header has scrolled
off) and `dialog-24x23.txt` is 24 columns (the tool title is cut: `echo — Shout To… (MCP)`).
Not captured: the unnumbered No-first layout, so it has no fixture here and the procedure refuses it.

`narrow12/` (CB-560): a 12x23 pane on Claude Code 2.1.348 while a background subagent's Bash dialog (`touch gap-test.txt`) is
open. `waiting-subagent-bash.txt` is the dialog (the one distinct frame of 49: the cursor row has scrolled off, and only
` ↑ 55 more …` and `  · esc to…` mark it), `idle.txt` the prompt before the turn and `busy-NN.txt` the distinct frames while the
subagent ran, the controls. Checked for paths and names before adding: the only specific text is the command itself.
