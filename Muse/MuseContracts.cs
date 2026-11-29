using System.Text.Json;

namespace Orbweaver
{
    // The binding seams between CB-521's three engineers (docs/muse-plan.md,
    // "Contracts between A, B and C"). Transport (A), auth and sign-in (B) and
    // sessions, orbs and chat (C) each build against these and nothing else
    // of one another's, so each half can be driven by a fake in its tests.
    //
    // A change here is a message to the other two engineers and the
    // architect, not a silent edit: three people compile against this file.

    // ── A: transport ────────────────────────────────────────────────────────

    // One WebSocket binary message in, one out. The whole surface the gateway
    // needs from a socket, so a test supplies an in-memory pair.
    internal interface IMuseSocket : IAsyncDisposable
    {
        Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct);

        // Throws MuseSocketClosedException once the far end has gone.
        Task<byte[]> ReceiveAsync(CancellationToken ct);
    }

    // Opens the socket. Throws MuseUpgradeRefusedException for a refused
    // upgrade, and an ordinary network exception for anything that never
    // reached the server.
    internal delegate Task<IMuseSocket> MuseSocketConnector(Uri uri, CancellationToken ct);

    // MaxBodyBytes, when set, caps this one reply's body below the gateway's own limit:
    // the request fails (InvalidDataException) as soon as the body would pass it, by the
    // reply's Content-Length if it states one and otherwise by the bytes received, so a
    // caller that will refuse a large file never buffers it.
    // One request through the tunnel. Path carries the query already; the
    // only place a path or body is spelled is MuseRoutes.
    internal sealed record MuseRequest(
        string Verb, string Path, byte[]? Body = null,
        MuseService Service = MuseService.Daemon, TimeSpan? Timeout = null,
        long? MaxBodyBytes = null);

    // A finished unary reply, whatever its status: the tunnel carries HTTP
    // errors in-band, so a 404 is a reply and not an exception.
    internal sealed record MuseReply(int Status, IReadOnlyList<MuseHeader> Headers, byte[] Body)
    {
        public bool Ok => Status is >= 200 and < 300;

        // The `result` of {ok: true, result: …}, cloned so it outlives the
        // parsed document. Anything else — a non-2xx, {ok: false, error},
        // a body that is not that shape — throws MuseGatewayException naming
        // the status and the server's error code, never the body itself,
        // since a body can carry chat text.
        public JsonElement Result()
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(Body);
            }
            catch (JsonException)
            {
                throw new MuseGatewayException(Status, null, "the reply was not JSON");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new MuseGatewayException(Status, null, "the reply was not a JSON object");

                if (Ok
                    && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                    && root.TryGetProperty("result", out var result))
                    return result.Clone();

                string? code = null;
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("code", out var c))
                    code = c.ValueKind == JsonValueKind.String ? c.GetString() : c.GetRawText();

                throw new MuseGatewayException(Status, code, Ok ? "the reply was not ok" : "the request failed");
            }
        }
    }

    internal interface IMuseGateway : IAsyncDisposable
    {
        Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct);

        // One parsed ndjson record at a time, until the stream ends or ct fires.
        IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct);

        // Fires once, with the reason (null for a clean close), when the
        // connection is finished.
        event Action<Exception?>? Closed;
    }

    // The far end closed, or the socket failed under a receive.
    internal sealed class MuseSocketClosedException : Exception
    {
        public MuseSocketClosedException(string message, Exception? inner = null) : base(message, inner) { }
    }

    // The WebSocket upgrade was refused. Status is for the log only: Windows'
    // SChannel reports a refusal as a TLS error with no status at all, so
    // nothing may branch on it (docs/muse-findings.md). The message names the
    // status and nothing else, because the upgrade URI carries the auth token.
    internal sealed class MuseUpgradeRefusedException : Exception
    {
        public int? Status { get; }

        public MuseUpgradeRefusedException(int? status, Exception? inner = null)
            : base(status is { } s
                ? $"the Muse gateway refused the upgrade with HTTP {s}"
                : "the Muse gateway refused the upgrade", inner) => Status = status;
    }

    // A stream reset by the server, or a reply that is not {ok: true, result}.
    // Status is 0 for a reset; ResetCode is the reset's code where there was one.
    internal sealed class MuseGatewayException : Exception
    {
        public int Status { get; }
        public string? ErrorCode { get; }
        public int? ResetCode { get; }

        public MuseGatewayException(int status, string? errorCode, string message)
            : base(errorCode is null ? $"{message} (HTTP {status})" : $"{message} (HTTP {status}, {errorCode})")
        {
            Status = status;
            ErrorCode = errorCode;
        }

        public MuseGatewayException(MuseReset reset)
            : base($"the Muse gateway reset the stream (code {reset.Code}: {reset.Reason})")
        {
            ResetCode = reset.Code;
        }
    }

    // ── B: auth and sign-in ─────────────────────────────────────────────────

    internal interface IMuseHttp
    {
        Task<MuseHttpResponse> SendAsync(
            HttpMethod method, string path, string cookieHeader, string? bearer,
            byte[]? jsonBody, CancellationToken ct,
            IReadOnlyDictionary<string, string>? extraHeaders = null);
    }

    // SetCookies holds each Set-Cookie header value whole, one entry per header
    // (the sign-in flow reads hatch_sess and its Max-Age out of them).
    internal sealed record MuseHttpResponse(int Status, byte[] Body)
    {
        public IReadOnlyList<string> SetCookies { get; init; } = Array.Empty<string>();
    }

    // Everything about a stored sign-in except the secret.
    internal sealed record MuseSignInInfo(DateTime? ExpiresUtc, DateTime ImportedUtc, string Source);

    internal sealed record MuseSignIn(string HatchSess, DateTime? ExpiresUtc, string Source, DateTime ImportedUtc);

    internal enum MuseSaveOutcome { Saved, RefusedExpired, RefusedEmpty, RefusedUnwritable }

    internal interface IMuseCookieStore
    {
        MuseSignIn? Load();                        // null: nothing stored, or unreadable
        MuseSaveOutcome Save(MuseSignIn candidate);
        void Clear();

        // True when a sign-in is stored. A store that can answer without unwrapping the
        // secret (DPAPI) overrides this; the scan calls it on every pass.
        bool HasSignIn() => Load() is not null;

        // The stored sign-in's expiry, import time and source, never its value. For callers
        // that run every tick: a store that must decrypt the secret to load it overrides this.
        MuseSignInInfo? Peek() => Load() is { } s ? new MuseSignInInfo(s.ExpiresUtc, s.ImportedUtc, s.Source) : null;
    }

    internal sealed record MuseTicket(string VmId, string HatchToken, DateTime IssuedUtc);

    internal enum MuseAuthFailure { None, SignInMissing, SignInExpired, VmUnassigned, Unreachable }

    internal interface IMuseAuth
    {
        // Cached for 15 minutes; `fresh` bypasses the cache after an upgrade 401/403.
        Task<(MuseTicket? Ticket, MuseAuthFailure Failure)> TicketAsync(bool fresh, CancellationToken ct);

        Task<bool> WakeAsync(string vmId, CancellationToken ct);
    }

    // ── C: sessions, orbs and chat ──────────────────────────────────────────
    // MuseLinkState, MuseChat, MuseTask and MuseSnapshot are C's, and live in
    // Muse/MuseSnapshot.cs beside the empty snapshot.
}
