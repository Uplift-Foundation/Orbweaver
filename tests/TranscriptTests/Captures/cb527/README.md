# CB-527 captures: a lead pane with five teammates

`tmux capture-pane -p` of one throwaway Claude Code 2.1.333 lead on the MacBook, 2026-11-30, in a detached tmux session on its own socket (`tmux -L cb527`) at 47 columns by 41 rows, `--teammate-mode in-process`, five teammates (`sleep-one` … `sleep-five`) that only ran `sleep 900`. Nothing here comes from a working session.

The question was whether any state other than really viewing a teammate draws `◯ main` or an `@` title, which is what the typing gate refuses on (CB-403). About 55 captures taken every 2-3 seconds while the lead was busy, a teammate's message arrived and teammates went idle and finished never did. With five teammates the footer collapses to `◯ 2 idle agents`; Enter on that row expands it.

| capture | how it was reached | should read |
| --- | --- | --- |
| `idle-main-w47` | idle, two teammates | prompt |
| `idle5-w47` | idle, five teammates (overflow row) | prompt |
| `sel5-6-w47` | the overflow row selected | prompt |
| `ovf-enter-w47` | Enter on the overflow row: footer expanded | prompt |
| `returned-w47` | back from a view, `❯ ⏺ main` selected | prompt |
| `lead-busy-w47` | mid-turn, `Thinking…` | prompt (the session record, not the screen, says busy) |
| `view-w47` | Enter on `sleep-one`: `@sleep-one` title, `◯ main`, `⏺ sleep-one` | unknown, `teammate-view` |
| `view5-w47` | Enter on `sleep-five` from the expanded footer | unknown, `teammate-view` |
| `view5-esc-w47` | the same view with the footer collapsed again | unknown, `teammate-view` |
| `background-tasks-dialog-w47` | Enter on the status line's `5 shells` pill | not a prompt |

How to get back from a view, measured: **Esc does not**, although the view's own first line says `esc to return`. One Esc clears the footer's row selection, further single Escs did nothing in four tries, and two quick Escs opened the rewind dialog of the teammate. What returned the pane to the lead every time: Down (selection starts on the status line's shells pill), Down again (`❯ ◯ main`), Enter. One Up too many lands on the pill, where Enter opens the background-tasks dialog. It is a sequence that depends on where the selection starts (Enter on a row leaves the selection on it, so a Down, Down, Enter run from there landed on a different teammate in the real-send run), so the note says to move with ↑ or ↓ until `main` is selected and nothing here presses it for the user.
