using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbweaver
{
    // CB-437: the codec for `end` and `end-result`. Pure, no link and no
    // settings behind it, so every malformed shape can be fed to it directly.
    //
    // An `end` asks this desk to stop a process, so the parser answers null
    // unless every documented field is present and sane, and bounds every
    // string it accepts. Unknown extra fields are ignored, for forward
    // compatibility, as every peer message here does. A null is the server's
    // bad_frame, never a half-read request. A `v` too large for an int is not
    // a number this desk can compare, so it is a bad frame too, not
    // `unsupported`.
    internal static class PeerEndWire
    {
        internal const int MaxRoute = 512;
        internal const int MaxNonce = 256;
        internal const int MaxSig = 4096;
        internal const int MaxCert = 32 * 1024;
        internal const int MaxWhy = 4096;

        // A team is a handful of processes; a reply claiming thousands is not
        // a count anybody should be shown.
        internal const int MaxStopped = 1000;

        // The body of `end`. `V` is checked by the server, not here, so an
        // unknown version is answered `unsupported` rather than `bad_frame`.
        internal sealed record EndRequest(
            [property: JsonPropertyName("v")] int V,
            [property: JsonPropertyName("route")] string Route,
            [property: JsonPropertyName("nonce")] string Nonce,
            [property: JsonPropertyName("expires_at")] long ExpiresAt,
            [property: JsonPropertyName("sig")] string Sig,
            [property: JsonPropertyName("cert")] string Cert)
        {
            internal PeerEndContract.Fields Fields => new(V, Route, Nonce, ExpiresAt);
        }

        private sealed record ResultBody(
            [property: JsonPropertyName("ok")] bool Ok,
            [property: JsonPropertyName("code")] string? Code,
            [property: JsonPropertyName("why"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Why = null,
            [property: JsonPropertyName("stopped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Stopped = null);

        internal static JsonElement EncodeRequest(EndRequest request) => PeerProtocol.BodyOf(request);

        internal static EndRequest? ParseRequest(JsonElement body)
        {
            if (body.ValueKind != JsonValueKind.Object) return null;

            EndRequest? request;
            try { request = body.Deserialize<EndRequest>(PeerProtocol.Json); }
            catch (JsonException) { return null; }

            // Every field present: a missing one is a bad frame, never a
            // default. A missing `v` deserializes as 0, which is not a version.
            var whole = request is not null
                && request.V > 0
                && Sane(request.Route, MaxRoute, true) && Sane(request.Nonce, MaxNonce, true)
                && Sane(request.Sig, MaxSig, true) && Sane(request.Cert, MaxCert, true)
                && request.ExpiresAt > 0;

            return whole ? request : null;
        }

        // The far desk's sentence is made safe here, in the one place every
        // reply passes through: control characters (a newline included) become
        // spaces and it is cut to MaxWhy. Otherwise the asker's ParseResult
        // would refuse the whole reply and show no_answer in place of the far
        // desk's actual refusal.
        internal static JsonElement EncodeResult(PeerEndResult result) =>
            PeerProtocol.BodyOf(new ResultBody(result.Ok, result.Code, SafeWhy(result.Why),
                result.Ok ? result.Stopped : null));

        internal static string? SafeWhy(string? why)
        {
            if (why is null) return null;
            var clean = new string(why.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            return clean.Length <= MaxWhy ? clean : clean[..MaxWhy];
        }

        // Null for anything a far desk could not honestly have sent: a code
        // outside PeerEndCodes.FarCodes, `ok` disagreeing with the code, a
        // negative or absurd count, or a count on a refusal.
        internal static PeerEndResult? ParseResult(JsonElement body)
        {
            if (body.ValueKind != JsonValueKind.Object) return null;

            ResultBody? parsed;
            try { parsed = body.Deserialize<ResultBody>(PeerProtocol.Json); }
            catch (JsonException) { return null; }

            if (parsed!.Code is not { } code || !PeerEndCodes.FarCodes.Contains(code)) return null;
            if (parsed.Ok != (code == PeerEndCodes.Ended)) return null;
            if (!Sane(parsed.Why, MaxWhy, required: false)) return null;
            if (parsed.Stopped is { } n && (n < 0 || n > MaxStopped || !parsed.Ok)) return null;

            return new PeerEndResult(parsed.Ok, code, parsed.Why, parsed.Stopped);
        }

        // Present (when required), bounded, and free of control characters:
        // these strings end up in a signature, a log and a menu row.
        private static bool Sane(string? value, int max, bool required) =>
            value is null
                ? !required
                : (!required || value.Length > 0) && value.Length <= max && value.All(c => !char.IsControl(c));
    }
}
