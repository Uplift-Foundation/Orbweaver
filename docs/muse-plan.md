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
8. **Orbweaver can sign in by itself.** muse.ai's email-code flow completes over plain HTTP in three requests and returns a 30-day `hatch_sess`. By the lead's rule this becomes the primary sign-in on both operating systems, and **reading browser cookie databases is dropped from v1**: no SQLite reader, no Chromium decryption, no Keychain read, no Firefox source. Paste and file import stay as the fallback.
9. **`chat.subscribe` carries `agent.status` and `task.status` records** that muse-cli's notes do not mention. They are the likely source of an orb's working state, but only their idle values have been seen.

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

**`MuseWebSocket`** is the only file that touches `ClientWebSocket`: a connector taking the gateway base URI (`wss://hatch.metaaivm.com`, overridable for tests), building `/v1/noise?vm_id=…&auth_token=…`, sending `Origin: https://muse.ai` and the Chrome `User-Agent` (neither is required today; they cost nothing and match the web client), and mapping a refused upgrade to `MuseUpgradeRefusedException`, with the status when the platform supplies one. **Refused versus never reached (corrected 2026-11-28, after the loopback).** The first version of this rule looked only at the `WebSocketException`'s own inner exception. That is wrong on macOS, where a dead port arrives as `WebSocketException` → `HttpRequestException` → `SocketException`; the first-level check called it a refused upgrade, and `MuseLink` would have woken a VM that was never asleep. The rule is now: walk the **whole** inner-exception chain, and count the failure as *never reached* only when it contains a `SocketException` whose `SocketErrorCode` says the connection never got to a server: `HostNotFound`, `TryAgain`, `NoData`, `ConnectionRefused`, `NetworkUnreachable`, `NetworkDown`, `HostUnreachable`, `AddressNotAvailable` or `TimedOut`. **Everything else is a refusal**, including a `ConnectionReset` or `ConnectionAborted` after the connection opened, and the measured Windows shape (`WebSocketException` wrapping `Win32Exception` from SChannel, with no `SocketException` anywhere). The asymmetry is deliberate. Mistaking a refusal for an unreachable network means a sleeping VM is never woken, which is the failure this feature most has to avoid. Mistaking an unreachable network for a refusal costs one fresh ticket and one wake, and waking an awake VM is measured as harmless (see the findings). So the classifier errs toward refusal. **What a 502 from a sleeping VM looks like through SChannel has not been measured** (the VM was awake for the whole Windows run). If it arrives as a reset, only the error-code filter keeps it on the refusal side. That is why the filter is required, not optional, and why QA check 11 has to be run on Windows as well as on the mini. The connect has its own timeout (20 s, linked to the caller's token); expiry is a `TimeoutException` and counts as never reached. The Noise handshake after the upgrade needs a timeout of its own in `MuseLink` (15 s), because the caller's token is the poll loop's and never fires. `ReceiveAsync` joins fragments until `EndOfMessage` and refuses a message over 1 MiB. **The URI carries the token, so no exception message, log line or `ToString` may include it**; a test asserts that on every failure path.

**First live measurement, before building on it:** whether one connection carries a subscription and unary requests at once. `MuseGateway` is designed for it, and muse-cli never does it. Add a `concurrent` mode to `tools/muse-probe` (open `chat.subscribe`, then issue `GET /api/session/list` three times on the same connection) and record the answer in `docs/muse-findings.md`. If the server refuses or misroutes, C uses two connections, one for the subscription and one for requests, and nothing in the contracts changes.

**Tests (A).**

- *Unit* (`tests/UnitTests/Muse/`): `MuseGatewayTests` over `FakeMuseSocket`, an in-memory pair whose far end runs `MuseNoiseHandshake` as responder, so every test crosses a real handshake and real encryption. Cases: unary 200 in one frame; unary as response + two body chunks; a 404 with a body; a reset; a timeout; two interleaved streams; a reply split across three transport chunks with another reply interleaved; an unknown stream id dropped; subscription records split mid-line across chunks, a 56 KB record, a blank line, an unparseable line, `end_body`, cancellation; socket closed mid-request completes every waiter; `Closed` fires once; an over-long outbound request; a tampered message 2. `MuseRoutesTests` for every builder, including repeated keys, escaping and each refused media path. `MuseLinkTests` for every row of the table above with a fake delay, asserting the wake backoff sequence exactly, that exactly one wake is sent per attempt, and that a refusal with a status and one without take the same path.
- *Integration* (`tests/IntegrationTests/Muse/`): `MuseLoopbackGateway`, a `TcpListener` on 127.0.0.1 that does the RFC 6455 upgrade by hand and hands the stream to `WebSocket.CreateFromStream(isServer: true)`, then runs the Noise responder and a scripted set of routes. It can also answer the upgrade with a chosen status. `MuseWebSocketTests` drives the real `MuseWebSocket` and `MuseGateway` against it: a full request, a subscription, a fragmented WebSocket message, 401, 403, 502, a server that drops the TCP connection in place of answering the upgrade (the nearest a loopback gets to the Windows shape), a server that closes during the handshake, and the no-token-in-messages assertion.

## Engineer B: auth and sign-in import

Files: `Muse/MuseCookies.cs`, `Muse/MuseCookieStore.cs`, `Muse/MuseAuth.cs`, `Muse/MuseHttp.cs`, `Muse/MuseSignInFlow.cs`, `Muse/MuseImport.cs`.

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

**`MuseSignInFlow` (native sign-in, the primary path).** `Muse/MuseSignInFlow.cs`, pure over `IMuseHttp`, holding the flow's own cookies and CSRF token in memory for the life of one attempt and never writing them anywhere.

```csharp
internal enum MuseSignInResult
{
    CodeSent, SignedIn, WrongCode, NeedsBrowser, RegionNotSupported, NoMuseAccount, TooManyAttempts, Unreachable
}

internal sealed class MuseSignInFlow
{
    public MuseSignInFlow(IMuseHttp http, Func<DateTime> utcNow);
    // restart (and start, when flow_state is "new"), then send-otp.
    public Task<MuseSignInResult> RequestCodeAsync(string emailOrPhone, CancellationToken ct);
    public Task<MuseSignInResult> ResendAsync(CancellationToken ct);
    // confirm-otp with remember_device: true. On SignedIn, SignIn is set.
    public Task<MuseSignInResult> ConfirmAsync(string code, CancellationToken ct);
    public MuseSignIn? SignIn { get; }      // hatch_sess and now + Max-Age
    public string? Detail { get; }          // the server's own `detail`, for the status line
}
```

For this `IMuseHttp` grows two things, and nothing else in the contracts moves: `SendAsync` takes optional extra headers (`X-Hatch-CSRF-Token`, `X-Hatch-Waterfall-Id`), and `MuseHttpResponse` carries the response's `Set-Cookie` values, from which the flow keeps the `hatch_native_auth_*` cookies between steps and reads `hatch_sess` and its `Max-Age` at the end. The measured requests and replies are in `docs/muse-findings.md`, "Signing in without a browser".

- The waterfall id is one fresh UUID per attempt. The region is the two-letter region of the current culture when it has one, and omitted otherwise, as the web client does.
- **The reply to `confirm-otp` carries a Meta access token in its body. It is not parsed into anything, not stored and not logged.** Only `Set-Cookie` is read from that response. A test asserts no log line or exception from the flow contains the token, the code, the CSRF token or the cookie.
- `NeedsBrowser` covers every branch that was read in the bundle and not run: a 403 `checkpointRequired`, `two_factor_required`, `completion_required`, `reactivation_required`, `linking_disclosure_required`, `registration_blocked`, and any unknown `flow_state`. The Settings row then says "Muse needs you to finish signing in in a browser. Sign in at muse.ai, then paste your sign-in below", and paste takes over. Orbweaver never opens a checkpoint URL itself and never asks for a password.
- A non-2xx with a problem object maps by `type` where it is one of the known words and otherwise to `WrongCode` on `confirm-otp` (with the server's `detail` shown), `Unreachable` on 5xx, and `TooManyAttempts` on 429.
- The sign-in it produces goes through the same `MuseImport` proof as any other source: one `auth/check`, then `Save`.

**Fallback sources.** Paste and a cookies file, on both operating systems, exactly as specified under `MuseCookies`. They are what a user with two-factor or a checkpoint uses, and what the mini uses if nobody wants to type a code over Screen Sharing. **No browser cookie database is read in v1.** If native sign-in later stops working, the design for that (a read-only SQLite reader, Chromium `v10` decryption on macOS, Firefox's plain store) is in this file's history at 1d9f89b66 and in the findings' Assumed section.

**Import flow** (`MuseImport.RunAsync`, pure over seams): obtain a candidate from the chosen source → `auth/check` with it → on 200 `Save` and report "Signed in"; on 401/403 keep whatever was stored and report "That sign-in was not accepted"; on a network failure keep whatever was stored and report "Could not reach muse.ai".

**Tests (B).**

- *Unit*: `MuseCookiesTests` (each format; `#HttpOnly_`; wrong host; a `datr=` substring inside another value; session cookie; bare value threshold; garbage). `MuseAuthTests` over `FakeMuseHttp` (each call's exact method, path, headers and body; every failure mapping; cache hit, expiry at 15 minutes with an injected clock, `fresh`, drop on save and clear; missing `vm_id`). `MuseSignInFlowTests` over the same fake, scripted from the measured replies: the three-step happy path with the exact bodies and headers of each request and the cookies carried forward; `flow_state = "new"` inserting `start`; resend; a wrong code; each `NeedsBrowser` state; a 403 checkpoint; region not supported; 429; 5xx; a `confirm-otp` 200 with no `hatch_sess` cookie; `Max-Age` turned into an expiry with an injected clock; and the no-secrets-in-messages assertion. `MuseImportTests` for every row of the flow, including "a failing candidate never replaces a working sign-in".
- *Integration*: `MuseCookieStoreTests` round-trips through a real file, asserts mode 0600 on Unix and that the file does not contain the value in clear on Windows; an unreadable or corrupt file loads as null. `MuseHttpTests` drives the real `MuseHttp` against `tests/Shared/LoopbackHttp.cs` and asserts the headers on the wire, extra headers, multiple `Set-Cookie` values returned intact, and the timeout. `MuseSignInLoopbackTests` runs the whole flow through the real `MuseHttp` against a loopback that plays the three measured replies.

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

All carry `Source = SessionSource.Muse`. When the link is `SignInExpired`, the main-chat orb stays, dimmed, with hover "Muse sign-in expired. Sign in again in Settings", and the others go. When `Waking`, the main orb's hover says "Waking your Muse…". `SessionManager` gets one block beside the Paperclip one (`found.AddRange(_museScan.Entries(…))`) and nothing else in the scan changes.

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
- A status line from the snapshot and the store: "Not signed in" / "Signed in. Sign-in expires in 23 days" (amber at 3 days or fewer) / "Sign-in expiry unknown" / "Muse sign-in expired. Sign in again below" / "Waking your Muse…" / "Could not reach muse.ai".
- **Sign in**: an email-or-phone box and **Send code**; then a code box, **Sign in** and **Resend**. Each `MuseSignInResult` has its own line in the status text. The code box takes digits only and is cleared after one use.
- **Other ways to sign in**, collapsed by default: **Paste sign-in** and **Choose cookies file…**, with the three-line how-to for copying `hatch_sess` out of a browser's developer tools.
- **Allow replying from Orbweaver**, **Show side chats as orbs**, and the cron-mode picker.
- **Sign out**: clears the store, drops the ticket, closes the gateway.
- One sentence of plain disclosure: "Uses your muse.ai browser sign-in to talk to your own Muse. It is stored on this machine only and lasts about 30 days."

**Tests (C).**

- *Unit*: `MuseScanTests` (each orb rule; archived; side chats off; a disabled task; heartbeat; expired and waking presentations; empty snapshot). `MuseLiveStateTests` (each record; unknown values; the 120 s fallback with an injected clock; a record for a session not in the list). `MuseHistoryTests` over **fixtures captured from the real account and scrubbed** (order, de-duplication, isolates, each presentation kind, a user upload, a widget, an event with no text, reply versus push). `MuseSessionsTests` over a fake `IMuseGateway` (a full step; each link state; no polling after `SignInExpired` until the store changes; reconnect after `Closed`; **zero calls on any seam while `museEnabled` is false**). `MuseChatSessionTests` and `MuseTaskRunsSessionTests` over the same fake (history load, backlog, send happy path, baseline read fails so nothing is sent, timeout, a push arriving before the reply, read-only when replies are off, media download refused over the cap).
- *Integration*: `MuseSettingsTests` (the five keys round-trip through a real file with unknown keys preserved). `MuseEndToEndTests`: real `MuseSessions` + `MuseLink` + `MuseAuth` + `MuseGateway` against `MuseLoopbackGateway` and `LoopbackHttp`, covering connect, list, a subscription record changing an orb's state, and a 502 followed by a wake.
- *UI* (`tests/UiTests/Muse/`, in `[Collection("Settings")]`): `MuseSettingsRowsTests` (each status line; the sign-in rows driven through a fake flow for every `MuseSignInResult`; each paste and file outcome through a fake importer; Sign out). `MuseOrbTests` (`OrbWindow.UpdateFrom` with a Muse status: badge, dimmed when expired, cron badge for a task). `MuseChatPanelTests` (`ChatPanel` over a Muse-flavoured `FakeChatSession`: turns, an image turn, the read-only composer, a send).
- *Screenshots* (`tests/UiScreenshots/`): `MuseOrbScreenshots` (main, side chat, task, expired), `MuseChatScreenshots` (a conversation with an image and a fallback-text card; read-only), `MuseSettingsScreenshots` (not signed in; code sent, waiting for the code; signed in with expiry; expired; "finish in a browser" with the paste rows open).

## Staffing

Three engineers, as the lead has staffed it: **A** transport (`MuseContracts`, `MuseGateway`, `MuseRoutes`, `MuseLink`, `MuseWebSocket`), **B** auth and sign-in, **C** orbs, chat, settings and the UI suites.

The load is uneven and worth saying. With no TLS work, A is three files on top of code that already exists and is tested. With browser cookie import out of v1, B is cookie parsing, a store, four HTTP calls and one three-step sign-in flow. C is the larger half by a distance: it touches `SessionManager`, the settings model, the Settings window, the chat panel and every UI and screenshot suite.

**Re-staffed 2026-11-28, after the first team's usage ran out.** The split above is now fixed as follows, and it overrides the "Files" lines in each engineer's section where they disagree:

| Engineer | Owns |
| --- | --- |
| **A** (transport) | `MuseContracts`, `MuseGateway`, `MuseRoutes`, `MuseLink`, `MuseWebSocket`, **plus `MuseSessionsTests` (unit) and `MuseEndToEndTests` (integration)**. `MuseSessions.cs` itself was written by C and is on the branch untested; A owns making it covered and fixing what the tests find, and messages C before changing its public surface. |
| **B** (auth and sign-in) | `MuseCookies`, `MuseCookieStore`, `MuseHttp`, `MuseAuth`, `MuseImport`, **`MuseSignInFlow`**, `MuseSignInFlowTests`, `MuseSignInLoopbackTests`, **and the Settings sign-in rows** (email-or-phone box, Send code, code box, Sign in, Resend, the "Other ways to sign in" paste and file rows, Sign out) **with their `MuseSettingsRowsTests` cases**. |
| **C** (sessions, orbs, chat) | `MuseScan`, `MuseLiveState`, `MuseHistory`, **`MuseChatSession`, `MuseTaskRunsSession`, media download**, the `SessionManager` wiring (`RemoteChatFor` dispatch and the scan block), **the remaining Settings rows** (the master toggle, status line, reply, side chats, cron mode, disclosure), `MuseOrbTests`, `MuseChatPanelTests`, **all three screenshot classes, and the README section**. |

`SettingsWindow.Muse.cs` is shared by B and C. To keep it from becoming a merge fight: C creates the file with `MuseRows()` and the non-sign-in rows, and leaves one call, `MuseSignInRows(panel)`, implemented by B in `SettingsWindow.MuseSignIn.cs`. The status line is C's and reads the snapshot and the store; B's rows report sign-in outcomes into it through one method C exposes, `SetMuseStatusLine(string text, bool warn)`.

## Order of work

1. **A**: `MuseContracts.cs`, pushed within the first hour. **QA**: `FakeMuseSocket` and `MuseLoopbackGateway` in parallel, since A, C and QA all need them.
2. In parallel: **A** gateway, routes and link; **B** cookies, store, HTTP and auth, then paste and file import end to end, then native sign-in; **C** settings keys, scan, history and the Settings rows against fakes.
3. **A** runs the `concurrent` measurement and, with the lead's go, leaves a connection open across a VM sleep to see what a long-lived socket does. **C** wires `MuseSessions` to the real `MuseLink` and gets a first orb from the real account, read-only.
4. The lead clears one real send. **C** captures the live sequence, finalises `MuseLiveState`, and enables send behind `museReplyEnabled`.
5. README section, both rids' screenshots, coverage on added lines, installs.

Paste and file import land before browser import on purpose: with paste alone the feature works on both operating systems, so the browser sources can slip without blocking anything.

## QA matrix

QA runs from the first slice, owns the two fakes, and is the only role that runs full suites (per the team's standing load rule). Engineers run targeted classes: `--filter` for `tests/UnitTests` and `tests/IntegrationTests`, `--filter-class` for `tests/UiTests` and `tests/UiScreenshots`.

**Automated gates, each run:** `dotnet test tests/Tests.sln`; `dotnet test tests/UiTests -c Release` with CB-119's guard at the floor `ci.yml` sets; the three console suites; `./tools/coverage.sh --base origin/develop` showing `merged 4` and 100% of added lines, with every exclusion named.

**Expected exclusions, to be named in the PR body and nothing else:** the `ClientWebSocket` construction in `MuseWebSocket` if the loopback cannot reach it (it should), and the DPAPI arm on the macOS runner (covered on the Windows leg).

**Real-account checks.** Each is recorded per machine as confirmed or not run.

| # | Check | MacBook | Windows | Mini |
| --- | --- | --- | --- | --- |
| 0 | Sign in with email and code in Settings → "Signed in", main orb appears (one code email per run; the lead clears each) | ✔ | ✔ | |
| 1 | Import by paste of the bare `hatch_sess` value → "Signed in", main orb appears | ✔ | ✔ | ✔ |
| 2 | Import from a `cookies.txt` | ✔ | ✔ | ✔ |
| 3 | A wrong code says so and lets the user try again; nothing is stored | ✔ | | |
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
| N1 | Stored `hatch_sess` corrupted by one character | "Muse sign-in expired. Sign in again"; polling stops; no crash loop; CPU idle |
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
- **Native sign-in rests on one successful run.** One account, no two-factor, one network. Every other branch is handled by saying "finish in a browser, then paste", which is why paste is never removed.
- **Each sign-in is a new session on the account, and Sign out does not yet end it on the server.** `/api/logout` exists; whether it ends one session or all of them is unknown. Until someone measures that on a throwaway sign-in with the lead's go, Sign out deletes the local copy and says so.
- **Browser cookie databases are not read in v1**, on either OS.
- **Not in v1:** image attach, interrupting a reply, answering quick-reply widgets, approvals, starting, renaming or pinning a chat from Orbweaver, the feed, mail, voice, the other 390 routes.
- **Sending is the one thing that acts on the user's account**, so it sits behind its own switch, off by default, and no test, probe or agent sends without the lead's go.
