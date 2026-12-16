Real captures (`tmux capture-pane -p`) of Claude Code 2.1.348 on macOS, taken for CB-568: the approval a lead's pane shows
for a teammate that runs in its own tmux pane. Lead and teammates were haiku sessions in `/private/tmp/cb568/dlg/proj`.

The name is the request, then the pane's size. `zoomNNxNN` was zoomed from a smaller pane. `requests.json` holds each
request as the lead's mailbox carried it (teammate, tool, input), so a screen is always paired with the payload it was drawn for.
One is not: `read-a`'s message was missed by the recorder, so its input was written down from the screen.

- `bash-*`, `queue-*`, `longname*`: Bash, short, wrapped, many lines, queued with another request ("1 of 2"), and from a
  teammate with a 22-character name. `bash-odd` has accents, CJK and an emoji; `bash-tab` a tab, drawn as eight spaces.
- `spaces-*`: one command full of double and triple spaces, at fifteen widths. The wrap rule was derived from these.
- `write-*`, `edit-*`: Create file, Overwrite file and Edit file.
- `write-90-*`, `guide-*`: new files taller than the pane, of 90 short lines and of lines up to 350 characters. The top is cut
  off and `↑ N more lines` stands under the options. Keys had been pressed in `write-90-24x40`, `60x60` and `80x20`, so the
  highlight there is not where it started.
- `fetch-alpha-*` and `fetch-bravo-*`, `read-a-*` and `read-b-*`: two fetches, and two read-only commands, that one teammate had
  open at the same time.
- `mcp-*`, `webfetch-*`: an MCP tool with and without input, and WebFetch, whose third option is not a plain "No".
- `amend-*`: after Tab, with the highlighted option open for typing. `down1`, `down2`: the highlight moved.
- `plain-*`: the same dialogs under the renderer that is not full screen. They are drawn the same.
- `idle`: the lead's pane with nothing to answer.

Changed after capture: rows more than three above the dialog's top rule are dropped, trailing spaces and blank rows at the
end are dropped, and the status row in `idle` is shortened. Not captured: Windows, WSL, iTerm2 panes, a dialog with two or four
options, NotebookEdit, an Edit taller than the pane, and an Edit whose change has a gap in it.
