using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    internal enum MuseImportOutcome { SignedIn, NothingFound, Expired, NotAccepted, Unreachable }

    // What an import tells Settings: an outcome to branch on and a sentence to show.
    internal sealed record MuseImportResult(MuseImportOutcome Outcome, string Message);

    // What a source hands over: a candidate, or the reason there is none.
    internal sealed record MuseSourceResult(MuseSignIn? SignIn, string? Problem);

    // Where a candidate comes from. Pure over text and a file-reading seam, so a test
    // never touches a browser store or the Keychain. Browser databases are further
    // sources that plug into the same MuseSourceResult.
    internal static class MuseCookieSources
    {
        internal static readonly string PasteHint = PasteHintFor(OperatingSystem.IsMacOS());

        // The developer-tools shortcut differs by platform; F12 does nothing useful on most Macs.
        internal static string PasteHintFor(bool mac) =>
            "Open muse.ai, open developer tools (" + (mac ? "Cmd+Option+I" : "F12")
            + "), go to Application, Cookies, copy the value of hatch_sess, and paste it here.";
        internal const long MaxFileBytes = 1 << 20;

        internal static MuseSourceResult FromPaste(string? text, DateTime utcNow) =>
            Wrap(MuseCookies.Parse(text, utcNow, "paste"), "No Muse sign-in found in that text. " + PasteHint);

        internal static MuseSourceResult FromFile(string? path, DateTime utcNow, Func<string, string>? readAll = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return new(null, "Choose a cookies file first.");
            try
            {
                if (readAll is null)
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) return new(null, "That file does not exist.");
                    if (info.Length > MaxFileBytes) return new(null, "That file is too large to be a cookies file.");
                }
                var text = (readAll ?? File.ReadAllText)(path);
                return Wrap(MuseCookies.Parse(text, utcNow, "cookies file"),
                    "No hatch_sess cookie for muse.ai in that file. " + PasteHint);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(null, "That file could not be read.");
            }
        }

        private static MuseSourceResult Wrap(MuseSignIn? s, string problem) => s is null ? new(null, problem) : new(s, null);
    }

    // Candidate -> one auth/check -> Save. The order is the point: nothing is saved
    // until muse.ai has accepted it, and a candidate that fails for any reason leaves
    // whatever is already stored exactly as it was, so a bad paste can never displace
    // a working sign-in.
    internal static class MuseImport
    {
        internal static async Task<MuseImportResult> RunAsync(MuseSourceResult source, IMuseHttp http,
            IMuseCookieStore store, Func<DateTime> utcNow, CancellationToken ct)
        {
            if (source.SignIn is not { } candidate)
                return new(MuseImportOutcome.NothingFound, source.Problem ?? "No Muse sign-in found.");

            if (candidate.ExpiresUtc is { } e && e <= utcNow())
                return new(MuseImportOutcome.Expired, "That sign-in has already expired. Sign in to muse.ai again and import the new one.");

            MuseHttpResponse r;
            try
            {
                r = await http.SendAsync(HttpMethod.Post, "/api/auth/check",
                    MuseCookies.CookieName + "=" + candidate.HatchSess, null, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
            {
                return Unreachable();
            }

            if (r.Status is 401 or 403)
                return new(MuseImportOutcome.NotAccepted, "That sign-in was not accepted. It may be expired or the wrong cookie.");
            if (r.Status != 200 || !HasAccessToken(r.Body)) return Unreachable();

            return store.Save(candidate) switch
            {
                MuseSaveOutcome.Saved => new(MuseImportOutcome.SignedIn, "Signed in."),
                MuseSaveOutcome.RefusedExpired => new(MuseImportOutcome.Expired, "That sign-in has already expired. Sign in to muse.ai again and import the new one."),
                MuseSaveOutcome.RefusedUnwritable => new(MuseImportOutcome.NotAccepted, "That sign-in could not be saved on this machine."),
                _ => new(MuseImportOutcome.NotAccepted, "That sign-in could not be saved."),
            };
        }

        private static MuseImportResult Unreachable() =>
            new(MuseImportOutcome.Unreachable, "Could not reach muse.ai. Your existing sign-in, if any, was kept.");

        private static bool HasAccessToken(byte[] body)
        {
            try
            {
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(body));
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String;
            }
            catch (JsonException) { return false; }
        }
    }
}
