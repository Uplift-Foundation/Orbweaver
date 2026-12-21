using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // One canonical JSON object, written the way frames-v4.json's `canonical`
    // rule says every v4 plaintext is written (CB-316): keys in the order the
    // caller adds them, no whitespace, integers bare, strings through the
    // hand-written escaper the answer gate already rebuilds signed bodies with
    // (AnswerSigning.Escape). Utf8JsonWriter is not enough even with relaxed
    // escaping — it escapes + < > & ' and characters outside the BMP — and a
    // chunk's size, a launch body's signature and the vectors' bytes all
    // depend on both apps producing exactly the same bytes.
    internal sealed class CanonicalJson
    {
        private readonly StringBuilder _sb = new("{");
        private bool _any;

        internal static string Quote(string value) => "\"" + AnswerSigning.Escape(value) + "\"";

        internal CanonicalJson Str(string key, string value) => Raw(key, Quote(value));

        internal CanonicalJson Num(string key, long value) => Raw(key, value.ToString(CultureInfo.InvariantCulture));

        // A key that is present only when true (window's reset, a line's
        // error and cut): absent rather than false, per the contract.
        internal CanonicalJson Flag(string key, bool value) => value ? Raw(key, "true") : this;

        // An array of values that are already canonical JSON.
        internal CanonicalJson Array(string key, IEnumerable<string> items) => Raw(key, "[" + string.Join(",", items) + "]");

        internal CanonicalJson Raw(string key, string json)
        {
            if (_any) _sb.Append(',');
            _sb.Append(Quote(key)).Append(':').Append(json);
            _any = true;
            return this;
        }

        public override string ToString() => _sb.ToString() + "}";

        internal byte[] Utf8() => Encoding.UTF8.GetBytes(ToString());
    }

    // The v4 replies (frames-v4 sealed_plaintext ok / err). A v4 refusal carries
    // `ref` and never `request_id`, which is how a phone tells it from v3's six
    // answer refusals (PromptFrames.Refusal) without a version field.
    internal static class RelayReplies
    {
        internal const string Watching = "watching", Unwatched = "unwatched", Typed = "typed", Launched = "launched";

        internal const string BadFrame = "bad_frame", UnknownSession = "unknown_session", NotAtPrompt = "not_at_prompt",
            Untypeable = "untypeable", TypingFailed = "typing_failed", BadInput = "bad_input", BadSignature = "bad_signature",
            Expired = "expired", Replayed = "replayed", UnknownCli = "unknown_cli", UnknownCwd = "unknown_cwd",
            BadModel = "bad_model", UnsupportedPersona = "unsupported_persona", UnknownParent = "unknown_parent",
            UnsupportedParent = "unsupported_parent", NoTerminal = "no_terminal", LaunchFailed = "launch_failed",
            NoSession = "no_session";

        // CB-321 (frames-v5 err.codes_added): the one code v5 adds. A picture
        // request for a hash this desktop never offered, or has forgotten.
        internal const string UnknownImage = "unknown_image";

        // The launch's optional account names one this desktop does not list.
        internal const string UnknownAccount = "unknown_account";

        // CB-434 (frames-v17): resume. already_running is an ok code carrying
        // the session id. unknown_resume: no such session in this desk's index
        // for that CLI and account, not in that folder, or (phone) outside the
        // browse scope. resume_unsupported: the installed CLI cannot resume by
        // id, with this desk's own sentence as `why`. resume_started is not
        // here: a phone never receives it (PeerLaunchCodes.ResumeStarted).
        internal const string AlreadyRunning = "already_running",
            UnknownResume = "unknown_resume", ResumeUnsupported = "resume_unsupported";

        // CB-447 (frames-v18): a message to a Paperclip agent that was not posted. `why` is required, the desk's
        // own sentence, at most 140 characters.
        internal const string SendFailed = "send_failed";
        internal const int SendFailedWhyLimit = 140;

        // CB-521 round 2 (frames-v21): a Muse message the desk could not confirm. The write may have landed, so
        // the phone says only the why and offers no resend. `why` required, at most 140 characters.
        internal const string SendUnconfirmed = "send_unconfirmed";

        // CB-339 (frames-v11 errors_added.sealed_err_codes): the folder picker's four. forbidden_path is
        // the one answer for everything outside the roots, whether or not the folder exists.
        internal const string ForbiddenPath = "forbidden_path", UnknownPath = "unknown_path",
            Unreadable = "unreadable", RateLimited = "rate_limited";

        internal static readonly string[] OkCodes = [Watching, Unwatched, Typed, Launched, RunFrames.SetOk, AlreadyRunning, InterruptFrames.Ok, RefreshFrames.Ok, FileFrames.Same];

        internal static readonly string[] ErrCodes =
        [
            BadFrame, UnknownSession, NotAtPrompt, Untypeable, TypingFailed, BadInput, BadSignature, Expired, Replayed,
            UnknownCli, UnknownCwd, BadModel, UnsupportedPersona, UnknownParent, UnsupportedParent, NoTerminal,
            LaunchFailed, NoSession, UnknownImage, UnknownAccount, ForbiddenPath, UnknownPath, Unreadable, RateLimited,
            // CB-404 (frames-v13 set_run).
            RunFrames.BadValue, RunFrames.Unavailable, RunFrames.SetFailed,
            // CB-434 (frames-v17 resume).
            UnknownResume, ResumeUnsupported,
            // CB-447 (frames-v18).
            SendFailed,
            // CB-521 (frames-v21).
            SendUnconfirmed,
            // CB-505 (frames-v19).
            InterruptFrames.NotGenerating,
            // CB-363 (frames-v24 file_request).
            FileFrames.Busy, FileFrames.NotFound, FileFrames.TooLarge, FileFrames.NotOpenable, FileFrames.Changed,
        ];

        // Only these carry the desktop's own sentence; every other code's
        // copy is the phone's (frames-v4 err.rules).
        // frames-v13 adds two: a set the desk cannot make here, and one the CLI refused.
        internal static readonly string[] CodesWithWhy =
            [NotAtPrompt, TypingFailed, NoTerminal, LaunchFailed, RunFrames.Unavailable, RunFrames.SetFailed, ResumeUnsupported, SendFailed, SendUnconfirmed, InterruptFrames.NotGenerating, FileFrames.NotOpenable,
             EndFrames.NotEndable, EndFrames.HostingDaemon, EndFrames.EndFailed];

        internal static string Ok(string reference, string code, string sessionId, long? total = null)
        {
            var j = new CanonicalJson().Str("t", "ok").Str("ref", reference).Str("code", code).Str("session_id", sessionId);
            if (total is { } n) j.Num("total", n);
            return j.ToString();
        }

        // CB-505: frames-v19's `ok refreshing`, the one ok with no session_id (the request names none).
        internal static string OkWithoutSession(string reference, string code) =>
            new CanonicalJson().Str("t", "ok").Str("ref", reference).Str("code", code).ToString();

        internal static string Err(string reference, string code, string? sessionId = null, string? why = null)
        {
            var j = new CanonicalJson().Str("t", "err").Str("ref", reference).Str("code", code);
            if (sessionId is not null) j.Str("session_id", sessionId);
            if (why is not null && Array.IndexOf(CodesWithWhy, code) >= 0) j.Str("why", why);
            return j.ToString();
        }
    }

    // A phone's v4 request, read out of an action envelope that opened under
    // the pair's key. `Ref` is the envelope id, echoed on every reply.
    internal abstract record RelayRequest(string Ref);

    internal sealed record WatchRequest(string Ref, string SessionId, long? Before) : RelayRequest(Ref);

    internal sealed record UnwatchRequest(string Ref, string SessionId) : RelayRequest(Ref);

    internal sealed record InputRequest(string Ref, string SessionId, string Text) : RelayRequest(Ref);

    internal sealed record LaunchRequest(string Ref, LaunchFields Fields, string Sig) : RelayRequest(Ref);

    // CB-339: a phone asking for a folder's subfolders. Path is null when the shape was wrong
    // (frames-v11 list_dir.rules), because the contract's order is rate limit FIRST and shape second:
    // a flood of malformed frames must cost the desk one counter, so the handler, not the parser,
    // answers bad_frame.
    internal sealed record ListDirRequest(string Ref, string? Path, bool Hidden) : RelayRequest(Ref);

    // A v4 type whose shape is wrong: answered `err bad_frame`, and nothing
    // else happens. SessionId when the frame named one, so the reply can too.
    internal sealed record BadFrameRequest(string Ref, string? SessionId) : RelayRequest(Ref);

    internal sealed record LaunchFields(
        string Cwd, string Cli, string Persona, string Model, string ParentSessionId,
        string FirstMessage, string Nonce, long ExpiresAt, string Account = "", string ResumeSessionId = "");

    internal static class RelayRequests
    {
        internal static readonly string[] Types = ["watch", "unwatch", "input", "launch", "persona_image", "chat_image", "list_dir", "set_run", "list_sessions", "interrupt", "refresh_usage", LaunchQuestionFrames.AnswerFrame, FileFrames.RequestType, EndFrames.Type, PicFrames.SendType, PicFrames.PartType];

        // Null when the plaintext is not a v4 request at all (an answer, or a
        // type this desktop does not know) — those keep their existing paths.
        internal static RelayRequest? Parse(JsonElement f, string reference)
        {
            if (Str(f, "t") is not { } t || Array.IndexOf(Types, t) < 0) return null;
            var sid = Str(f, "session_id");
            switch (t)
            {
                case "watch":
                    if (sid is null) return new BadFrameRequest(reference, null);
                    if (!f.TryGetProperty("before", out var b)) return new WatchRequest(reference, sid, null);
                    // `before` is a line number: an integer >= 1. 0 asks for
                    // the page ending at line -1, which is nothing — bad_frame.
                    return b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var before) && before >= 1
                        ? new WatchRequest(reference, sid, before)
                        : new BadFrameRequest(reference, sid);
                case "unwatch":
                    return sid is null ? new BadFrameRequest(reference, null) : new UnwatchRequest(reference, sid);
                case "input":
                    return sid is null || Str(f, "text") is not { } text
                        ? new BadFrameRequest(reference, sid)
                        : new InputRequest(reference, sid, text);
                // CB-321: a hash that is not 64 lowercase hex is bad_frame, so
                // nothing but a well-formed hash ever reaches the store.
                case "persona_image":
                    return PersonaFrames.IsHash(Str(f, "hash"))
                        ? new PersonaImageRequest(reference, Str(f, "hash")!)
                        : new BadFrameRequest(reference, null);
                // CB-521 (frames-v21): the same rule for a chat picture's hash.
                case "chat_image":
                    return PersonaFrames.IsHash(Str(f, "hash"))
                        ? new ChatImageRequest(reference, Str(f, "hash")!)
                        : new BadFrameRequest(reference, null);
                // CB-339: `path` a string within the cap and free of control characters, `hidden`
                // absent or a boolean (false is read as absent, though no sender writes it).
                case "list_dir":
                    var hidden = false;
                    var shapeOk = true;
                    if (f.TryGetProperty("hidden", out var h))
                    {
                        if (h.ValueKind is JsonValueKind.True or JsonValueKind.False) hidden = h.ValueKind == JsonValueKind.True;
                        else shapeOk = false;
                    }
                    var path = Str(f, "path");
                    return new ListDirRequest(reference, shapeOk && path is not null && BrowseRules.PathShapeOk(path) ? path : null, hidden);
                // CB-404 (frames-v13 set_run.rules): every shape fault is bad_frame,
                // carrying the session_id only when it was a non-empty string. The
                // value must be an ID, which is what keeps a newline or a quote away
                // from a typed route.
                case "set_run":
                    if (string.IsNullOrEmpty(sid)) return new BadFrameRequest(reference, null);
                    var field = Str(f, "field");
                    var value = Str(f, "value");
                    return RunFrames.FieldOk(field) && RunFrames.IdOk(value)
                        ? new SetRunRequest(reference, sid, field!, value!)
                        : new BadFrameRequest(reference, sid);
                // CB-434 (frames-v17): a phone listing this desk's past sessions.
                case "list_sessions":
                    return SessionFrames.Parse(f, reference);
                // CB-505 (frames-v19): a missing, non-string or empty session_id is bad_frame, and that
                // bad_frame never carries a session_id (the only shape there is to break is the id itself).
                // refresh_usage has no field beyond `t`, so there is no shape to refuse.
                case "interrupt":
                    return string.IsNullOrEmpty(sid) ? new BadFrameRequest(reference, null) : new InterruptRequest(reference, sid);
                case "refresh_usage":
                    return new RefreshUsageRequest(reference);
                // CB-516 (frames-v23): the phone's answer to a launch_question.
                case LaunchQuestionFrames.AnswerFrame:
                    return LaunchQuestionFrames.Parse(f, reference);
                // CB-363 (frames-v24): a phone asking for a batch of a linked file's bytes.
                case FileFrames.RequestType:
                    return FileFrames.Parse(f, reference);
                // CB-437 (frames-v26): a phone ending one of this desk's sessions, signed.
                case EndFrames.Type:
                    return EndFrames.Parse(f, reference);
                // CB-584 (frames-v31): a phone's pictures for a session, the header and then its parts.
                case PicFrames.SendType:
                    return PicFrames.ParseSend(f, reference);
                case PicFrames.PartType:
                    return PicFrames.ParsePart(f, reference);
                default:
                    return ParseLaunch(f, reference);
            }
        }

        private static RelayRequest ParseLaunch(JsonElement f, string reference)
        {
            // parent_session_id may be absent; when present it must be a string.
            var parent = "";
            if (f.TryGetProperty("parent_session_id", out var p))
            {
                if (p.ValueKind != JsonValueKind.String) return new BadFrameRequest(reference, null);
                parent = p.GetString()!;
            }
            // account is additive: absent means the desktop's own choice; when present it must be a string.
            var account = "";
            if (f.TryGetProperty("account", out var a))
            {
                if (a.ValueKind != JsonValueKind.String) return new BadFrameRequest(reference, null);
                account = a.GetString()!;
            }
            // CB-434 (frames-v17): resume_session_id is additive too; when present
            // it must be a string of the id shape ("" is a new chat).
            var resume = "";
            if (f.TryGetProperty("resume_session_id", out var r))
            {
                if (r.ValueKind != JsonValueKind.String) return new BadFrameRequest(reference, null);
                resume = r.GetString()!;
                if (resume.Length > 0 && !PastSessions.IsSafeId(resume)) return new BadFrameRequest(reference, null);
            }
            if (Str(f, "cwd") is not { } cwd || Str(f, "cli") is not { } cli || Str(f, "persona") is not { } persona
                || Str(f, "model") is not { } model || Str(f, "first_message") is not { } message
                || Str(f, "nonce") is not { } nonce || Str(f, "sig") is not { } sig
                || !f.TryGetProperty("expires_at", out var e) || e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var expires))
                return new BadFrameRequest(reference, null);
            return new LaunchRequest(reference, new LaunchFields(cwd, cli, persona, model, parent, message, nonce, expires, account, resume), sig);
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    // input.text and launch.first_message (frames-v4 input.rules): 1 to 8,000
    // UTF-8 bytes (launch allows 0), newline and tab allowed, every other C0
    // control and DEL refused — an escape byte would drive the TUI. The C1
    // range U+0080-U+009F is refused too (QA, CB-316): U+009B is a one-byte
    // CSI to a terminal that honours 8-bit controls, and nobody types one into
    // a chat. Stricter than frames-v4 as written; raised for a contract
    // amendment so both apps refuse the same set.
    internal static class RelayText
    {
        internal const int MaxBytes = 8000;

        internal static bool Typeable(string text, bool allowEmpty = false)
        {
            if (text.Length == 0) return allowEmpty;
            if (Encoding.UTF8.GetByteCount(text) > MaxBytes) return false;
            foreach (var c in text)
                if ((c < 0x20 && c != '\n' && c != '\t') || (c >= 0x7F && c <= 0x9F)) return false;
            return true;
        }
    }
}
