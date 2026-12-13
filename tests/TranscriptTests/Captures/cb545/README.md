# CB-545 captures

`claude-senduserfile.jsonl` is two real `SendUserFile` rows cut from live Claude Code 2.1.331 transcripts on 2026-11-25: one input with `display`, one without. Session id, uuids, tool-use ids and the home path are replaced; the rows keep only the keys `ChatTranscript.Map` reads plus identity keys. Both of those paths are absolute. The relative-path rows are in the second file (captured later by QA); the `../`, Windows, no-cwd and malformed cases in `Cb545Captures` are still hand-built and labelled that way.

| File | Rows | Should read as |
| --- | --- | --- |
| `claude-senduserfile.jsonl` | `tool_use` SendUserFile, one file each, with a caption | one assistant turn each: caption, blank line, one `- [name](file://…)` bullet; no `· SendUserFile` line |
| `claude-senduserfile-relative.jsonl` | two `tool_use` SendUserFile rows from a real Claude Code 2.1.346 session on the mini (2026-12-13), cwd `/Users/dev/Source/cb545-proof` after scrubbing: a real relative `./proof.pdf`, and an absolute out-of-root control. Neither has a `display` key | one assistant turn each; the first a link to `/Users/dev/Source/cb545-proof/proof.pdf` |
