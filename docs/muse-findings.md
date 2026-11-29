# Muse (muse.ai) findings

What was measured about Muse's gateway for CB-521, and what was not. Everything under **Confirmed** was run on a real machine against a real account and names the instrument; everything under **Assumed** is taken from [muse-cli](https://github.com/nikships/muse-cli)'s notes (MIT, read at commit `2ff43b48`) or reasoned, and has not been run here. Where a measurement disagrees with muse-cli's notes, this file says so and the measurement wins.

Measured 2026-11-28 on one MacBook (osx-arm64, .NET 10.0.11), one account, one network, inside about ninety minutes. That is a single regime: the internal APIs are unversioned, and nothing here says how they behave next month, from another network, or for another account.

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

All six hops complete on every transport tried.

| Transport | TLS | HTTP | auth/check | session | hatch/token | WSS upgrade | Noise XX | chat.history |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `plain` | platform (macOS) | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |
| `plain-h2` | platform (macOS) | 2 for HTTPS | 200 | 200 | 200 | 101 | pass | 200 |
| `bc` | BouncyCastle 2.7.0, default hello, 1.3 and 1.2 offered | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |
| `bc12` | BouncyCastle 2.7.0, **TLS 1.2 only** | 1.1 | 200 | 200 | 200 | 101 | pass | 200 |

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

### What is not required

Measured the same way, and accepted:

- `GET /api/session` with cookies and **no** `Sec-Fetch-*` headers: 200. The 403 is specific to the POST.
- `POST /api/hatch/token` with cookies and **no** `Authorization` bearer: 200, same body size. The reverse, bearer and no cookies, is 401. So the access token from `auth/check` is not what authorises this call today. The web client sends it and so should Orbweaver; the point is that a failed `auth/check` should not be read as the only way in.
- The WSS upgrade with **no** `Origin` and **no** `User-Agent`: 101, and the handshake is answered.

### A sleeping VM answers the upgrade with 502

The first three runs failed at the WSS upgrade with `502 Bad Gateway` on `plain`, `plain-h2` and `bc` alike, with all three HTTPS hops passing. `uvx --from muse-cli muse-cli status`, run at the same moment, failed identically (`Refused WebSocket upgrade: 502`), so it was the VM and not the client. About an hour earlier the same command had worked.

One `POST https://muse.ai/api/hatch/vm/wake` with `{vm_id, retry_count: 0}` (cookies, bearer and the `Sec-Fetch-*` headers) returned 200 with a 27-byte `{status}` body, and the next chain, ten seconds later, passed.

- **Confirmed:** 502 on the upgrade is what a client sees when the VM is not running, and it is not an auth failure. 401 and 403 are the auth failures.
- **Likely, from one observation:** the wake is what brought it back. It was one wake and one success, with no control run that waited without waking.
- **Confirmed:** `vm_state` in `/api/session` is not a sleep signal. It read `UNKNOWN` (with `status=assigned`, `vm_state_source=live`) both while the upgrade was returning 502 and after it was returning 101.
- **Not measured:** how long a VM stays up when idle, how long a wake takes at worst, and what `wake` returns for a VM that is already awake.

### Noise

- The protocol name is `Noise_XX_25519_AESGCM_SHA256` with no prologue. `Muse/MuseNoise.cs` completes the handshake against the live gateway, and matches the published cacophony vector for that name from both roles (`MuseNoiseTests`).
- Message 1 is 32 bytes, message 2 is 132 bytes, message 3 is 64 bytes.
- **Message 2 carries a 36-byte payload.** muse-cli's notes say "empty payloads both ways"; its Noise library returns the payload and the client discards it. 132 = 32 (e) + 48 (encrypted s) + 36 + 16 (tag). The payload is not a GUID in ASCII. What it is has not been determined, and nothing downstream needed it.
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

## Open questions

- **Why the logged-in Edge profile has no `hatch_sess` on disk.** Unknown. It is recorded as a fact about one profile, and no cause is assumed. It is the reason reading a browser's cookie database is best-effort and importing a cookies file or a pasted cookie line is the path that has to work.
- **What the 36-byte payload in Noise message 2 is.**
- **What a working, failed or waiting session, task and run look like.** Every status word observed was an idle or successful one.
- **Whether the gateway keeps an idle socket open, and for how long.** The longest connection held was 15 s.

## Assumed

From muse-cli's notes, not run here:

- Sending is `POST /chat/stream` with `{items:[{type:"text",text}], node_id, capabilities:{}, session_id?}`, where `node_id` is a random 16-hex-digit string the client makes up once and keeps. The stream carries only the send echo and then ends. **No message has been sent by anything in this repository.**
- A genuine assistant reply has an empty `reply_to_message_id`; anything else is a proactive push.
- `delta.text_append` and `delta.message_done` arrive on `chat.subscribe` for main-chat traffic only, and a side chat's activity shows there only as `sessions.updated`.
- Generated media arrives as a separate assistant event some seconds after the text, as `delta.presentation` with `payload.kind` of `image`, `file`, `external_link`, `internal_link_action_card`, `space_build_completed`, `browser_task`, `html` or `voice_options`, and is fetched with `GET /media/raw/workspace/<path>` as a raw-path daemon request over the tunnel.
- A reply larger than 65535 bytes is split across transport frames sharing a `chunk_id`. `MuseChunkAssembler` implements and unit-tests this, but **no chunked frame was seen live**: the largest reply here was 56.7 KB and every frame had `total_chunks = 1`.
- `session.start`, `session.rename`, `session.pin` and the rest of the route table's 402 methods.
- Chromium cookie decryption on macOS (`v10`, AES-128-CBC, PBKDF2-HMAC-SHA1 of the "<Browser> Safe Storage" keychain item, salt `saltysalt`, 1003 rounds, a SHA-256(host) prefix on database version 24 and later) and Firefox's plain `moz_cookies`.
- The `hatch_sess` lifetime stays about 30 days and is not slid forward by use.

Not run at all:

- **Windows and the Mac mini.** Every measurement above is one MacBook. Windows' platform TLS (SChannel) sends a different hello from macOS'; `bc12` passing makes a refusal there unlikely, and BouncyCastle sends the same bytes on every OS, so `bc` is a transport already shown to work if SChannel ever is refused. That is an argument, not a measurement.
- **A second account**, or an account without a VM assigned (`/api/session` is documented as able to return `{"status":"unavailable","vm_resolution_issue":{"kind":"retryable"}}` with no `vm_id`; this account always returned one).
- **An expired or revoked cookie.** The 401 above is from sending none.
