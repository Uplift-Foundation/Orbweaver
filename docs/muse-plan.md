# Muse (muse.ai) agent orbs and chat: build plan (CB-521)

The implementation plan for CB-521, written after the Step 0 spike. Read `docs/muse-findings.md` first: it says what was measured and what is only assumed, and this plan leans on that split throughout. Scope is fixed by the ticket: main-chat orb, side chats as orbs, scheduled tasks as cron orbs, a chat panel, and a native C# port with no Python or muse-cli at run time.

## What the spike changed

1. **The transport is plain `HttpClient` and `ClientWebSocket`.** No Chrome-shaped TLS, no BouncyCastle TLS, no libcurl-impersonate, no native library. A BouncyCastle hello offering only TLS 1.2 was accepted on every hop, so there is no fingerprint to match. Section D of the approved plan therefore stands as written: no installer, notarization or packaging change.
2. **Protobuf is hand-written, not generated.** `Muse/MuseProto.cs` is nine messages pinned to golden bytes from the reference library. No `Google.Protobuf`, no `Grpc.Tools`, no `protoc` in the build on either runner. The lead approved this in place of the generated route.
3. **A sleeping VM is a normal state, and it looks like `502` on the WebSocket upgrade.** The app needs a wake-and-retry path. The approved plan only had "VM restarting" from `/api/session`.
4. **`hatch_sess` alone is enough.** One cookie value completes the chain. Paste import can be "paste the `hatch_sess` value", and only that value needs storing.
5. **A unary reply is several frames**, and a subscription record can be larger than a frame. Both are handled in one place, the gateway's receive pump.
6. **On Windows a refused upgrade has no status code.** SChannel reports it as a TLS error, where macOS reports 401, 403 or 502. The connect logic therefore never branches on the upgrade's status.
7. **Windows and the mini both complete the chain on plain .NET.** BouncyCastle stays a documented fallback and is not built.
8. **`chat.subscribe` carries `agent.status` and `task.status` records** that muse-cli's notes do not mention. They are the likely source of an orb's working state, but only their idle values have been seen.

Already on the branch: `Muse/MuseNoise.cs`, `Muse/MuseProto.cs`, `Muse/MuseFraming.cs`, 30 unit tests under `tests/UnitTests/Muse/`, `tools/muse-probe`, and `Muse/THIRD-PARTY.md`.

## Shape

```
Settings ──import──► MuseCookieSources ─► MuseCookieStore (hatch_sess, expiry; 0600 / DPAPI)
                                              │
MuseSessions (poll loop, snapshot) ─► MuseLink ─► MuseAuth ─► IMuseHttp   (muse.ai, 3 calls + wake)
        │                                │
        │                                └─► MuseGateway ─► IMuseSocket  (wss, Noise, envelopes)
        ▼
MuseScan ─► SessionStatus entries ─► SessionManager scan ─► orbs
MuseChatSession : IRemoteChatSession ─► ChatPanel
```

Everything lives in `Muse/` at the repository root (the app's default glob compiles it; namespace `Orbweaver`), following the Paperclip arm: a static `MuseSessions` holding a volatile snapshot replaced whole, a pure `StepAsync` that takes its transport and clock as arguments, and a loop around it that is only a `while` and a delay.

## Contracts between A, B and C

These are binding. Engineer A commits them first, as `Muse/MuseContracts.cs`, before anything else, so B and C compile against them from the first hour. A change to one is a message to the other two engineers and the architect, not a silent edit.

```csharp
// ── A owns ─────────────────────────────────────────────────────────────
// One WebSocket binary message in, one out. The whole surface the gateway
// needs from a socket, so a test supplies an in-memory pair.
internal interface IMuseSocket : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct);
    Task<byte[]> ReceiveAsync(CancellationToken ct);      // throws MuseSocketClosedException
}

// Throws MuseUpgradeRefusedException(int? status). The status is for the
// log only: Windows does not supply one, so nothing may branch on it.
internal delegate Task<IMuseSocket> MuseSocketConnector(Uri uri, CancellationToken ct);

internal sealed record MuseRequest(
    string Verb, string Path, byte[]? Body = null,
    MuseService Service = MuseService.Daemon, TimeSpan? Timeout = null);

internal sealed record MuseReply(int Status, IReadOnlyList<MuseHeader> Headers, byte[] Body)
{
    public bool Ok => Status is >= 200 and < 300;
    // The `result` of {ok:true,result:…}; throws MuseGatewayException otherwise.
    public JsonElement Result();
}

internal interface IMuseGateway : IAsyncDisposable
{
    Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct);
    // One parsed ndjson record at a time, until the stream ends or ct fires.
    IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct);
    // Fires once, with the reason, when the connection is finished.
    event Action<Exception?>? Closed;
}

// Pure builders. The only place a path or a body shape is spelled.
internal static class MuseRoutes
{
    static MuseRequest ChatHistory(string? sessionId, int limit);
    static MuseRequest ChatSubscribe(string? sessionId);
    static MuseRequest ChatStream(string? sessionId, string text, string nodeId);
    static MuseRequest SessionsList();
    static MuseRequest TasksList();
    static MuseRequest TasksRuns(int limit, string? jobId);
    static MuseRequest MediaRaw(string reference);        // refuses ".." segments
}

// ── B owns ─────────────────────────────────────────────────────────────
internal interface IMuseHttp
{
    Task<MuseHttpResponse> SendAsync(
        HttpMethod method, string path, string cookieHeader, string? bearer,
        byte[]? jsonBody, CancellationToken ct);
}
internal sealed record MuseHttpResponse(int Status, byte[] Body);

internal sealed record MuseSignIn(string HatchSess, DateTime? ExpiresUtc, string Source, DateTime ImportedUtc);

internal interface IMuseCookieStore
{
    MuseSignIn? Load();                       // null: nothing stored, or unreadable
    MuseSaveOutcome Save(MuseSignIn candidate);   // Saved | RefusedExpired | RefusedEmpty
    void Clear();
}

internal sealed record MuseTicket(string VmId, string HatchToken, DateTime IssuedUtc);
internal enum MuseAuthFailure { None, SignInMissing, SignInExpired, VmUnassigned, Unreachable }

internal interface IMuseAuth
{
    // Cached for 15 minutes; `fresh` bypasses the cache after an upgrade 401/403.
    Task<(MuseTicket? Ticket, MuseAuthFailure Failure)> TicketAsync(bool fresh, CancellationToken ct);
    Task<bool> WakeAsync(string vmId, CancellationToken ct);
}

// ── C owns ─────────────────────────────────────────────────────────────
internal enum MuseLinkState { Off, Connecting, Connected, Waking, SignInExpired, Unreachable }

internal sealed record MuseChat(
    string SessionId, string Title, bool IsPrimary, bool Pinned, bool Archived,
    string State,                      // "idle" | "generating"
    string Snippet, int Unread, DateTime LastActivityUtc);

internal sealed record MuseTask(
    string Id, string Title, bool Enabled, bool IsHeartbeat, string CadenceKind,
    DateTime? NextRunUtc, string? LastRunStatus, string? LastRunSummary, DateTime? LastRunUtc);

internal sealed record MuseSnapshot(
    MuseLinkState Link, string StatusText,
    IReadOnlyList<MuseChat> Chats, IReadOnlyList<MuseTask> Tasks);
```

`MuseLink` is the seam between the three. A writes it, because it is connection management, and it takes B's `IMuseAuth` and A's `MuseSocketConnector`:

```csharp
internal sealed class MuseLink
{
    public MuseLink(IMuseAuth auth, MuseSocketConnector connect, Func<DateTime> utcNow,
                    Func<TimeSpan, CancellationToken, Task> delay);
    // Connected gateway, or why not. Never throws for an expected failure.
    public Task<(IMuseGateway? Gateway, MuseLinkState State)> ConnectAsync(CancellationToken ct);
}
```

Its decision table, each row a unit test with a scripted connector and a scripted `IMuseAuth`. **No row reads the upgrade's status code.** A refused upgrade is classified by asking muse.ai, which answers the same way on every platform:

| What happened | `MuseLink` does | Ends as |
| --- | --- | --- |
| `TicketAsync` fails | maps `MuseAuthFailure` | `SignInExpired`, `Waking` (no VM assigned) or `Unreachable` |
| Upgrade succeeds, handshake completes | returns the gateway | `Connected` |
| Upgrade refused, ticket was cached | `TicketAsync(fresh: true)`; if that fails, as the first row; else retry once | `Connected`, or the next row |
| Upgrade refused, ticket is fresh | the sign-in is good (a fresh ticket was just issued), so the VM is taken to be asleep: one `WakeAsync`, then retry after 5 s, 10 s, 20 s and 40 s | `Connected`, else `Waking` |
| DNS failure, connect timeout, no route | nothing more | `Unreachable` |
| Handshake does not authenticate | logged as a protocol error | `Unreachable` |

One wake per connect attempt, four retries, 75 seconds at most; a measured wake took 5 to 10 seconds. If all four fail the state stays `Waking` and the poll loop tries a whole new connect on its next 30-second round, with a new wake. A failure that persists for ten minutes of rounds is shown as `Unreachable` ("Muse is not answering"), so a VM that will not wake does not say "waking" forever. `Waking` is never drawn as an error: the orb keeps its place and says "Muse waking".

## Engineer A: transport

Files: `Muse/MuseContracts.cs` (first), `Muse/MuseGateway.cs`, `Muse/MuseRoutes.cs`, `Muse/MuseLink.cs`, `Muse/MuseWebSocket.cs`.

**`MuseGateway`** takes a connected `IMuseSocket` and runs the handshake in a static `OpenAsync(IMuseSocket, CancellationToken)`: write message 1 with an empty payload, read message 2 and discard its payload (today a 36-byte protobuf repeating the server's static key; accept any length, empty included), write message 3 empty, `Split()`.

- **Exactly one receive pump.** A single task loops `ReceiveAsync → Receive.Decrypt → MuseTransportFrame.Decode → MuseChunkAssembler.Offer → MuseEnvelope.DecodeResponse → MuseServiceFrame.Decode` and routes the frame by `stream_id` to that stream's `Channel<MuseServiceFrame>`. Nothing else ever calls `ReceiveAsync` or `Decrypt`. This is the structural form of muse-cli's "one frame consumer" rule, and it is what lets a subscription and a unary call share a connection.
- **Sends are serialised** by one `SemaphoreSlim` held across encrypt and socket write together, because the Noise nonce is a counter and the ciphertexts must reach the wire in nonce order.
- **Stream ids** start at 1 and increment under the send lock. A frame for an unknown stream id is dropped and counted.
- **`RequestAsync`** collects the `ApplicationResponse` and every `BodyChunk` up to `end_body`, and returns a `MuseReply` whatever the status. A `Reset` frame throws `MuseGatewayException` with the code and reason. A timeout (the request's own, default 30 s) removes the stream and throws `TimeoutException`. A body larger than 64 MiB is refused.
- **`SubscribeAsync`** buffers body bytes across frames, yields one `JsonElement` per complete line, skips blank lines and lines that do not parse (counted, logged without their content), and ends when `end_body` arrives, the stream is reset, or the token fires. On cancellation it removes the stream; whether the server needs telling is unknown, so nothing is sent.
- **Outbound size.** A request whose encoded transport frame exceeds `MuseNoiseCipher.MaxPlaintextLength` throws `ArgumentException`. Splitting an outbound request into chunks is not implemented: nobody has seen the server accept one, and a chat message never comes near the limit.
- **Close.** When the pump ends for any reason, every waiting stream is completed with that reason and `Closed` fires once.

**`MuseRoutes`** is pure. GET params go in the query, with repeated keys for lists and `Uri.EscapeDataString` on values. Non-GET sends the params object as the JSON body. `MediaRaw` accepts a `sandbox://workspace/…` path, an `https://…/media/raw/…` URL or a bare path, percent-decodes, refuses an empty path or any `..` segment, and returns `/media/raw/<escaped>`.

**`MuseWebSocket`** is the only file that touches `ClientWebSocket`: a connector taking the gateway base URI (`wss://hatch.metaaivm.com`, overridable for tests), building `/v1/noise?vm_id=…&auth_token=…`, sending `Origin: https://muse.ai` and the Chrome `User-Agent` (neither is required today; they cost nothing and match the web client), and mapping a refused upgrade to `MuseUpgradeRefusedException`, with the status when the platform supplies one. A `WebSocketException` at connect whose inner exception is not a `SocketException` counts as refused (that is the Windows shape); one whose inner exception is a `SocketException` is a network failure. `ReceiveAsync` joins fragments until `EndOfMessage` and refuses a message over 1 MiB. **The URI carries the token, so no exception message, log line or `ToString` may include it**; a test asserts that on every failure path.

**First live measurement, before building on it:** whether one connection carries a subscription and unary requests at once. `MuseGateway` is designed for it, and muse-cli never does it. Add a `concurrent` mode to `tools/muse-probe` (open `chat.subscribe`, then issue `GET /api/session/list` three times on the same connection) and record the answer in `docs/muse-findings.md`. If the server refuses or misroutes, C uses two connections, one for the subscription and one for requests, and nothing in the contracts changes.

**Tests (A).**

- *Unit* (`tests/UnitTests/Muse/`): `MuseGatewayTests` over `FakeMuseSocket`, an in-memory pair whose far end runs `MuseNoiseHandshake` as responder, so every test crosses a real handshake and real encryption. Cases: unary 200 in one frame; unary as response + two body chunks; a 404 with a body; a reset; a timeout; two interleaved streams; a reply split across three transport chunks with another reply interleaved; an unknown stream id dropped; subscription records split mid-line across chunks, a 56 KB record, a blank line, an unparseable line, `end_body`, cancellation; socket closed mid-request completes every waiter; `Closed` fires once; an over-long outbound request; a tampered message 2. `MuseRoutesTests` for every builder, including repeated keys, escaping and each refused media path. `MuseLinkTests` for every row of the table above with a fake delay, asserting the wake backoff sequence exactly, that exactly one wake is sent per attempt, and that a refusal with a status and one without take the same path.
- *Integration* (`tests/IntegrationTests/Muse/`): `MuseLoopbackGateway`, a `TcpListener` on 127.0.0.1 that does the RFC 6455 upgrade by hand and hands the stream to `WebSocket.CreateFromStream(isServer: true)`, then runs the Noise responder and a scripted set of routes. It can also answer the upgrade with a chosen status. `MuseWebSocketTests` drives the real `MuseWebSocket` and `MuseGateway` against it: a full request, a subscription, a fragmented WebSocket message, 401, 403, 502, a server that drops the TCP connection in place of answering the upgrade (the nearest a loopback gets to the Windows shape), a server that closes during the handshake, and the no-token-in-messages assertion.

## Engineer B: auth and sign-in import

Files: `Muse/MuseCookies.cs`, `Muse/MuseCookieStore.cs`, `Muse/MuseAuth.cs`, `Muse/MuseHttp.cs`, `Muse/MuseCookieSources.cs`.

**`MuseCookies` (pure parsing).** `Parse(string text, DateTime utcNow) → MuseSignIn?`, accepting:

1. A Netscape jar: tab-separated rows of seven or more columns; strip a leading `#HttpOnly_` before deciding a line is a comment; keep host `muse.ai` or `.muse.ai` only; take `hatch_sess` and its expiry column (seconds since 1970; 0 means session cookie, stored as null).
2. JSON: `{"cookies": {name: value}}` or a flat `{name: value}`.
3. A cookie line: `a=b; c=d`, with or without a leading `Cookie:`.
4. **A bare value**: one token with no `=` and no whitespace, at least 100 characters. This is the "copy the value out of developer tools" case, which the single-cookie measurement makes sufficient.

Only `hatch_sess` is kept. Nothing else in the jar is stored, logged or sent. Formats 2 to 4 carry no expiry, so `ExpiresUtc` is null and the UI says "expiry unknown".

**`MuseCookieStore`.** `muse-signin.json` in `OrbweaverSettings.Directory`. On macOS and elsewhere, the JSON is written with `OwnerOnlyFile` (0600 from the first byte, replaced by rename). On Windows the value is wrapped with DPAPI (`ProtectedData`, `CurrentUser`, its own entropy string) before it is written. **Not the macOS Keychain**: a Keychain item is re-prompted for after every upgrade, on a menu-bar app with nowhere to show the prompt, which is the CB-301 freeze. The platform choice sits behind an `IMuseSecretWrap` so both arms are testable on both runners (the DPAPI one skips off Windows).

`Save` refuses an empty value and refuses a candidate whose `ExpiresUtc` is in the past, **and never replaces a stored sign-in that still works with one that fails**: the import flow (below) proves a candidate with one `auth/check` before calling `Save`.

**`MuseHttp`** is the only file that touches `HttpClient`: one shared `SocketsHttpHandler` (`UseCookies = false`, no redirects), base `https://muse.ai` overridable for tests, and every request carrying the Chrome `User-Agent`, `Origin`, `Referer`, `Accept`, and the three `Sec-Fetch-*` headers. A POST without `Sec-Fetch-*` is a measured 403, so these are not optional. 20 s timeout.

**`MuseAuth`** implements `IMuseAuth` over `IMuseHttp` and `IMuseCookieStore`:

- `POST /api/auth/check` (empty body) → `access_token`. 401 or 403 → `SignInExpired`.
- `GET /api/session` → `vm_id`. 200 without `vm_id` → `VmUnassigned` (documented by muse-cli, never seen here). 401 → `SignInExpired`.
- `POST /api/hatch/token` with `{vmAddress: "wss://<vm>.metaaivm.com/", vmName: <vm>}` and the bearer → `token`.
- `POST /api/hatch/vm/wake` with `{vm_id, retry_count: 0}`.
- The ticket is cached in memory for 15 minutes, keyed to the stored sign-in, and dropped on `fresh: true`, on `Clear`, and on `Save`. Tokens are never written to disk.
- Transport exceptions and 5xx map to `Unreachable`. Nothing here throws for an expected failure.

**`MuseCookieSources` (browser import, best-effort).** Every source runs only when the user clicks it in Settings. **Nothing reads a browser store or the Keychain at startup or on a timer.**

| Source | macOS | Windows |
| --- | --- | --- |
| Paste (value, line, or jar text) | yes | yes |
| Cookies file (`cookies.txt`, JSON) | yes | yes |
| Firefox `cookies.sqlite` | yes | yes |
| Chromium family (Edge, Chrome, Brave, Arc) | yes, via Keychain "Safe Storage" | no: app-bound encryption |

- **Firefox**: `<profiles>/*/cookies.sqlite`, table `moz_cookies`, plain `value`, host `muse.ai`/`.muse.ai`, `originAttributes = ''`; `expiry` in milliseconds when it exceeds 10^11, else seconds; newest unexpired `hatch_sess` across profiles wins.
- **Chromium on macOS**: copy the database with its `-wal` and `-journal` to a temp directory first; `v10` values are AES-128-CBC with key PBKDF2-HMAC-SHA1(Safe Storage password, `saltysalt`, 1003 rounds, 16 bytes) and an IV of sixteen spaces; strip a leading SHA-256(host_key) when the database `meta.version` is 24 or more and the prefix matches. The Keychain read is `/usr/bin/security find-generic-password -w -s "<Browser> Safe Storage"` as a subprocess, **off the UI thread, with a 60 s timeout**, behind an `IMuseKeychain` seam. The UI says "macOS will ask to allow access. Click Allow" before it starts, and "No answer from the Keychain" if it times out.
- **SQLite without a new package.** The app references no SQLite library, and adding `Microsoft.Data.Sqlite` means a native `e_sqlite3` in both installers and through notarization. Instead `Muse/MuseSqliteReader.cs` is a read-only reader for exactly what is needed: the 100-byte header, table b-tree interior and leaf pages, overflow pages, and record decoding, enough to walk `sqlite_master` and one table. If the copied database has a non-empty `-wal`, the reader **reports "close the browser and try again"** and does not attempt to replay the log. This is the largest single piece of B's work; its fixtures are real databases generated by the `sqlite3` CLI and checked in.
- **A logged-in browser may simply not have the cookie on disk.** The lead measured exactly that on the everyday Edge profile. So "no `hatch_sess` found in Edge" is an expected result with its own message, which points at paste: "Edge had no Muse sign-in on disk. Open muse.ai, press F12, Application, Cookies, copy the value of `hatch_sess`, and paste it here."

**Import flow** (`MuseImport.RunAsync`, pure over seams): obtain a candidate from the chosen source → `auth/check` with it → on 200 `Save` and report "Signed in"; on 401/403 keep whatever was stored and report "That sign-in was not accepted"; on a network failure keep whatever was stored and report "Could not reach muse.ai".

**Tests (B).**

- *Unit*: `MuseCookiesTests` (each format; `#HttpOnly_`; wrong host; a `datr=` substring inside another value; session cookie; bare value threshold; garbage). `MuseAuthTests` over `FakeMuseHttp` (each call's exact method, path, headers and body; every failure mapping; cache hit, expiry at 15 minutes with an injected clock, `fresh`, drop on save and clear; missing `vm_id`). `MuseSqliteReaderTests` against checked-in fixtures (a table spanning interior pages, an overflowing value, an empty table, a truncated file, a non-SQLite file, a WAL present). `MuseChromiumCookieTests` with a fixture key (v10 decrypt, the version-24 host prefix present, absent and mismatched, bad padding, a non-`v10` value). `MuseFirefoxCookieTests` (ms and s expiry, container rows skipped, newest wins). `MuseImportTests` for every row of the flow, including "a failing candidate never replaces a working sign-in".
- *Integration*: `MuseCookieStoreTests` round-trips through a real file, asserts mode 0600 on Unix and that the file does not contain the value in clear on Windows; an unreadable or corrupt file loads as null. `MuseHttpTests` drives the real `MuseHttp` against `tests/Shared/LoopbackHttp.cs` and asserts the headers on the wire and the timeout. `MuseKeychainTests` runs the subprocess seam against a stub script for success, non-zero exit and timeout; the real `security` call is the one excluded line, named in the PR body.

## Engineer C: sessions, orbs, chat and settings

Files: `Muse/MuseSessions.cs`, `Muse/MuseScan.cs`, `Muse/MuseLiveState.cs`, `Muse/MuseHistory.cs`, `Muse/MuseChatSession.cs`, `Muse/MuseTaskRunsSession.cs`, `SettingsWindow.Muse.cs`, and edits to `SessionManager.cs`, `OrbweaverSettings.cs`, `CliMark.cs`, `SettingsWindow.cs`, `README.md`.

**Settings** (`OrbweaverSettings`, JSON keys in camelCase beside the OpenClaw ones; all four round-trip and survive unknown keys):

| Key | Default | Meaning |
| --- | --- | --- |
| `museEnabled` | false | Master switch. Off means no loop, no socket, no request. |
| `museReplyEnabled` | false | Allows sending from the chat panel. Off, the panel is read-only. Same split as `openclawReplyEnabled`. |
| `museSideChats` | true | Side chats as their own orbs. |
| `museCronMode` | `WithChats` | Where task orbs sit, as `openclawCronMode`. |
| `museNodeId` | "" | The 16-hex id `chat.stream` wants, generated on first send and kept. |

**`MuseSessions`** (shaped on `PaperclipSessions`): `Snapshot()`, `Changed`, `ConfigSource`, `PollNow()`, and `StepAsync(MuseLink link, PollState st, DateTime now, CancellationToken ct)`. One step: ensure a gateway (through `MuseLink`), `SessionsList`, `TasksList`, `TasksRuns(40, null)`, fold in `MuseLiveState`, publish a `MuseSnapshot`. Poll every 5 s while connected and 30 s otherwise. A step that gets `SignInExpired` stops polling until the stored sign-in changes; it does not retry a dead cookie every five seconds. On `Closed` the next step reconnects.

**`MuseLiveState`** is a pure reducer over `chat.subscribe` records: `Apply(JsonElement record) → changed?`, holding per-session working state. A background task owns the subscription and calls `PollNow()` when the reducer reports a change. Mapping, with its confidence:

| Record | Effect | Basis |
| --- | --- | --- |
| `delta.text_append` | main chat → generating | muse-cli notes |
| `delta.message_done` | main chat → idle | muse-cli notes |
| `sessions.updated` | refresh the session list now | muse-cli notes |
| `agent.status`, `task.status` | per `session_id`: generating while the status is a working one | **record shape measured; working values not yet seen** |
| anything else | ignored | |

**Gate for C, before the reducer is finalised:** capture a real exchange with `muse-probe watch 60` while a message is sent, and write the observed `agent.status` / `task.status` / `delta.*` sequence into `docs/muse-findings.md`. That requires one real message into Warren's Muse chat, which is visible on his account and his phone. **The lead clears that send first; no engineer or QA agent sends one on their own.** Until then the reducer treats `online` and `pending_init` as idle and unknown values as idle, so the worst case is an orb that does not animate, never one stuck generating. A generating state with no record for 120 s falls back to idle.

**`MuseScan`** (pure): `Entries(MuseSnapshot, settings, now) → IEnumerable<(string SessionId, SessionStatus)>`.

| Orb | Session id | Rule |
| --- | --- | --- |
| Main chat | `muse:<session_id>` | The `is_primary` session. `KeptRegardlessOfAge = true`. Title "Muse" unless the session has its own. |
| Side chat | `muse:<session_id>` | `is_thread`, not archived, `museSideChats` on. Pinned ones are `KeptRegardlessOfAge`; the rest carry `LastActivity = updated_at_ms` and let the user's existing "Keep orbs for" setting decide, exactly as OpenClaw sessions do. `Lead` is the main chat's id, so the team arrows draw. |
| Task | `muse:task:<id>` | `enabled` schedules only. `Kind = SessionKind.Cron`; `Heartbeat = true` when `is_heartbeat`. Hover lines: cadence, next run, last run's status and summary. |

All carry `Source = SessionSource.Muse`. When the link is `SignInExpired`, the main-chat orb stays, dimmed, with hover "Muse sign-in expired. Re-import in Settings", and the others go. When `Waking`, the main orb's hover says "Waking your Muse…". `SessionManager` gets one block beside the Paperclip one (`found.AddRange(_museScan.Entries(…))`) and nothing else in the scan changes.

**`MuseChatSession : IRemoteChatSession, IRemoteChatBacklog, IRemoteChatReadOnly`**, dispatched from `SessionManager.RemoteChatFor` on `status.Source == SessionSource.Muse`, cached per session id like the Paperclip panels.

- *History* through pure `MuseHistory.Turns(JsonElement chatEvents)`: `message.user` and `message.assistant` become turns from `display_text` (falling back to `payload.content`), sorted by `seq`, de-duplicated by `message_id`, with U+2066–U+2069 stripped. `delta.presentation` events render their `fallback_text`; images and files download through `MediaRaw` into the app's cache directory (20 MiB cap, a file name derived from a hash and never from the server's path) and attach as a picture or a file link. `html` is shown as its `fallback_text` and **never rendered**. Widgets show `fallback_text`, read-only.
- *Backlog*: `LoadOlderAsync` raises `limit` in steps of 50 while `has_more`.
- *Send* (only with `museReplyEnabled`): read the newest `seq`; if that read fails, send nothing and return a failed outcome. `ChatStream`, then poll `ChatHistory` every 2 s for events with a higher `seq`, up to 120 s, extending 20 s after each new event. The reply is the assistant event with an empty `reply_to_message_id`; other new events are shown as turns but do not end the wait.
- *State*: `Working` from send until the reply or the timeout; otherwise from `MuseLiveState`.
- Not implemented in v1, and so those interfaces are simply not on the class: image attach, interrupt, slash commands, approvals.

**`MuseTaskRunsSession`** is a read-only panel for a task orb: the last 20 runs from `TasksRuns(20, jobId)` as turns (when, status, `result_summary` or `error_text`).

**Branding.** `CliMark.Muse` (a glyph and colour of its own; check the pick against the existing four at 72 px in a screenshot) and its arm in `CliMark.For(SessionSource)`.

**Settings UI** (`SettingsWindow.Muse.cs`, a `MuseRows()` partial like `PaperclipRows()`, grouped as "Muse agent" after Paperclip):

- **Show my Muse agent** toggle.
- A status line from the snapshot and the store: "Not signed in" / "Signed in. Sign-in expires in 23 days" (amber at 3 days or fewer) / "Sign-in expiry unknown" / "Muse sign-in expired. Re-import below" / "Waking your Muse…" / "Could not reach muse.ai".
- **Import sign-in from…**: Paste, Cookies file, Firefox, and on macOS Edge, Chrome, Brave, Arc. The outcome of an import is written into the same status line.
- **Allow replying from Orbweaver**, **Show side chats as orbs**, and the cron-mode picker.
- **Sign out**: clears the store, drops the ticket, closes the gateway.
- One sentence of plain disclosure: "Uses your muse.ai browser sign-in to talk to your own Muse. It is stored on this machine only and lasts about 30 days."

**Tests (C).**

- *Unit*: `MuseScanTests` (each orb rule; archived; side chats off; a disabled task; heartbeat; expired and waking presentations; empty snapshot). `MuseLiveStateTests` (each record; unknown values; the 120 s fallback with an injected clock; a record for a session not in the list). `MuseHistoryTests` over **fixtures captured from the real account and scrubbed** (order, de-duplication, isolates, each presentation kind, a user upload, a widget, an event with no text, reply versus push). `MuseSessionsTests` over a fake `IMuseGateway` (a full step; each link state; no polling after `SignInExpired` until the store changes; reconnect after `Closed`; **zero calls on any seam while `museEnabled` is false**). `MuseChatSessionTests` and `MuseTaskRunsSessionTests` over the same fake (history load, backlog, send happy path, baseline read fails so nothing is sent, timeout, a push arriving before the reply, read-only when replies are off, media download refused over the cap).
- *Integration*: `MuseSettingsTests` (the five keys round-trip through a real file with unknown keys preserved). `MuseEndToEndTests`: real `MuseSessions` + `MuseLink` + `MuseAuth` + `MuseGateway` against `MuseLoopbackGateway` and `LoopbackHttp`, covering connect, list, a subscription record changing an orb's state, and a 502 followed by a wake.
- *UI* (`tests/UiTests/Muse/`, in `[Collection("Settings")]`): `MuseSettingsRowsTests` (each status line; each import outcome through a fake importer; the Chromium entries absent on Windows via an injected platform flag; Sign out). `MuseOrbTests` (`OrbWindow.UpdateFrom` with a Muse status: badge, dimmed when expired, cron badge for a task). `MuseChatPanelTests` (`ChatPanel` over a Muse-flavoured `FakeChatSession`: turns, an image turn, the read-only composer, a send).
- *Screenshots* (`tests/UiScreenshots/`): `MuseOrbScreenshots` (main, side chat, task, expired), `MuseChatScreenshots` (a conversation with an image and a fallback-text card; read-only), `MuseSettingsScreenshots` (not signed in; signed in with expiry; expired).

## Staffing: two engineers, with a third only for browser import

The split in the approved plan assumed a transport engineer with TLS work to do. There is none now. What is left of "transport" is three files (`MuseGateway`, `MuseRoutes`, `MuseLink`) on top of code that already exists and is tested, and the HTTP half of auth is four requests. Neither is a person's worth of work on its own, and both are the same kind of work.

| Engineer | Owns | Size |
| --- | --- | --- |
| **1: connection and sign-in** (A, plus B's core) | `MuseContracts`, `MuseGateway`, `MuseRoutes`, `MuseLink`, `MuseWebSocket`, `MuseHttp`, `MuseAuth`, `MuseCookies`, `MuseCookieStore`, `MuseImport` for paste and file | the smaller half |
| **2: orbs, chat and settings** (C) | everything under "Engineer C" | the larger half: it touches `SessionManager`, the settings model, the Settings window, the chat panel and all the UI and screenshot suites |
| **3, optional: browser import** (the rest of B) | `MuseSqliteReader`, the Chromium and Firefox sources, `IMuseKeychain` | self-contained; about as much code as Engineer 1's whole share, most of it the SQLite reader |

Engineer 3's work depends only on `MuseSignIn` and plugs into `MuseImport` as two more sources. It can start on day one, start late, or ship in a follow-up commit on the same ticket without holding anything up, because paste and file import already make the feature complete on both operating systems, and the one browser profile measured so far did not have the cookie on disk anyway. If the lead staffs two engineers, Engineer 1 picks it up after `MuseLink` is live. The sections above keep their A, B and C headings because that is how the contracts are owned.

## Order of work

1. **Engineer 1**: `MuseContracts.cs`, pushed within the first hour. **QA**: `FakeMuseSocket` and `MuseLoopbackGateway` in parallel, since both engineers and QA need them.
2. In parallel: **Engineer 1** gateway, routes, then cookies, store, HTTP, auth and link, then paste and file import end to end; **Engineer 2** settings keys, scan, history and the Settings rows against fakes.
3. **Engineer 1** runs the `concurrent` measurement and, with the lead's go, leaves a connection open across a VM sleep to see what a long-lived socket does. **Engineer 2** wires `MuseSessions` to the real `MuseLink` and gets a first orb from the real account, read-only.
4. The lead clears one real send. **Engineer 2** captures the live sequence, finalises `MuseLiveState`, and enables send behind `museReplyEnabled`.
5. Browser import (Engineer 3, or Engineer 1), README section, both rids' screenshots, coverage on added lines, installs.

Paste and file import land before browser import on purpose: with paste alone the feature works on both operating systems, so the browser sources can slip without blocking anything.

## QA matrix

QA runs from the first slice, owns the two fakes, and is the only role that runs full suites (per the team's standing load rule). Engineers run targeted classes: `--filter` for `tests/UnitTests` and `tests/IntegrationTests`, `--filter-class` for `tests/UiTests` and `tests/UiScreenshots`.

**Automated gates, each run:** `dotnet test tests/Tests.sln`; `dotnet test tests/UiTests -c Release` with CB-119's guard at the floor `ci.yml` sets; the three console suites; `./tools/coverage.sh --base origin/develop` showing `merged 4` and 100% of added lines, with every exclusion named.

**Expected exclusions, to be named in the PR body and nothing else:** the `ClientWebSocket` construction in `MuseWebSocket` if the loopback cannot reach it (it should), the real `security` subprocess launch, and the DPAPI arm on the macOS runner (covered on the Windows leg).

**Real-account checks.** Each is recorded per machine as confirmed or not run.

| # | Check | MacBook | Windows | Mini |
| --- | --- | --- | --- | --- |
| 1 | Import by paste of the bare `hatch_sess` value → "Signed in", main orb appears | ✔ | ✔ | ✔ |
| 2 | Import from a `cookies.txt` | ✔ | ✔ | ✔ |
| 3 | Import from Firefox | ✔ | ✔ | n/a |
| 4 | Import from Edge: either succeeds, or reports "no sign-in on disk" and points at paste; one Keychain prompt, no freeze | ✔ | absent from the menu | n/a |
| 5 | Side chats appear as orbs with arrows to the main orb; an archived one does not | ✔ | ✔ | |
| 6 | Enabled tasks appear in the cron shape; the heartbeat one in the heartbeat shape; hover shows next and last run | ✔ | ✔ | |
| 7 | Chat panel shows history; "load older" works | ✔ | ✔ | |
| 8 | A message sent from the phone turns the main orb generating then idle (after the lead clears the send) | ✔ | | |
| 9 | A send from the panel gets the agent's reply, not an older message or a push | ✔ | ✔ | |
| 10 | An image the agent generates renders in the panel | ✔ | | |
| 11 | VM asleep: orb says "Waking…", recovers without a restart | ✔ | | ✔ |
| 12 | Runs under launchd with no window session and **no Keychain prompt anywhere** | | | ✔ |
| 13 | Survives sleep/wake of the machine and a dropped network: reconnects, no duplicate orbs | ✔ | ✔ | |
| 14 | An app upgrade keeps the sign-in (no re-import, no prompt) | ✔ | ✔ | ✔ |

**Negatives.**

| # | Check | Expect |
| --- | --- | --- |
| N1 | Stored `hatch_sess` corrupted by one character | "Muse sign-in expired. Re-import"; polling stops; no crash loop; CPU idle |
| N2 | Import of a bad value while a good one is stored | Refused; the good one still works |
| N3 | `museEnabled` off | No connection to `muse.ai` or `hatch.metaaivm.com` over five minutes, read off the process's sockets, with an enabled run alongside as the control that the instrument can see one |
| N4 | `museReplyEnabled` off | Composer read-only; no `chat.stream` on the fake |
| N5 | Network unplugged mid-subscription | "Could not reach muse.ai", then recovery |
| N6 | Log and settings files after a full session | No cookie, token, VM id or `auth_token=`; checked by searching for the actual values, read out of the store in the test and never printed |
| N7 | Sign out | Store file gone; orbs gone; next poll makes no request |

**Hygiene, on every commit and the PR body:** per-commit audit over `origin/develop..HEAD` (code and messages) for the cookie value, any token and the VM id; fixtures scrubbed of message text, ids and names; `tools/check-brand.py`.

## Risks and things deliberately not done

- **These are unversioned internal APIs behind a browser sign-in.** They can change or be closed without notice, and the measurements are one account on one day. The failure mode is designed to be quiet: unknown fields and events are ignored, a shape that does not parse is "Could not read Muse's reply" in the status line, and nothing loops. The README section says plainly that this uses the web app's own sign-in and may stop working.
- **One network.** The chain passes on the MacBook, the mini and the Windows PC on plain .NET, but all three share an egress address. If the platform TLS is ever refused somewhere, the fallback is a BouncyCastle connector behind `MuseSocketConnector` and `IMuseHttp`: it passed on all three machines, sends the same bytes on every OS, reads the upgrade's status itself, and needs no change to any contract. It is documented here and not built.
- **Whether an open subscription holds the VM awake is unknown**, and it decides whether Orbweaver should keep a socket open at all or connect per poll. Step 3 measures it. If a subscription does hold the VM up, the default becomes: subscribe only while a Muse chat panel is open, and poll on a slower timer otherwise.
- **Thirty-day expiry is a fact of the product.** The status line counts down and the orb says when it has lapsed. No automatic refresh is attempted: it would mean reading a browser store unprompted.
- **Chromium import on Windows is out.** App-bound encryption has no supported way in. Windows has paste, file and Firefox.
- **The WAL is not replayed.** A browser that is running may have the newest cookie only in its log; the reader says to close the browser.
- **Not in v1:** image attach, interrupting a reply, answering quick-reply widgets, approvals, starting, renaming or pinning a chat from Orbweaver, the feed, mail, voice, the other 390 routes.
- **Sending is the one thing that acts on the user's account**, so it sits behind its own switch, off by default, and no test, probe or agent sends without the lead's go.
