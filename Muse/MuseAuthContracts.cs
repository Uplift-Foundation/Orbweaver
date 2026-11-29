using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The contract types Engineer B owns, verbatim from docs/muse-plan.md
    // ("Contracts between A, B and C"). Published here, ahead of Engineer A's
    // MuseContracts.cs, so B's files compile on the branch; when A's file lands it
    // carries only the A-owned and C-owned types and this file stays as is.

    internal interface IMuseHttp
    {
        Task<MuseHttpResponse> SendAsync(
            HttpMethod method, string path, string cookieHeader, string? bearer,
            byte[]? jsonBody, CancellationToken ct);
    }
    internal sealed record MuseHttpResponse(int Status, byte[] Body);

    internal sealed record MuseSignIn(string HatchSess, DateTime? ExpiresUtc, string Source, DateTime ImportedUtc);

    internal enum MuseSaveOutcome { Saved, RefusedExpired, RefusedEmpty }

    internal interface IMuseCookieStore
    {
        MuseSignIn? Load();                           // null: nothing stored, or unreadable
        MuseSaveOutcome Save(MuseSignIn candidate);   // Saved | RefusedExpired | RefusedEmpty
        void Clear();
    }

    internal sealed record MuseTicket(string VmId, string HatchToken, DateTime IssuedUtc);
    internal enum MuseAuthFailure { None, SignInMissing, SignInExpired, VmUnassigned, Unreachable }

    internal interface IMuseAuth
    {
        // Cached for 15 minutes; `fresh` bypasses the cache after a refused upgrade.
        Task<(MuseTicket? Ticket, MuseAuthFailure Failure)> TicketAsync(bool fresh, CancellationToken ct);
        Task<bool> WakeAsync(string vmId, CancellationToken ct);
    }
}
