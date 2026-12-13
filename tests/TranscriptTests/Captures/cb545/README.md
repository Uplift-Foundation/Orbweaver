# CB-545 captures

`claude-senduserfile.jsonl` is two real `SendUserFile` rows cut from live Claude Code 2.1.331 transcripts on 2026-11-25: one input with `display`, one without. Session id, uuids, tool-use ids and the home path are replaced; the rows keep only the keys `ChatTranscript.Map` reads plus identity keys. Both real paths are absolute (no relative path has been captured), so every relative-path case in `Cb545Captures` is hand-built from these rows and labelled that way.

| File | Rows | Should read as |
| --- | --- | --- |
| `claude-senduserfile.jsonl` | `tool_use` SendUserFile, one file each, with a caption | one assistant turn each: caption, blank line, one `- [name](file://…)` bullet; no `· SendUserFile` line |
