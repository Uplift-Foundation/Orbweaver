# CB-552 captures

Real transcript rows, cut from live sessions on 2026-12-11 (Claude Code 2.1.345, Codex 0.174.0) and from an existing Grok 1.0.106 `updates.jsonl`. Each picture's base64 is replaced with a 4x4 synthetic PNG, home paths are rewritten to `/Users/w`, and the reply text is replaced with a neutral sentence. Row shapes and every other field are as written.

| File | Rows | Should read as |
| --- | --- | --- |
| `claude-read-and-reply.jsonl` | `tool_use` Read; the `user` row whose `tool_result` nests an image block (and `toolUseResult` repeats it); the reply naming the path | `· Read …` tool line, one System picture turn with bytes captioned `option-01.png` (named from the tool_use), the reply, one Assistant picture turn carrying the path, captioned with its name |
| `codex-view-and-reply.jsonl` | `item_completed` `ImageView` with a `file://` path; `AgentMessage` naming the path | `· view_image  option-01.png`, a picture turn carrying the decoded path, the reply, a picture turn carrying the path; both captioned `option-01.png` |
| `grok-read-and-attach.jsonl` | `tool_call` read_file; completed `tool_call_update` with an image content (and `rawOutput` repeating it); `user_message_chunk` with an attached image | `· read_file`, one System picture turn with bytes captioned with the read target's name, one User picture turn with bytes captioned with the attachment uri's name |
