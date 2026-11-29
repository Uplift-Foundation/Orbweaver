# Muse (muse.ai) findings

What was measured about Muse's gateway for CB-521, and what was not. Everything under **Confirmed** was run on a real machine against a real account and names the instrument; everything under **Assumed** is taken from [muse-cli](https://github.com/nikships/muse-cli)'s notes (MIT, read at commit `2ff43b48`) or reasoned, and has not been run here. Where a measurement disagrees with muse-cli's notes, this file says so and the measurement wins.

Measured 2026-11-28 on three machines (a MacBook and a Mac mini, both osx-arm64, and a Windows 11 PC, win-x64; .NET 10.0.11 on each), one account, inside about three hours. All three machines sit behind the same home network, so this is one egress address, and it is a single regime: the internal APIs are unversioned, and nothing here says how they behave next month, from another network, or for another account.

The instrument is `tools/muse-probe`, which compiles in the shipped `Muse/MuseNoise.cs`, `Muse/MuseProto.cs` and `Muse/MuseFraming.cs`. It prints lengths, status codes, key names and enum words only. No cookie, token, VM id or message text is in this file, in the probe's output, or in any commit.

```bash
dotnet run --project tools/muse-probe -- chain [plain|plain-h2|bc|bc12]
dotnet run --project tools/muse-probe -- controls
dotnet run --project tools/muse-probe -- call GET <path>
dotnet run --project tools/muse-probe -- watch [seconds] [sessionId]
dotnet run --project tools/muse-probe -- wake
```

## The chain

```
cookies ─► POST https://muse.ai/api/auth/check                      → access_token
        ─► GET  https://muse.ai/api/session                         → vm_id
        ─► POST https://muse.ai/api/hatch/token {vmAddress,vmName}  → token
wss://hatch.metaaivm.com/v1/noise?vm_id=…&auth_token=…
  Noise_XX_25519_AESGCM_SHA256, fresh static key per connection
  one WebSocket binary message per Noise message
  NoiseTransportFrame{chunk_id, chunk_index, total_chunks, payload}
    payload = ServiceRequest{service, payload = ServiceFrame{stream_id, request}}
    reply   = ServiceResponse{payload = ServiceFrame{stream_id, response | body_chunk | reset}}
```

## Confirmed

### The transport: nothing special is needed

All six hops complete on every transport tried, on every machine tried. The first table is the MacBook.

| Transport | TLS | HTTP | auth/check | session | hatch/token | WSS upgrade | Noise XX | chat.history |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `plain` | platform (macOS) | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |
| `plain-h2` | platform (macOS) | 2 for HTTPS | 200 | 200 | 200 | 101 | pass | 200 |
| `bc` | BouncyCastle 2.7.0, default hello, 1.3 and 1.2 offered | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |
| `bc12` | BouncyCastle 2.7.0, **TLS 1.2 only** | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |

On the other two machines, with a self-contained build of the same probe:

| Machine | Platform TLS | `plain` | `plain-h2` | `bc` | `controls` |
| --- | --- | --- | --- | --- | --- |
| Windows 11 PC (win-x64) | SChannel | all six pass | all six pass | all six pass | all refused |
| Mac mini (osx-arm64), over ssh | macOS | all six pass | not run | all six pass | all refused |

To run those, the cookie jar was copied over ssh into a new folder in the user's profile on each machine (on Windows with inheritance removed and access granted to the user alone; on the mini mode 0700 with the file 0600), and **the folder was deleted from both machines afterwards and its absence confirmed.**

`plain` is `HttpClient` and `ClientWebSocket` with no TLS customisation at all, so it is the cheapest transport and the one to build on. Stock `curl` 8.7.1 (SecureTransport/LibreSSL) also got 200 from `/api/session` over both HTTP/1.1 and HTTP/2.

`bc12` is the fingerprint control. A BouncyCastle hello that offers only TLS 1.2 resembles no browser, and it was accepted at both `muse.ai` and `hatch.metaaivm.com`. **muse-cli's statement that the edge resets a non-Chrome TLS handshake is not reproduced.** No reset, alert or 403 attributable to the hello was seen on any hop. Neither ALPN nor HTTP/2 matters: HTTP/1.1 is accepted everywhere.

Each hop took about 50 to 700 ms; a cold chain is about 1.5 s end to end.

### Refusals, so that a pass means something

`controls` runs each of these on the `plain` transport. All were refused.

| Request | Result |
| --- | --- |
| `GET /api/session`, no cookies | 401 |
| `POST /api/auth/check`, no cookies | 401 |
| `POST /api/auth/check`, cookies, no `Sec-Fetch-*` | 403 |
| `POST /api/auth/check`, cookies, no `Origin`/`Referer`/`User-Agent`/`Sec-Fetch-*` | 403 |
| WSS upgrade, one character of `auth_token` changed | 403 |
| WSS upgrade, no `auth_token` | 401 |
| WSS upgrade, good token, a random `vm_id` | 403 |

So the chain is gated on the cookies and on the token being the one issued for that VM, not on anything about the client.

### On Windows a refused upgrade has no status code

On the Windows PC the three WSS refusals were refused, but `ClientWebSocket` did not report 401 or 403. Each surfaced as `WebSocketException` wrapping `Win32Exception: The message received was unexpected or badly formatted`, which is SChannel failing below HTTP. It was the same on two runs. Run over BouncyCastle on that same machine, minutes apart, the same three requests read `HTTP/1.1 403 Forbidden`, `401 Unauthorized` and `403 Forbidden`, exactly as on both Macs. So the server answers with a status on Windows too, and it is the platform TLS that loses it.

- **Confirmed:** with the platform TLS on Windows, a refused upgrade cannot be classified by status. On macOS it can.
- **Not measured:** what a 502 from a sleeping VM looks like through SChannel. The VM was awake for the whole Windows run. Why SChannel fails on these responses was not investigated.
- **Consequence:** the connect logic must not branch on the upgrade's status. It asks muse.ai instead: after any failed upgrade, `auth/check` says whether the sign-in is still good, and if it is, the failure is treated as a VM that needs waking.

### What is not required

Measured the same way, and accepted:

- `GET /api/session` with cookies and **no** `Sec-Fetch-*` headers: 200. The 403 is specific to the POST.
- `POST /api/hatch/token` with cookies and **no** `Authorization` bearer: 200, same body size. The reverse, bearer and no cookies, is 401. So the access token from `auth/check` is not what authorises this call today. The web client sends it and so should Orbweaver; the point is that a failed `auth/check` should not be read as the only way in.
- The WSS upgrade with **no** `Origin` and **no** `User-Agent`: 101, and the handshake is answered.

### A sleeping VM answers the upgrade with 502

The first three runs failed at the WSS upgrade with `502 Bad Gateway` on `plain`, `plain-h2` and `bc` alike, with all three HTTPS hops passing. `uvx --from muse-cli muse-cli status`, run at the same moment, failed identically (`Refused WebSocket upgrade: 502`), so it was the VM and not the client. About an hour earlier the same command had worked.

It happened twice, about an hour apart, which is also the only evidence of how long an idle VM stays up: somewhere under an hour.

`POST https://muse.ai/api/hatch/vm/wake` with `{vm_id, retry_count: 0}` (cookies, bearer and the `Sec-Fetch-*` headers) returns 200 with a 27-byte `{status}` body.

- **First time:** one wake, and the chain passed on the next attempt ten seconds later. No control.
- **Second time, with a control:** four upgrades over about 100 seconds all returned 502 with no wake sent. Then one wake, and the chain passed on the first attempt, 5 seconds later.

So:

- **Confirmed:** 502 on the upgrade is what a client sees when the VM is not running, and it is not an auth failure.
- **Confirmed, on two occasions and one control:** a sleeping VM does not come back by being connected to, and does come back within 5 to 10 seconds of a wake.
- **Confirmed:** waking a VM that is already awake returns the same 200 and changes nothing a client can read. The newest history `seq`, `transcript_revision`, the session count, the newest `updated_at_ms` and the unread total were identical before the wake and eight seconds after.
- **Confirmed:** `vm_state` in `/api/session` is not a sleep signal. It read `UNKNOWN` (with `status=assigned`, `vm_state_source=live`) both while the upgrade was returning 502 and after it was returning 101, on all three machines.
- **Not observed:** whether a wake shows anything in the Muse app itself, on the phone or the desktop. Nobody was looking at one. What can be said is the line above: it adds no chat event and no unread count.
- **Not measured:** the worst-case wake time, and whether wakes are rate-limited.

### Noise

- The protocol name is `Noise_XX_25519_AESGCM_SHA256` with no prologue. `Muse/MuseNoise.cs` completes the handshake against the live gateway, and matches the published cacophony vector for that name from both roles (`MuseNoiseTests`).
- Message 1 is 32 bytes, message 2 is 132 bytes, message 3 is 64 bytes.
- **Message 2 carries a 36-byte payload.** muse-cli's notes say "empty payloads both ways"; its Noise library returns the payload and the client discards it. 132 = 32 (e) + 48 (encrypted s) + 36 + 16 (tag).
- **The payload is the server's static public key, sent a second time.** It parses as protobuf: field 2, a nested message of 34 bytes, whose field 1 is 32 bytes, and those 32 bytes equal the responder's static key `rs` that the handshake itself delivers. It was byte-identical on every connection it was compared on: several from the MacBook and three from the Windows PC, over about half an hour. It was not compared across a VM sleep, or on the mini. It is not a mode flag or an attestation: there is no varint in it at all. The schema's name for it is unknown, and muse-cli's notes mention an attested mode "for other configurations" that this account does not negotiate and that was not seen.
- **So the server's static key was stable** over that half hour. A client could pin it on first use. This plan does not, because nothing says the key survives a VM migration; the handshake accepts any payload, empty or not, and ignores it.
- Message 3's payload is empty and is accepted empty.
- A fresh random static key per connection is accepted; the server does not pin the client's key.

### Envelopes

The schema, rebuilt from muse-cli's `desc0.bin` and `desc1.bin` (both proto3):

```proto
// noise_transport.proto, package ingress_rev_proxy
message NoiseTransportFrame {
  optional int64  chunk_id     = 1;
  optional uint32 chunk_index  = 2;
  optional uint32 total_chunks = 3;
  optional bytes  payload      = 4;
}

// noise_envelope.proto, package hatch.noise
enum ServiceType { SERVICE_DAEMON = 0; SERVICE_SENTINEL = 1; SERVICE_VAULT = 2;
                   SERVICE_AUTHD = 3; SERVICE_SSH_ACCESS = 4; SERVICE_YOLK = 5; }
message ServiceRequest  { ServiceType service = 1; bytes payload = 2; }
message ServiceResponse { bytes payload = 1; }
message ServiceFrame {
  int64 stream_id = 1;
  oneof kind { ApplicationRequest request = 2; ApplicationResponse response = 3;
               BodyChunk body_chunk = 4; Reset reset = 5; }
}
message Header { string key = 1; string value = 2; }
message ApplicationRequest  { string verb = 1; string path = 2; repeated Header headers = 3; bytes body = 4; bool end_body = 5; }
message ApplicationResponse { int32 status = 1; repeated Header headers = 2; bytes body = 3; bool end_body = 4; }
message BodyChunk { bytes data = 1; bool end_body = 2; }
message Reset {
  enum Code { CODE_UNSPECIFIED = 0; CANCELLED = 1; TIMEOUT = 2; PROTOCOL_ERROR = 3;
              REFUSED_STREAM = 4; INTERNAL_ERROR = 5; SERVICE_UNAVAILABLE = 6; }
  Code code = 1; string reason = 2;
}
```

- `Muse/MuseProto.cs` encodes these by hand. `MuseProtoTests` compares it byte for byte with what Python `google.protobuf` produces from the same descriptors, for the request muse-cli's `gateway.py` builds and for each response kind. The gateway accepts what it encodes.
- `chunk_index = 0` is written on the wire, because the transport frame's fields are `optional` (explicit presence). The other messages omit defaults.
- A request with stream id 1, an `x-request-id` header and `end_body = true` is answered on the same stream id.
- **A small unary reply is three WebSocket messages, not one**: an `ApplicationResponse` carrying the status and headers, then `BodyChunk` frames up to `end_body`. A client that reads one frame and stops gets headers and no body. This held for every call made (bodies of 69 bytes to 12.5 KB).
- A 4xx comes back the same way: `GET /chat/unread_count` returned status 404 inside the tunnel with a JSON body `{ok, error: {code, message}}`. HTTP errors are in-band; the socket stays up.
- Successful JSON replies are wrapped as `{ok: true, result: {...}}`.

### Reply shapes

Key names and types only. Counts are this account's on the day.

`GET /api/session/list` (6 sessions):

```
result.sessions[]: session_id:str title:str snippet:str status:str
  is_primary:bool is_thread:bool pinned:bool archived:bool
  can_send_messages:bool can_send_actions:bool unread_count:num
  created_at_ms:num updated_at_ms:num
```

Exactly one session had `is_primary = true, is_thread = false` (the main chat); the other five were `is_thread = true`. All six had `status = "completed"`, none pinned, none archived, none untitled. **Only one value of `status` was observed**, so what a working session reports here is not known.

`GET /tasks` (8 schedules):

```
result.schedules[]: id:str title:str path:str schedule_key:str mode:str enabled:bool
  execution_target:str is_heartbeat:bool timezone:str next_run_at_utc:num|null
  cadence:{kind:str, run_at_utc | interval_seconds | time | month_days}
result.invalid[]
```

`mode` was `task` (7) or `heartbeat` (1), and the heartbeat row also had `is_heartbeat = true`. `cadence.kind` was `runonce` (5), `interval`, `daily`, `monthly`. Five of eight were disabled; `next_run_at_utc` is null for those.

`GET /tasks/runs?limit=40`:

```
result.runs[]: run_id:str job_id:str status:str trigger_reason:str attempt:num
  scheduled_for_utc:num result_summary:str error_text:str|null
```

All 40 were `status = "succeeded"`; `trigger_reason` was `scheduled` (39) or `maintenance_coalesced` (1). **No failed or running run was observed**, so those status words are not known.

`GET /chat/history?limit=N`:

```
result: channel:str has_more:bool transcript_revision:num
result.chat_events[]: event_name:str role:str seq:num message_id:str
  display_text:str display_text_ready:bool occurred_at_ms:num
  reply_to_message_id:str parent_message_id:null visibility:str transcript_surface:str
  resources[]: {kind, label, mime_type, uri, metadata}
  payload:{content:str display_text:str role:str seq:num status:str|null
           session_id:str is_thread:bool message_id:str source:str metadata:{..} …}
```

Over the newest 40 events: `event_name` was `message.assistant` (23) or `message.user` (17); `payload.status` was `completed` on every assistant event and null on every user event; `reply_to_message_id` was empty on 34 and non-empty on 6. **None of the six had `reply_to_message_id` equal to its own `message_id`**, so muse-cli's description of proactive pushes as "self-referential" is not what this sample shows; what the non-empty value points at was not examined. No `display_text` in the sample contained the U+2068/U+2069 isolates, and no `delta.presentation` event was in it.

`POST /chat/subscribe` with `{"capabilities":["chat_cancel","delta_stream"]}`, listened to for 15 s on an idle chat:

- Status 200, `content-type: application/x-ndjson`, and the stream stays open.
- Every record is `{type: "event", event: <name>, seq, ts_ms, payload}`.
- Four records arrive immediately as a snapshot: `model_lock.updated`, `agent.status` (`payload.activity_code = "online"`, with `activity_text`, `session_id`, `is_thread`), `task.status` (`payload.status = "pending_init"`, with `active_subagent_count`, `session_id`, `task_id`), and `approvals.snapshot`.
- **`approvals.snapshot` was 56.7 KB in one record**, spread over several body chunks. A subscriber has to buffer across chunks and split on newlines; a record is not a frame.
- `agent.status` and `task.status` are not in muse-cli's notes. They look like the direct signal for an orb's working state, but only their idle values have been seen.

### Cookies

- The jar the probe uses is a Netscape `cookies.txt` with ten `muse.ai`/`.muse.ai` rows, 3029 characters as a `Cookie` header. `hatch_sess` is 881 characters and is marked `#HttpOnly_`, which a parser has to strip rather than treat as a comment.
- **`hatch_sess` alone is sufficient, and it is necessary.** A jar holding only that one row (an 892-character `Cookie` header) completed all six hops. The other nine cookies without it got 401 at `auth/check`. So a user who pastes just `hatch_sess=…` out of the browser's developer tools has given Orbweaver everything it needs, and only that one value has to be kept.
- That `hatch_sess` came from a fresh login in a separate Chromium profile (Meta's email-code flow, with "Remember this device") and is **persistent**, expiring about 30 days out. (Measured by the lead.)
- CDP `Storage.getCookies` against a Chromium started with a debug port returns `hatch_sess` with no keychain prompt. (Measured by the lead.)
- The everyday Edge profile's on-disk cookie database (`~/Library/Application Support/Microsoft Edge/Default/Cookies`; there is no `Network/Cookies`) holds `datr`, `dpr`, `theme`, `wd`, `__Host-hatch_one_tap` and `hatch_native_auth_*` for muse.ai and **no `hatch_sess`**, although that browser is logged in. muse-cli's own Edge export fails the same way. (Measured by the lead.)

### One real send (2026-11-28, the lead's single clearance)

One message, `Orbweaver CB-521 test: reply with the single word ok`, into the main chat, from `tools/muse-probe capture`. Subscription, history reads and the send all shared **one** connection, so this is also the answer to "can one connection carry both": **yes**, nothing was refused or misrouted. Timings are from the probe's own clock, in ms after the connection opened, and the server's `ts_ms` agrees with them to within a second.

| t (ms) | Where | What |
| --- | --- | --- |
| 0 to 260 | subscribe | the snapshot: `model_lock.updated`, `agent.status` (`online`), `task.status` (`pending_init`), `approvals.snapshot` (56.7 KB) |
| 4325 | send | `POST /chat/stream` `{items:[{type:"text",text}], node_id:<16 hex>, capabilities:{}}`, no `session_id` |
| 5224 | send | status 200 with a four-key body `{channel:"main", is_thread:false, message_id, reply_to_message_id, session_id}`. The stream carried only that. `reply_to_message_id` here equalled the body's own `message_id`, which is the sent user message's id |
| 5244 | subscribe | `task.status` `running` (twice, 30 ms apart) |
| 5277 | subscribe | `message.user` (the echo) |
| 5290 | subscribe | `agent.status` `working` |
| 10717 | subscribe | `agent.status` `responding`, then `working` again 3 ms later |
| 10732 to 10735 | subscribe | `delta.message_start`, then `delta.text_append` |
| 11516 | subscribe | `agent.status` `online` |
| 11556 | subscribe | `delta.message_done` (`status: completed`) |
| 11561 | subscribe | `task.status` `completed` |

- **Working, in words:** `agent.status.activity_code` is `online` when idle and `working` or `responding` while a run is on; `task.status.status` is `pending_init` before, `running` during and `completed` after. The run took about 6.3 s from the first `running` to `completed`. `agent.status` went idle 45 ms before `task.status` completed, so the two are tracked separately and a session counts as generating while either says so.
- **The delta records carry `session_id`** in their payload (the primary session's, here), plus `message_id`, `message_seq` (equal to the history event's `seq`) and their own `seq` (1, 2, 3 within the message). `delta.message_start` exists and muse-cli's notes do not mention it.
- **Reply versus push.** The assistant reply in `chat.history` had `reply_to_message_id` **empty**, and so did the user message. It is a new event with `seq` above the baseline (30011 after 29996), `event_name` `message.assistant`, `payload.status` `completed`, and it appeared in history 7.2 s after the send. Its `payload.metadata.root_message_execution_id` equals the `message_id` the live `agent.status` records carried, which links a run to its reply. A genuine reply therefore has an **empty** `reply_to_message_id`, which agrees with muse-cli. **No push happened during this window, so the push shape was not observed live**; muse-cli documents pushes (Telegram drafts, background task updates) as self-referential in that field, and the rule follows muse-cli. The rule the app uses is the conjunction: the first `message.assistant` with a `seq` above the baseline read taken before sending **and** an empty `reply_to_message_id`. An assistant event with a non-empty value still renders as a turn but is never taken as the reply.
- The history event appears once, already `completed`; no in-progress copy was seen in the polls (a poll every 2 s, so a copy shorter than that would be missed).
- `sessions.updated` did **not** arrive during this exchange. The main chat's own activity did not produce one.

What this capture did not do, against the architect's brief: it used one connection, not two; it did not poll `/api/session/list` during the run, so whether that list's `status` ever leaves `completed` is still unmeasured; it kept the listener up about 12 s after the reply, not 120 s, so a late media or follow-up event would be missed; and it saved no raw ndjson, only the scrubbed log (structure and enum words, ids as ordinals, text as a length), which is what the fixtures under `tests/UnitTests/Fixtures/muse/` are cut from.

### Signing in without a browser

muse.ai's own email-code sign-in works from a plain HTTP client. The endpoints were read out of the login page's script bundle (the logged-out `https://muse.ai/` is the login page; 47 public chunks), and the flow was then run once, end to end, with stock `curl` 8.7.1 and a cookie jar: no browser, no JavaScript, a non-Chrome TLS hello. It sent the account's owner one code email, which the lead read out of the mailbox.

| Step | Request | Result |
| --- | --- | --- |
| 1 | `POST /api/auth/native/restart`, body `{}` | 201. `flow_state = "started"`, a 43-character `csrf_token`, `saved_accounts`, `tos`, `password_encryption {key_id, public_key}`. Sets `hatch_native_auth_state`, `_device`, `_temp` and `_csrf` cookies. |
| 2 | `POST /api/auth/native/send-otp`, body `{contact_point: <email>, region: "US"}` | 201. `registration_state = "otp_sent"`, `password_login_available`, `flow`, `has_muse_account = true`. The email arrived within two seconds. |
| 3 | `POST /api/auth/native/confirm-otp`, body `{otp_code, remember_device: true, return_to: "/", security_key_related_origins: false}` | 200. `{redirect_to, auth_meta_session: {frl_access_token, frl_account_id}}`, and `Set-Cookie: hatch_sess=…; Max-Age=2592000; Domain=.muse.ai; HttpOnly; Secure; SameSite=Lax`. |

Every request carried the headers the other muse.ai POSTs need (`Origin`, `Referer`, the Chrome `User-Agent`, `Sec-Fetch-*`), `Content-Type: application/json`, an `X-Hatch-Waterfall-Id` (a client-made UUID, the same one on all three), the cookies set so far, and from step 2 on `X-Hatch-CSRF-Token` with the token from step 1. The bundle also sends `X-Hatch-Activation-Source` and `X-Hatch-Caa-Reg-Entry-Point`; they were left out and nothing objected.

- **Confirmed:** the three steps produce a `hatch_sess` of 889 characters with `Max-Age` of exactly 30 days, and that cookie completes all six hops of the chain on the probe's `plain` transport. Forty seconds passed between requesting the code and confirming it.
- **Confirmed:** no captcha, checkpoint or two-factor step appeared for this account, from this network, on this one run.
- **Confirmed:** signing in this way did not disturb the existing session. The original jar still completed the chain afterwards.
- **Confirmed:** the reply to step 3 contains a Meta access token (`frl_access_token`) in its body. Orbweaver has no use for it; it must be discarded unread and never logged.
- **Unmeasured guess:** `MuseSignInFlow` posts `{}` to `/api/auth/native/resend-otp`. That body, and that path, come from reading the bundle and the plan; neither has been seen live, so a resend may need fields it does not send.
- **Not run:** a wrong code, an expired code, resend (`resend-otp`), a phone number as the contact point, an account with two-factor on, an account with no Muse (`has_muse_account = false`), and a second attempt soon after the first (rate limits). One run, one account.
- **Read in the bundle, not seen live:** step 1 can answer `flow_state = "new"`, after which the client posts `{}` to `/api/auth/native/start`; other states are `two_factor_required`, `completion_required`, `reactivation_required`, `linking_disclosure_required`, `registration_blocked` and `ntp_upsell_restart_required`. Any step can answer 403 with `{type: "checkpointRequired", checkpointUrl}` or `{type: "regionNotSupported"}`, as a problem object `{type, title, detail}`. A password sign-in exists (`confirm-password`) and encrypts the password client-side with the key from step 1; it was not attempted and is not wanted.
- **The session this created was not kept.** Its cookie jar was deleted from the scratch directory as soon as the chain had passed, and it was never copied into the repository or printed. It was **not** revoked on the server, so it remains a valid, unused sign-in on the account until it expires in 30 days; `/api/logout` exists in the bundle and was not called, because whether it ends one session or all of them is unknown and the working jar was not worth the test.

## Open questions

- **Why the logged-in Edge profile has no `hatch_sess` on disk.** Unknown. It is recorded as a fact about one profile, and no cause is assumed. It is the reason reading a browser's cookie database is best-effort and importing a cookies file or a pasted cookie line is the path that has to work.
- **What a failed, cancelled or waiting session, task and run look like**, and whether `/api/session/list` ever reports a session as anything but `completed`. The working words for the main chat are now known (see "One real send"); nothing else is.
- **Whether the gateway keeps an idle socket open, and for how long.** The longest connection held was 15 s.
- **Whether an open subscription keeps the VM awake.** If it does, Orbweaver running would hold a VM up all day; if it does not, a long-lived socket will be dropped when the VM sleeps. Both sleeps happened with no connection open.

## Assumed

From muse-cli's notes, not run here:

- Sending a message into a **side** chat (`session_id` in the body), and `node_id` being kept across sends rather than made fresh each time. Sending to the main chat was run once (see "One real send").
- A side chat's activity shows on `chat.subscribe` only as `sessions.updated`. Main-chat `delta.*` records were seen (see "One real send"); side chats were not.
- Generated media arrives as a separate assistant event some seconds after the text, as `delta.presentation` with `payload.kind` of `image`, `file`, `external_link`, `internal_link_action_card`, `space_build_completed`, `browser_task`, `html` or `voice_options`, and is fetched with `GET /media/raw/workspace/<path>` as a raw-path daemon request over the tunnel.
- A reply larger than 65535 bytes is split across transport frames sharing a `chunk_id`. `MuseChunkAssembler` implements and unit-tests this, but **no chunked frame was seen live**: the largest reply here was 56.7 KB and every frame had `total_chunks = 1`.
- `session.start`, `session.rename`, `session.pin` and the rest of the route table's 402 methods.
- (No longer planned for v1, kept for the record.) Chromium cookie decryption on macOS (`v10`, AES-128-CBC, PBKDF2-HMAC-SHA1 of the "<Browser> Safe Storage" keychain item, salt `saltysalt`, 1003 rounds, a SHA-256(host) prefix on database version 24 and later) and Firefox's plain `moz_cookies`.
- The `hatch_sess` lifetime stays about 30 days and is not slid forward by use.

Not run at all:

- **Another network.** All three machines share one egress address. A fingerprint or reputation check keyed on the address would not have shown here.
- **A second account**, or an account without a VM assigned (`/api/session` is documented as able to return `{"status":"unavailable","vm_resolution_issue":{"kind":"retryable"}}` with no `vm_id`; this account always returned one).
- **An expired or revoked cookie.** The 401 above is from sending none.

## Transport follow-ups (engineer A, 2026-11-28)

### One connection for a subscription and requests

- **Confirmed (by the lead's account, from the one real send):** a single connection carried the `chat.subscribe` subscription and the requests made alongside it. I did not measure this myself: the dedicated `muse-probe concurrent` mode (subscription plus `session/list` three in a row and three at once through the shipped gateway) was built and then dropped by the lead, and its one attempt got a 502 because the VM was asleep. The mode is in the probe and has never completed a run.
- **Consequence:** `MuseSessions` uses one connection for both, as designed. The two-connection fallback is not built.

### `chat.stream` as a subscription

- **Confirmed on loopback only, not against Muse:** `MuseGateway.SubscribeAsync(ChatStream)` yields the reply's JSON as one record when the server ends the body, can be cancelled by the caller after the first record when the server does not end it, and throws `MuseGatewayException` on a non-2xx. That proves the client side. Whether the real server ends the body of a `chat.stream` reply is not measured.

### Refused upgrades on macOS

- **Confirmed:** a refused TCP connect arrives as `WebSocketException` → `HttpRequestException` → `SocketException`, not a `WebSocketException` whose own inner exception is the `SocketException`. A refused upgrade carries its HTTP status only when `ClientWebSocketOptions.CollectHttpResponseDetails` is on.
- **Assumed, not seen:** that Windows' SChannel refusal has no `SocketException` anywhere in its chain, so it is classified as a refusal. Nothing was run on Windows.

### The unit of `next_run_at_utc` and `scheduled_for_utc`

- **Still not measured.** The one read that would settle it, `GET /tasks`, was attempted once on 2026-11-28 with the probe's digit-count output (10 digits means seconds, 13 milliseconds; the value is never printed) and the upgrade was refused with 502, a sleeping VM. No wake was sent. `MuseSessions.FromEpoch` therefore keeps its guess: above 1e11 is milliseconds, anything else seconds.

## Avatar identity and clips (measured 2026-11-28, CB-521 addendum)

Read-only, on the real account, through `tools/muse-probe call GET`. **Confirmed:**

- `GET /identity` answers 200 with `{ok, result:{name, name_set, path, updated_ms, avatar:{image_exists, video_exists, canonical_path, chat_theme_color, image_path, darkmode_image_path, video_variants, aspect_ratio_video_variants, darkmode_video_variants, call_idle_videos, call_portraits, video_call_eligible, assets_revision}}}`. `chat_theme_color` is `#RRGGBB`.
- Every path is a bare workspace path (`workspace/avatars/...`), fetched with `GET /media/raw/<path>` over the same tunnel as chat media. `peers.avatar` was not needed and was not called.
- The still (`image_path`) is a **static** 1600x1600 webp of 281 KiB, so a 128 KiB cap would have refused it. Its dark twin is `darkmode_image_path`.
- `video_variants` and `darkmode_video_variants` map a state (`idle`, `connecting`, `working`, `waking`, `waiting_for_subagents`, `milestone_level_up`, and `making_something` in dark only) to an MP4. The two idle clips measured: H.264 High, yuv420p, 720x720, 24 fps, 5.0 s (479,774 bytes) light and 8.0 s (734,940 bytes) dark. `aspect_ratio_video_variants` are 9:16 dance clips and `call_idle_videos` are 7x12, neither square, so neither is used.
- A 735 KB clip came over the tunnel in 210 ms.

**Also confirmed (same day):** the `working`, `waking` and `waiting_for_subagents` clips, light and dark, are all square 720x720 H.264 at 24 fps (5 s light, 8 s dark), 259 to 491 KiB, and decode through the app's decoders. `waiting_for_subagents` is the same file as `working` in both themes. Run through the real `/identity` reply, `MuseClipCache.PathFor` resolves every state to the right file, dark or light, and an unknown state to idle. A frame from each: `working` is the agent typing at a laptop with headphones, `waking` is a full-body stretch, so the waking clip reads smaller inside a round orb than the head-and-shoulders ones.

**Not measured:** what changes `assets_revision` versus `updated_ms`. The app reads `/identity` about once a minute and refetches a file only when its name, a hash of path, revision and `updated_ms`, is new. `identity.subscribe` was not used.

## The animated avatar over the peer link: real clip sizes (measured 2026-11-29, CB-521 round 2)

Read-only, on the one signed-in account on a MacBook, with `tools/muse-probe clips <dir>` (two kinds of GET and nothing else: `/identity`, then `/media/raw/<path>` for each state; no chat message, no wake). The source videos were then decoded with **ffmpeg** (first 48 frames at 12 fps, 144 px, then 72 px), which mirrors the app's decoder (`VideoFrameDecoders`: 48 frames, 12 fps, 144 px, scaled to 72 for the orb) but is **not** the app's own decoder, and run through the real `MuseClipBundle.Build` to get the frames the relay sends. The peer wraps those frames as one JSON document of base64 frames.

| clip | source video | frames | peer bundle (JSON) | share of the 2 MiB cap | largest frame |
| --- | ---: | ---: | ---: | ---: | ---: |
| idle, light | 479,774 B | 48 at 72x72 | 111,509 B | 5.3% | 1,708 B |
| working, light | 302,770 B | 48 at 72x72 | 106,856 B | 5.1% | 1,588 B |
| waking, light | 259,052 B | 48 at 72x72 | 80,220 B | 3.8% | 1,250 B |
| idle, dark | 734,940 B | 48 at 72x72 | 135,604 B | 6.5% | 2,044 B |
| working, dark | 490,565 B | 48 at 72x72 | 119,962 B | 5.7% | 1,764 B |
| waking, dark | 279,518 B | 48 at 72x72 | 84,173 B | 4.0% | 1,318 B |

`waiting_for_subagents` is the same file as `working` in both themes (302,770 and 490,565 bytes), so it has no bundle of its own. The source videos are 720x720, 24 fps, 5 s (light) and 8 s (dark).

**Not measured:** any other account; the app's own decoder on these files (the frame count and pixels are the ffmpeg approximation); 144 px frames through the relay's builder (at four times the pixels the bundles are expected to be about four times larger, so under 600 KB, but that is an estimate and not a measurement); a clip on a second machine, a phone or Windows.

||||||| parent of 1e90b6f5e (Page Muse history by before_seq, since a read never returns more than 200 events (CB-521 round 2))

## History reads are capped at 200 events, and `before_seq` is the cursor (QA, real account, 2026-11-29)

**Measured (confirmed, read-only against the real account, by QA with `muse-probe` GETs):** `chat.history` returns at most 200 events whatever `limit` says: `limit=200`, `250` and `400` each returned `chat_events` of exactly 200. So a client that pages by growing `limit` (round 1's panel, `docs/muse-plan.md` around line 286, and the first headless thread) reaches 200 events and then gets the same 200 back for ever, which read as "nothing older" and left every older message unreachable.

**The cursor that works (confirmed):** `/chat/history?limit=<n>&before_seq=<seq>` returns the events with a seq below it, newest first up to `limit`. `before_seq=1` returned no events; `limit=200` with `before_seq=10000` returned 200; `before_seq=3000` returned 107, `1000` returned 78 and `300` returned 44. History is therefore at least a few thousand events deep.

**What the code does now:** both the desktop panel (`MuseChatSession.LoadOlderAsync`) and the shared remote thread (`MuseRemoteThread`) ask for one page of 50 with `before_seq` set to the lowest seq of any event read so far (messages or not, `MuseHistory.OldestSeq`), and prepend only that page. A page with no event at all is the start of the chat whatever `has_more` says; a page of events that are not messages shows nothing and does not end the chat, since the next cursor moves past it. The thread's catch-up read after a burst pages back the same way rather than widening the limit.

**Not confirmed:** whether `has_more` is reliable on a `before_seq` page (the code does not depend on it alone: an empty page ends the chat), and whether events are ever numbered non-monotonically across `before_seq`.

## The clips at 144 px through the relay's builder (measured 2026-11-29, CB-521 round 2, contract 2.17)

Real Muse clips from the one signed-in account (the same six source videos the table above lists, byte-identical in size: 479,774 / 734,940 / 302,770 / 490,565 / 259,052 / 279,518 bytes), decoded with **ffmpeg** to 48 frames at 12 fps and 144 px (not with the app's own decoder, so the frames are an approximation of what it holds), and run through the real `MuseClipBundle.Build`, which is what `MuseClipFrames.BundleOf` calls for the 144 px frames:

| clip | frames | size after the ladder | bundle bytes (frames) | largest frame | v5 windows |
| --- | ---: | --- | ---: | ---: | ---: |
| idle, light | 48 | 144x144 | 144,638 | 3,200 B | 5 |
| working, light | 48 | 144x144 | 139,630 | 3,026 B | 5 |
| waking, light | 48 | 144x144 | 95,180 | 2,108 B | 3 |
| idle, dark | 48 | 144x144 | 187,630 | 4,132 B | 6 |
| working, dark | 48 | 144x144 | 164,488 | 3,482 B | 5 |
| waking, dark | 48 | 144x144 | 105,814 | 2,382 B | 4 |

Every clip kept all 48 frames at 144 px with no rung of the reduction ladder used: the largest bundle is 187,630 bytes, 9% of v5's 2 MiB, and the largest frame 4,132 bytes, 13% of its 32,768-byte cap. (The earlier estimate of up to 550 KB was four times the 72 px bundles; the real ratio is nearer 1.3.) The mechanism that makes the offer per clip is `PersonaImageBundle.Fit`: at 144 px it tries each frame at quality 80, 60, 40, drops every other frame if the total is over 2 MiB, and when a frame fits no quality halves the side for that clip alone; `MuseClipFrames.BundleOf` falls back to the orb's own 72 px frames only when no bundle fits at any side. The fall back to 72 is covered by a test with a fake encoder, not by any real clip, none of which needed it.

**Not measured:** the app's own decoder on these files (AVFoundation or Media Foundation), a second account, and a phone drawing the 144 px frames.
