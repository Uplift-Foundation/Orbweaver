using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbweaver
{
    // The wire format two Claude Buddies use to show each other's sessions
    // verbatim, and the reason it exists rather than a nicer one.
    //
    // A remote session's panel used to be a *messaging channel*: what you typed
    // reached the far session's model as context, and what came back was a reply
    // that model composed for a peer — a second draft of its own conversation,
    // never the conversation itself. BridgeProtocol's own note records that being
    // watched side by side and losing. No amount of asking fixes it, because the
    // thing being asked is the thing that rewrites.
    //
    // So this stops asking a model for content at all. When the far machine is
    // also running Orbweaver, that Buddy reads its session's transcript
    // **bytes off its own disk** and sends them here in framed pieces. The relay
    // model in the middle is reduced from an author to a courier: it pastes a
    // line of base64 it cannot read, and every piece carries a SHA-256 of what it
    // is supposed to be.
    //
    // **Verify or refuse.** That hash is the whole guarantee. A courier that
    // drops a character, reflows a line, helpfully "fixes" some base64, or
    // paraphrases the frame produces a payload whose digest does not match, and
    // an unverified payload is discarded rather than shown — see TryParseFrame,
    // which nulls it at the parse boundary so no later code can reach it by
    // accident. The failure mode is a visible error, never altered text
    // presented as a transcript. It cannot forge a matching digest for content
    // it changed, so what survives to the panel is provably the bytes the far
    // Buddy read.
    //
    // Pure on purpose, exactly like BridgeProtocol and ChatTranscript next door:
    // text in, records out. No process, no tmux, no files, no dispatcher.
    // RemoteMirrorServer and RemoteMirrorClient own all of that and hand the
    // strings here — which is what lets every rule below be tested without a
    // second machine, a relay, or a model.
    internal static class MirrorProtocol
    {
        // --- the frame -------------------------------------------------------

        // The marker follows CB-INFO's precedent next door, and for the same
        // reason: a frame arrives as an ordinary cross-session message,
        // indistinguishable from something a person is meant to read, so it
        // needs a prefix that says "this is plumbing" and gets it swallowed
        // before it can become a chat bubble.
        public const string Marker = "CB-MIRROR:";

        public const string Version = "v1";

        // Frame types. Deliberately short — every byte here is pasted through a
        // model's input line, and the whole line has to survive that trip.
        public const string Hello = "HELLO";       // client → server: are you a Buddy? send a roster
        public const string Roster = "ROSTER";     // server → client: what I can mirror and type into
        public const string Fetch = "FETCH";       // client → server: a byte range of a transcript
        public const string Chunk = "CHUNK";       // server → client: one piece of an answer
        public const string Watch = "WATCH";       // client → server: keep sending me what's new
        public const string Unwatch = "UNWATCH";   // client → server: stop
        public const string Input = "INPUT";       // client → server: type this into that session
        public const string Resend = "RESEND";     // client → server: that piece failed its hash
        public const string Avatar = "AVATAR";     // client → server: a persona picture, by its id (CB-216)
        public const string Media = "MEDIA";       // client → server: a Muse picture or clip bundle, by its id (CB-521)
        public const string Prompt = "PROMPT";     // client → server: what is that session waiting on? (CB-307 item 3)
        public const string Answer = "ANSWER";     // client → server: take this option of it (CB-307 item 3)
        public const string ReadFile = "FILE";       // client → server: the bytes of one file a chat linked to (CB-363)
        public const string Pics = "PICS";         // client → server: a message with pictures pasted into it (CB-583)
        public const string Ok = "OK";             // server → client: done
        public const string Err = "ERR";           // server → client: couldn't

        // Error codes. A code rather than a sentence because the client decides
        // what to do with it and the user reads wording chosen on this side of
        // the wire, not whatever the far machine happened to phrase.
        public const string ErrNoSession = "no-session";
        public const string ErrNoAvatar = "no-avatar";
        public const string ErrNoTranscript = "no-transcript";
        public const string ErrNoPane = "no-pane";

        // A terminal Buddy *can* address, which then refused the text.
        //
        // **Split from ErrNoPane because collapsing the two sent a user
        // looking for the wrong thing.** "There is nowhere to type" is a
        // statement about the session's terminal and it is what a user acts
        // on; saying it when the terminal was found and the delivery failed
        // is a wrong answer that reads like a right one. The two have
        // completely different fixes: one is "this terminal isn't supported",
        // the other is almost always macOS Automation consent not yet given,
        // or the window having been closed since the status file was written.
        public const string ErrTypeFailed = "type-failed";

        // CB-307 addendum: the session's terminal is there and typeable, but it
        // is not at its prompt — a dialog, a navigated list like /permissions,
        // or a screen that could not be read as a prompt — so typing would be
        // keystrokes on that screen rather than a message. Refused before
        // anything is typed. The ERR's msg carries TypingGate's reason, which
        // the near panel quotes; an older near Buddy that does not know the
        // code shows its generic "couldn't type that" instead.
        public const string ErrNotAtPrompt = "not-at-prompt";

        // CB-307 addendum item 3, answering a form or dialog over the link.
        // ErrNoPrompt: nothing on that session's screen is a dialog right now.
        // ErrPromptChanged: the screen no longer shows the dialog the answer
        // was chosen from — the far side re-read it and refused rather than
        // press a key on something else; ask PROMPT again. ErrBadKey: the key
        // is not one of the options on that screen.
        public const string ErrNoPrompt = "no-prompt";
        public const string ErrPromptChanged = "prompt-changed";
        public const string ErrBadKey = "bad-key";

        public const string ErrReplyOff = "reply-off";
        public const string ErrBadHash = "bad-hash";

        // CB-521: a Muse send the far desktop did not make, or could not confirm. The far desktop's
        // own sentence rides as the detail; the near side words its panel from the desktop's constants.
        public const string ErrMuseSendOff = "muse-send-off";
        public const string ErrMuseRefused = "muse-refused";
        public const string ErrMuseUnconfirmed = "muse-unconfirmed";
        public const string ErrUnsupported = "unsupported";

        // Never on the wire: made here when a request got no reply at all (nothing came back
        // within the timeout, the relay could not be reached, or an OK carried a payload that
        // is not what was asked for). It says nothing about what the far side can do, so it is
        // never read as ErrUnsupported, which a session treats as final (CB-407, and
        // CB-406, where it took a form off the MacBook's panel for good).
        public const string ErrNoReply = "no-reply";

        // The far session's own registry entry is gone — CB-105's messaging
        // path found no ~/.claude/sessions file for it at all, which almost
        // always means the background job it named has since stopped. There
        // is neither a pane nor a socket to reach it through, unlike
        // ErrNoPane below, where a pane genuinely does not exist but the
        // session itself is still there.
        public const string ErrNotRegistered = "not-registered";

        // A registry entry existed and looked reachable, but handing it the
        // text failed — the socket refused the connection, or the write
        // itself did. The same split as ErrNoPane/ErrTypeFailed, one layer
        // over: a route was found here too, and it declined it.
        public const string ErrDeliverFailed = "deliver-failed";

        // The value the INPUT reply's `via` field carries when a message was
        // handed to the far session's own messaging socket rather than typed
        // into a terminal. There is no equivalent constant for the typed
        // case — that was always the assumed shape of a successful send, so
        // this exists only to let the client tell the two apart.
        public const string ViaMessage = "msg";

        // CB-306: how a slash line ran on the far machine, carried in the same
        // `via` field an INPUT reply already has. Only ever sent in answer to an
        // INPUT that carried the `slash` flag, so an older client never sees one.
        //
        // Typed: keystrokes into the session's pane. Control: a control request
        // over the session's bridge. Refused: nothing ran and nothing was sent;
        // the reply's `why` field says why in a sentence the far machine chose
        // from SlashRouting, because it alone knows which channel the session
        // is on.
        public const string ViaTyped = "typed";
        public const string ViaControl = "control";
        public const string ViaRefused = "refused";

        // CB-306's product-readiness round: on a `control` reply, what the far
        // CLI said, in a `verdict` field. "done" only when it answered
        // success; "unconfirmed" when nothing came back in time. An older far
        // Buddy sends no verdict, and the near side reads that as unconfirmed
        // — it never read the answer, so that is the true reading. An older
        // near Buddy ignores the field and says what it always said.
        public const string VerdictField = "verdict";
        public const string VerdictDone = "done";
        public const string VerdictUnconfirmed = "unconfirmed";

        // The INPUT field that marks the payload as a slash line to be
        // resolved on the far machine rather than text to be typed as-is. An
        // older far Buddy ignores unknown fields and types it, which is exactly
        // why the near side only sends it to a far Buddy whose roster carried
        // route kinds — see RemoteControlChatSession.RunSlashAsync.
        public const string SlashField = "slash";

        // Roster route kinds travel as these lowercase words, parallel to
        // MirrorRosterEntry.Commands. A word rather than an enum number so a
        // far Buddy newer than this one can add a kind and have it read as
        // "unknown" (treated as unavailable) instead of as a different command.
        public static string RouteWord(SlashRouteKind kind) => kind switch
        {
            SlashRouteKind.Typed => "typed",
            SlashRouteKind.PassThrough => "passthrough",
            SlashRouteKind.Control => "control",
            SlashRouteKind.Native => "native",
            _ => "unavailable",
        };

        public static SlashRouteKind RouteFromWord(string? word) => word switch
        {
            "typed" => SlashRouteKind.Typed,
            "passthrough" => SlashRouteKind.PassThrough,
            "control" => SlashRouteKind.Control,
            "native" => SlashRouteKind.Native,
            _ => SlashRouteKind.Unavailable,
        };

        // How much raw payload goes in one frame.
        //
        // **6KB, because a model had to retype it. Now the size of a message.**
        //
        // The old value was a guess about how long a SendMessage body could be,
        // and its consequences ran through everything: a transcript arrived as
        // dozens of chunks, each one a model emitting ~8KB of base64 as tool
        // input at roughly two minutes a turn, each with its own hash so a
        // mistyped character could be asked for again.
        //
        // The wire is a TLS socket now and PeerProtocol carries a message up to
        // 32MB whole. Chunking at 6KB would cut a transcript into five thousand
        // pieces and reassemble them, to move bytes that fit in one write.
        //
        // Left as a constant rather than deleted outright, and matched to the
        // transport's own ceiling: Split still exists, still splits, and simply
        // never has anything to split — which is what makes the machinery
        // around it safe to remove in the next commit rather than the same one.
        public const int ChunkBytes = PeerProtocol.MaxMessageBytes;

        // The piece size for a persona picture (CB-322). One 11MB animated GIF
        // went as a single frame and held the connection for as long as that
        // write took; in pieces this size every other frame queued behind it
        // gets the write lock between two of them. Any client already
        // reassembles multi-piece transfers and extends its wait on each
        // piece, so an older build on the far end needs nothing new.
        public const int PictureChunkBytes = 256 * 1024;

        // The tail a panel opens on, and the page it walks back by.
        //
        // These used to be LocalCliChatSession's numbers — 512KB and 1MB — on
        // the reasoning that the mirror should show what that panel would have
        // shown. That reasoning is right about a local file read and does not
        // survive this wire. Every chunk here is a model emitting ~8KB of base64
        // as tool input, so throughput is one ChunkBytes per model turn, and a
        // turn was measured at close to two minutes on a real relay. A 512KB
        // tail came out as two chunks — a four-minute first paint against a
        // 180-second request timeout, so the window could not arrive before the
        // request that asked for it expired, and the panel showed nothing at
        // all. See CB-46.
        //
        // So they are chosen against what the wire can carry rather than what
        // the panel would like. These are only the *starting* size: the server
        // shrinks a tail further until it genuinely fits one chunk (see
        // RemoteMirrorServer.ReadFor), because how many turns a byte range
        // yields, and how well they compress, varies far too much between
        // transcripts to be settled by a constant.
        //
        // Paging back is what supplies the rest, which is what paging is for.
        public const int InitialBytes = 128 * 1024;
        public const int PageBytes = 128 * 1024;

        // How long a client waits for a fetch that carries a transcript back.
        //
        // **This was 600 seconds and is now 20, and the difference is the whole
        // point of the new transport.** The old number was measured, not
        // chosen: a fetch's reply was a chunk of base64 that a far model emitted
        // token by token, and a single-chunk window off the mini took 7m 15s on
        // 29 Aug — arriving intact and being thrown away, because the request
        // that asked for it had expired eight minutes earlier. Ten minutes was
        // the honest ceiling for a courier that slow.
        //
        // There is no model in the path now. A fetch is a read off a disk and a
        // write to a socket; measured between two real machines, a roster round
        // trip is ten milliseconds. Twenty seconds is not a target, it is a
        // ceiling generous enough for a large transcript on a busy machine and
        // short enough that a broken link says so while somebody is still
        // looking at the panel.
        //
        // **A too-long timeout is not a safe default.** Ten minutes of "no live
        // view" for a link that is simply down is a worse answer than an honest
        // failure in twenty seconds, and it was the single most confusing part
        // of the transport this replaces.
        public const int FetchTimeoutSeconds = 20;

        // Sending keeps a shorter wait still. An INPUT's reply is a bare OK, so
        // a slow one means the far machine is busy rather than that the answer
        // is long — and there is no longer any fallback if it does not come, so
        // saying so promptly is the only kindness available.
        public const int InputTimeoutSeconds = 10;

        // How long a subscription lives without being renewed, and how often a
        // client renews one it still wants. The gap between them is slack for a
        // relay having a slow turn: a watch that lapses costs a re-request, not
        // a wrong panel.
        public const int WatchTtlSeconds = 120;
        public const int WatchRenewSeconds = 90;

        // How many times a failed piece is asked for again before the transfer
        // is called off. Bounded because the failure this covers — a courier
        // that mangles text — is more likely to be systematic than transient,
        // and asking forever would spend a session's quota discovering that.
        public const int ResendAttempts = 2;

        // One frame, parsed. Payload is null unless it both arrived and matched
        // its hash; see PayloadVerified.
        public sealed record MirrorFrame(
            string Type,
            string Id,
            IReadOnlyDictionary<string, string> Fields,
            byte[]? Payload,
            bool PayloadVerified)
        {
            public string? Get(string key) => Fields.TryGetValue(key, out var v) ? v : null;

            public long Num(string key, long fallback = -1) =>
                Fields.TryGetValue(key, out var v) && long.TryParse(v, out var n) ? n : fallback;

            // A free-text field, which travels base64'd for the same reason the
            // payload does — see BuildFrame.
            public string? Text(string key)
            {
                var raw = Get(key);
                return raw is null ? null : Decode(raw);
            }
        }

        // True for anything that claims to be a frame, whether or not it parses.
        //
        // Separate from TryParseFrame and used before it, the way the relay's
        // CB-INFO check was (both deleted in CB-238): a frame that arrives malformed must
        // still be swallowed rather than shown. The person reading the panel did
        // not ask a question, so they should not see a fumbled answer to one —
        // and a wall of base64 in a chat bubble is the worst version of that.
        public static bool IsFrame(string? body) =>
            body is not null
            && body.TrimStart().StartsWith(Marker, StringComparison.Ordinal);

        // Builds one line.
        //
        // Two encoding rules, both load-bearing:
        //
        //  * **Payload and free text are standard base64.** Not base64url. The
        //    url alphabet's `_` would let a payload spell `msg_id`, which is the
        //    exact string the relay (deleted in 937de9ec) waited for to decide a
        //    send had been receipted — a frame that happened to contain it would
        //    have satisfied somebody else's request and derailed it. Standard
        //    base64 also cannot contain `<` or `>`, so a frame can never close
        //    the `</cross-session-message>` tag it is travelling inside, which
        //    is the other way this could have gone wrong. The cost is `=`
        //    padding, handled by splitting each pair at its *first* `=` only.
        //
        //  * **`;` separates pairs**, and is not in the base64 alphabet, so no
        //    value can introduce one.
        //
        // Everything else — types, ids, numbers, error codes — is a bare token
        // by construction and is asserted to be one rather than trusted.
        public static string BuildFrame(
            string type,
            string id,
            IReadOnlyDictionary<string, string>? fields = null,
            byte[]? payload = null)
        {
            var sb = new StringBuilder(Marker)
                .Append(Version)
                .Append(";t=").Append(type)
                .Append(";id=").Append(id);

            if (fields is not null)
            {
                foreach (var (key, value) in fields)
                {
                    // A field that could break the grammar is a bug here, not
                    // something to sanitise quietly at runtime: the caller
                    // either meant to send free text (and should have encoded
                    // it) or built a malformed token.
                    if (value.Contains(';') || key.Contains(';') || key.Contains('='))
                        throw new ArgumentException($"unencodable field {key}", nameof(fields));

                    sb.Append(';').Append(key).Append('=').Append(value);
                }
            }

            if (payload is not null)
            {
                sb.Append(";p=").Append(Convert.ToBase64String(payload));
                sb.Append(";h=").Append(Hash(payload));
            }

            return sb.ToString();
        }

        // Reads one line, or null if it is not a frame at all.
        //
        // Structural failures return null. A *hash* failure does not: the frame
        // still parses, because the client needs its `seq` to ask for that piece
        // again, but its payload is nulled and PayloadVerified is false. Nulling
        // rather than flagging is deliberate — it means no later code can use
        // unverified bytes by forgetting to check, which is the mistake this
        // whole design exists to make impossible.
        public static MirrorFrame? TryParseFrame(string? body)
        {
            if (!IsFrame(body)) return null;

            var line = body!.Trim();

            // A courier that wrapped the line, or quoted it inside a sentence,
            // leaves everything after the first newline out of the frame.
            var nl = line.IndexOf('\n');
            if (nl >= 0) line = line[..nl].TrimEnd();

            var rest = line[Marker.Length..];

            var parts = rest.Split(';');
            if (parts.Length < 3) return null;
            if (parts[0] != Version) return null;

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var part in parts.Skip(1))
            {
                if (part.Length == 0) continue;

                var eq = part.IndexOf('=');
                if (eq <= 0) return null;

                var key = part[..eq];
                var value = part[(eq + 1)..];

                // Later wins rather than first, so a duplicated key is at least
                // deterministic; a frame with one is malformed either way.
                fields[key] = value;
            }

            if (!fields.TryGetValue("t", out var type) || type.Length == 0) return null;
            if (!fields.TryGetValue("id", out var id) || id.Length == 0) return null;

            fields.Remove("t");
            fields.Remove("id");

            byte[]? payload = null;
            var verified = true;

            if (fields.TryGetValue("p", out var encoded))
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch { return null; }

                // A payload with no digest beside it is unverifiable, which is
                // the same thing as wrong here.
                verified = fields.TryGetValue("h", out var expected)
                    && string.Equals(expected, Hash(bytes), StringComparison.OrdinalIgnoreCase);

                payload = verified ? bytes : null;
            }

            return new MirrorFrame(type, id, fields, payload, verified);
        }

        // --- putting a payload on the wire in pieces -------------------------

        // Splits a payload into the pieces one frame can carry.
        //
        // Always at least one piece, including for an empty payload: "nothing
        // new" is an answer the client has to be able to receive, and an empty
        // list would be indistinguishable from a transfer that never started.
        public static List<byte[]> Split(byte[] payload, int chunkBytes = ChunkBytes)
        {
            if (chunkBytes <= 0) throw new ArgumentOutOfRangeException(nameof(chunkBytes));

            var pieces = new List<byte[]>();

            for (var at = 0; at < payload.Length; at += chunkBytes)
            {
                var take = Math.Min(chunkBytes, payload.Length - at);
                var piece = new byte[take];
                Array.Copy(payload, at, piece, 0, take);
                pieces.Add(piece);
            }

            if (pieces.Count == 0) pieces.Add(Array.Empty<byte>());

            return pieces;
        }

        public enum AssemblyState
        {
            Incomplete,
            Complete,

            // One piece failed its own hash. The client asks for that seq again
            // rather than abandoning the whole transfer, which for a long
            // transcript is the difference between one re-request and thirty.
            BadChunk,

            // Every piece verified individually and the reassembled whole still
            // does not match. Nothing to re-request usefully, so this is fatal
            // for the transfer.
            Failed
        }

        public readonly record struct AssemblyResult(
            AssemblyState State, byte[]? Payload, int BadSeq, string? Reason);

        // Collects the pieces of one transfer and hands back the payload only
        // when every one of them, and their sum, has been proved.
        //
        // Order-independent because the courier is a model taking turns: pieces
        // can arrive out of order, twice, or interleaved with something else
        // entirely, and none of that should matter to whether the answer is
        // right.
        public sealed class MirrorAssembly
        {
            private readonly Dictionary<int, byte[]> _pieces = new();
            private int _of = -1;
            private string? _whole;

            // The verified bytes held so far, for a progress bar (CB-363). A
            // piece offered twice counts once, since it replaces itself.
            public long Received { get; private set; }

            public AssemblyResult Offer(MirrorFrame frame)
            {
                var seq = (int)frame.Num("seq", -1);
                var of = (int)frame.Num("of", -1);

                if (seq < 0 || of <= 0 || seq >= of)
                    return new AssemblyResult(AssemblyState.Failed, null, -1, "malformed chunk header");

                if (_of < 0) _of = of;
                else if (_of != of)
                    return new AssemblyResult(AssemblyState.Failed, null, -1, "chunk count changed mid-transfer");

                // The last piece carries the digest of the whole. Kept whenever
                // it arrives rather than only at the end, since it may well
                // arrive first.
                if (frame.Get("H") is { Length: > 0 } whole) _whole = whole;

                if (!frame.PayloadVerified)
                    return new AssemblyResult(AssemblyState.BadChunk, null, seq, "chunk failed its hash");

                var bytes = frame.Payload ?? Array.Empty<byte>();
                if (_pieces.TryGetValue(seq, out var before)) Received -= before.Length;
                _pieces[seq] = bytes;
                Received += bytes.Length;

                if (_pieces.Count < _of)
                    return new AssemblyResult(AssemblyState.Incomplete, null, -1, null);

                var total = 0;
                for (var i = 0; i < _of; i++) total += _pieces[i].Length;

                var payload = new byte[total];
                var at = 0;
                for (var i = 0; i < _of; i++)
                {
                    _pieces[i].CopyTo(payload, at);
                    at += _pieces[i].Length;
                }

                // Belt and braces over the per-piece hashes: those prove each
                // piece is what it said it was, this proves they are the right
                // pieces in the right order. A courier that delivered two
                // transfers' pieces under one id would pass the first check and
                // fail this one.
                if (_whole is null)
                    return new AssemblyResult(AssemblyState.Failed, null, -1, "no whole-payload hash");

                if (!string.Equals(_whole, Hash(payload), StringComparison.OrdinalIgnoreCase))
                    return new AssemblyResult(AssemblyState.Failed, null, -1, "reassembled payload failed its hash");

                return new AssemblyResult(AssemblyState.Complete, payload, -1, null);
            }
        }

        // --- what a far Buddy says it has ------------------------------------

        // One session the far Buddy is offering, and what can be done with it.
        //
        // `HasTranscript` and `HasPane` are answered rather than assumed because
        // they differ per session on one machine: a session Buddy can read but
        // not type into (no tmux pane) is common, and a panel that offered a
        // send it cannot deliver would be lying in the one place it matters.
        public sealed record MirrorRosterEntry(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("cli")] string Cli,
            [property: JsonPropertyName("transcript")] bool HasTranscript,
            [property: JsonPropertyName("pane")] bool HasPane,
            [property: JsonPropertyName("color")] string? Color = null,
            [property: JsonPropertyName("commands")] IReadOnlyList<string>? Commands = null,

            // What that session is doing right now, in its own status file's
            // words — "idle", "working".
            //
            // **Added because the orb needs it and the relay used to supply it
            // from somewhere else.** Over the relay, status came from
            // `claude agents --json` parsed by the relay's model, and the roster
            // never had to carry it. A direct link has no such second channel,
            // so the one answer the far machine sends has to say everything an
            // orb needs — otherwise a session over the link can be found and
            // read and typed into, and still sits grey while it works.
            //
            // Optional, and absent reads as idle: an older Buddy on the far end
            // answers without it, and gets an orb that is right about everything
            // except its pulse rather than no orb at all.
            [property: JsonPropertyName("status")] string? Status = null,

            // Whether the far machine can hand this session text over its own
            // messaging socket when there is no pane to type into — CB-105's
            // second delivery path, for a background or agent-mode job that
            // never has a terminal at all.
            //
            // **Trailing and optional for the same reason Status is.** An
            // older Buddy's JSON never mentions delivery, and that has to
            // read as "unknown" rather than fail to parse or read as false —
            // the two are different claims, and a session offered as
            // undeliverable when the far machine simply never answered would
            // be a live-view session that quietly cannot be reached.
            [property: JsonPropertyName("deliver")] bool? CanDeliver = null,

            // A stable server-side address, deliberately distinct from Name.
            // Titles are presentation and can collide; route is what fetch,
            // watch and input must send back. Optional for peers predating it.
            [property: JsonPropertyName("route")] string? Route = null,

            // A persona is resolved by the Buddy that owns the session and is
            // deliberately data, not a path. A remote session's cwd is a path
            // on the other machine; opening a matching-looking path here would
            // put this machine's CLAUDE.md on somebody else's conversation.
            //
            // Optional keeps an older peer useful: it still gets an orb, just
            // its ordinary title and glyph rather than a persona it never sent.
            [property: JsonPropertyName("persona")] PeerPersona? Persona = null,

            // CB-223: agent-team shape. A team's members are separate Claude
            // Code processes on the far machine, each with its own status file
            // and route, and the far Buddy knows which lead each belongs to —
            // it reads it off the process (AgentTeam), as the local scan does.
            // Before this nothing carried it, so a member either was not
            // offered at all or arrived as a flat orb wearing the lead's title.
            //
            // Lead is the lead's **route**, never its title: titles collide
            // (every member inherits the lead's) and a route is what the near
            // side keys the lead's own orb by. Set only when the lead is itself
            // in this roster, so a near machine is never pointed at an orb it
            // was not offered. Agent is the member's name inside its team,
            // which is what tells fourteen identically-titled orbs apart.
            // AgentColor is the colour Claude Code assigned the member, the
            // fallback the local scan uses when the session set none itself.
            //
            // Trailing and optional, like Status, Route and Persona: an older
            // Buddy's roster reads as "no team" rather than failing to parse,
            // and an entry with none of them serialises exactly as before, so a
            // roster with no teams in it keeps the same CB-216 hash.
            [property: JsonPropertyName("lead")] string? Lead = null,
            [property: JsonPropertyName("agent")] string? Agent = null,
            [property: JsonPropertyName("agentColor")] string? AgentColor = null,

            // CB-306: how each of Commands would run over this session's
            // channel, parallel to it (same length, same order), as
            // MirrorProtocol.RouteWord words. Its presence is also how a near
            // Buddy knows the far one understands the `slash` INPUT flag: an
            // older Buddy sends no routes, and its Commands then mean what they
            // always meant — keystrokes into a pane.
            [property: JsonPropertyName("routes")] IReadOnlyList<string>? CommandRoutes = null,

            // CB-306: set only on a session OpenClaw spawned to run one of its
            // agents (OpenClawCliSession): which of the gateway's clusters it
            // belongs to, as OpenClawCliSession.Name words, and the agent
            // workspace it runs in. The far machine is the only one that can
            // read the transcript the cluster comes from; the near machine
            // decides, with its own settings, whether to draw it, and hides it
            // when its own gateway names that same workspace (the agent is
            // already an orb there). Trailing and optional like every field
            // since Status: an older Buddy neither sends nor reads them, and an
            // ordinary session serialises exactly as before, so its CB-216
            // roster hash is unchanged.
            [property: JsonPropertyName("openclaw")] string? OpenClawCluster = null,
            [property: JsonPropertyName("openclawWorkspace")] string? OpenClawWorkspace = null,

            // CB-307: set, and only ever to true, on a session that is alive
            // but nobody has spoken to for SessionLiveness.ParkedAfter. The
            // near Buddy draws it dimmed rather than not at all, which is what
            // the far Buddy used to do by leaving it out of the roster.
            //
            // Never written as false: null is omitted (RosterJson is
            // WhenWritingNull), so a roster with nothing parked in it is the
            // same bytes as before this field existed and keeps its CB-216
            // hash, while a session flipping parked <-> live changes the bytes,
            // which is the whole of how a peer learns it has cleared. An older
            // Buddy reading this ignores the member and draws the orb at full
            // brightness, which still beats the no-orb it got before.
            [property: JsonPropertyName("parked")] bool? Parked = null,

            // CB-404: the session's model and effort as the far Buddy's
            // RunControlsHost reads them (MirrorRun). Its presence is how a near
            // Buddy knows the far one understands the `run` INPUT flag. Null for
            // a session that has no run controls there, and then omitted, so an
            // ordinary roster keeps its CB-216 hash.
            [property: JsonPropertyName("run")] PeerRun? Run = null,

            // CB-521: set only on a Muse orb. Trailing and optional like every member since
            // Status, so an ordinary entry serialises exactly as before and keeps its CB-216 hash.
            [property: JsonPropertyName("muse")] PeerMuse? Muse = null,

            // CB-437: this desk can end this session for a paired peer, at
            // PeerEndContract's version (1). Written only where this desk's own
            // SessionPresence.CanEndSession holds, and omitted otherwise, so an
            // older desk (which never writes it) gets no End item on its orbs
            // and is never sent a request it would ignore. Trailing and
            // optional like every member since Status. It does change the bytes,
            // and so the CB-216 hash, of an entry for an endable session: once,
            // when a desk first runs this build. A version the near desk does
            // not know (anything but 1 today) hides the item rather than sending
            // a body that desk may refuse.
            [property: JsonPropertyName("end")] int? End = null,

            // CB-556: a code (never free text) saying this session has a problem
            // the near desk should word itself; today only "tmux_unreachable",
            // set when the session was started with no tmux on its PATH so a
            // teammate it spawns will fail (TmuxReach). Trailing and optional
            // like every member since Status, and omitted when null, so an
            // ordinary entry keeps its CB-216 hash; PeerProtocol.Version stays 1
            // as it did for End. A near desk ignores a code it does not know.
            [property: JsonPropertyName("warn")] string? Warn = null,

            // CB-583: whether this session takes pictures pasted into its chat panel from another
            // machine: PicYes or PicDesktop. Trailing and optional like every member since Status,
            // and omitted when null (a Muse orb, a session with no pane), so an older Buddy
            // ignores it and reads nothing wrong. It does change the bytes, and so the CB-216
            // hash, of every entry, once, when a desk first runs this build.
            [property: JsonPropertyName("pic")] string? Pic = null);

        // CB-521: what a near Buddy needs to draw another desktop's Muse orb: whether it is a
        // chat, a scheduled task or a heartbeat; the orb's first hover line (which carries "sign-in
        // expired" when it is dimmed); whether that desktop's send switch is on; and which clip it
        // is playing when that is not the one its state implies. Nothing here is a credential.
        public sealed record PeerMuse(
            [property: JsonPropertyName("kind")] string Kind,
            [property: JsonPropertyName("detail")] string? Detail = null,
            [property: JsonPropertyName("send")] bool? Send = null,
            [property: JsonPropertyName("clip")] string? Clip = null,
            [property: JsonPropertyName("tint")] string? Tint = null,
            // A task's schedule as numbers, worded against the near clock (2.14): Unix seconds of the next
            // and last run, Muse's word for the last run's status (40 bytes) and its summary (200 bytes).
            // Omitted when null, so a chat entry's bytes do not change, and changing only when a run
            // happens or the schedule is edited, so the roster hash does not move with the clock.
            [property: JsonPropertyName("nextRun")] long? NextRun = null,
            [property: JsonPropertyName("lastRun")] long? LastRun = null,
            [property: JsonPropertyName("lastStatus")] string? LastStatus = null,
            [property: JsonPropertyName("lastSummary")] string? LastSummary = null,
            // The animated clips this agent has, by state (idle, working, waking), each an id MEDIA serves a
            // bundle of still frames for. Sorted by key so the roster bytes are canonical. Absent when the
            // clips are not ready or do not fit, and the persona's still stands.
            [property: JsonPropertyName("clips")] IReadOnlyDictionary<string, string>? Clips = null);

        public const string MuseKindChat = "chat";
        public const string MuseKindCron = "cron";
        public const string MuseKindHeartbeat = "heartbeat";

        // CB-521: the asker says it can draw Muse entries. An older Buddy never sends it and is
        // offered today's roster byte for byte, so its roster hash does not move.
        public const string MuseField = "mu";

        // The portable part of LocalPersona.Persona. Avatar is the already
        // bounded image bytes, never AvatarPath: the latter has meaning only
        // on the machine that resolved it. System.Text.Json writes byte arrays
        // as base64, and the roster's existing gzip/chunk transfer carries it
        // with the same integrity checks as every other roster field.
        public sealed record PeerPersona(
            [property: JsonPropertyName("name")] string? Name = null,
            [property: JsonPropertyName("voice")] string? Voice = null,
            [property: JsonPropertyName("rate")] double? Rate = null,
            [property: JsonPropertyName("avatar")] byte[]? Avatar = null,
            [property: JsonPropertyName("avatarId")] string? AvatarId = null)
        {
            public bool IsEmpty => Name is null && Voice is null && Rate is null && Avatar is null && AvatarId is null;
        }

        // CB-216: a persona picture named by what it is instead of carried in
        // full. An asker that says it can fetch pictures by id (AvatarsByIdField)
        // gets AvatarId in the roster and no bytes, and asks for the bytes once
        // with an AVATAR request, only for an id it has not seen. An asker that
        // does not say so gets the bytes inline, exactly as before.
        //
        // Hash and length both, so an id cannot be mistaken for another picture's,
        // and so the receiver can check what it is handed before it keeps it.
        public const string AvatarsByIdField = "av";
        public const string AvatarIdField = "a";

        public static string AvatarIdOf(byte[] bytes) => Hash(bytes) + ":" + bytes.LongLength;

        public static bool AvatarMatches(string? id, byte[]? bytes) =>
            !string.IsNullOrEmpty(id) && bytes is not null
            && string.Equals(id, AvatarIdOf(bytes), StringComparison.Ordinal);

        public const string CliClaudeCode = "claude";
        public const string CliCodex = "codex";
        public const string CliGrok = "grok";
        public const string CliPaperclip = "paperclip";
        // CB-521 round 2: a Muse (muse.ai) agent row. Provisional until the contract names it.
        public const string CliMuse = "muse";

        private static readonly JsonSerializerOptions RosterJson = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static byte[] EncodeRoster(IReadOnlyList<MirrorRosterEntry> entries) =>
            Gzip(RosterBytes(entries));

        // The roster before compression: what RosterHash is taken over, and what
        // EncodeRoster gzips. Hashing this rather than the gzip is what lets an
        // unchanged roster be recognised without compressing it at all.
        public static byte[] RosterBytes(IReadOnlyList<MirrorRosterEntry> entries) =>
            JsonSerializer.SerializeToUtf8Bytes(entries, RosterJson);

        // The roster in one fixed order, whatever order it was built in.
        //
        // The server builds it in the order `claude agents --json` listed the
        // sessions that tick, and nothing makes that order stable between polls.
        // Hashing the roster in that order made "unchanged" depend on
        // enumeration rather than content: the same two sessions listed the
        // other way round hashed differently and were sent again in full, which
        // on any machine with more than one session could defeat the no-op
        // silently. (Found by QA on 0d427c22.) Route first, because it is the
        // round-trip identity; name second, for entries without one. Ordinal on
        // both, so the order is the same on every machine and every culture.
        //
        // No receiver depends on the order. Every client keys the entries by
        // name and route.
        public static List<MirrorRosterEntry> CanonicalRoster(IEnumerable<MirrorRosterEntry> entries) =>
            entries
                .OrderBy(e => e.Route ?? "", StringComparer.Ordinal)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();

        // CB-216: the field a HELLO and its answer carry the roster's hash in.
        //
        // A peer asks every ten seconds, and a roster embeds each persona's
        // picture, which is an animated GIF of 11-15 MB on the machine this was
        // measured on. Answering every ask in full sent about 17 MB per ask to
        // each peer (106 MB a minute), and gzipping it was about 30 points of
        // the serving machine's CPU, for a roster that had not changed. Now the
        // answer carries the hash of what it sent, the next ask carries it back,
        // and a match is answered with a bare OK and no roster at all.
        //
        // An optional field, the same negotiation openclaw-identity-get uses: a
        // Buddy that predates it ignores a field it has never heard of and sends
        // the roster in full, and one that never receives the hash never sends
        // it, so it is always sent the roster in full. Mixed versions degrade to
        // the old cost, never to a missing roster.
        public const string RosterHashField = "rh";

        // Whether an ask may be answered "unchanged". Only a hash the asker
        // actually sent, equal to what would be sent now: an absent or empty
        // field is an asker with nothing to compare against, which is every
        // asker's first question and every older Buddy's every question.
        public static bool RosterUnchanged(string? askerHash, string currentHash) =>
            !string.IsNullOrEmpty(askerHash)
            && string.Equals(askerHash, currentHash, StringComparison.Ordinal);

        // Null rather than an exception for anything unreadable, which is this
        // repo's rule for a format it does not own: a roster that will not parse
        // means "no live view", and that is a state the panel already has
        // wording for.
        public static IReadOnlyList<MirrorRosterEntry>? DecodeRoster(byte[] payload)
        {
            try
            {
                var json = Gunzip(payload);
                var entries = JsonSerializer.Deserialize<List<MirrorRosterEntry>>(json, RosterJson);
                return entries?.Where(e => !string.IsNullOrWhiteSpace(e.Name)).ToList();
            }
            catch
            {
                return null;
            }
        }

        // --- transcript rows --------------------------------------------------

        // The rows worth sending, which is exactly the rows a local panel would
        // have shown.
        //
        // Both filters are the parsers' own, not a second opinion written here.
        // That is what makes the mirror equal to a local panel rather than
        // similar to one: anything Map would skip is skipped identically, so the
        // two cannot drift apart as those parsers learn new row types.
        //
        // It also does most of the work of making this affordable. Almost all of
        // a transcript's bytes are tool results and file-history snapshots —
        // LocalCliChatSession's own measurement, six real transcripts — and none
        // of them can produce a turn. Sending them would be paying a model to
        // paste megabytes nobody will ever see.
        public static List<string> SelectInterestingRows(IEnumerable<string> lines, string cli)
        {
            var grok = string.Equals(cli, CliGrok, StringComparison.OrdinalIgnoreCase);
            var codex = string.Equals(cli, CliCodex, StringComparison.OrdinalIgnoreCase);
            var kept = new List<string>();

            foreach (var line in lines)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                var interesting = grok ? GrokTranscript.IsInteresting(line)
                    : codex ? CodexTranscript.IsInteresting(line)
                    : ChatTranscript.IsInteresting(line);
                if (!interesting) continue;

                kept.Add(line);
            }

            return kept;
        }

        public static string CliFor(SessionSource source) => source switch
        {
            SessionSource.Codex => CliCodex,
            SessionSource.Grok => CliGrok,
            SessionSource.Paperclip => CliPaperclip,
            SessionSource.Muse => CliMuse,
            _ => CliClaudeCode
        };

        // Rows in, one blob out. Newline-joined because that is how they arrived
        // and how the far side will split them, and gzipped because a
        // conversation is text and text is where gzip earns its keep — measured
        // at roughly five to ten times on real transcript rows, which is the
        // difference between one frame and ten.
        // --- what actually crosses the wire ----------------------------------

        // One turn, as small as it can be and still be the turn.
        //
        // **Turns rather than transcript rows, and the difference is the whole
        // difference between usable and not.** The first version shipped the raw
        // JSONL and let the far side parse it, which is a lovely property —
        // identical bytes, identical parser, nothing to argue about — and it was
        // measured costing 13 to 30 frames to open one panel. At roughly eight
        // thousand output tokens and a minute and a half per frame, that is
        // twenty minutes and a hundred thousand tokens to look at a
        // conversation. Measured, on this machine, against eight real
        // transcripts.
        //
        // The reason is that an assistant row is enormous and almost none of it
        // is shown: tool_use blocks, thinking, tool results. ChatTranscript.Map
        // renders a tool call as one summary line and drops thinking entirely,
        // so the row being paid for is ten to thirty times the size of the turn
        // it produces. Sending the same eight transcripts as turns: **one or two
        // frames**, worst case two.
        //
        // What is given up is smaller than it looks. The far Buddy still reads
        // the file off its own disk and still parses it with the *same*
        // ChatTranscript this app uses locally — the parse simply happens on the
        // side that has the file, which is the side that would have to be
        // trusted anyway. Nothing composed by a model is in the path, and the
        // hash still proves the turns arrive exactly as that Buddy produced
        // them. What is displayed is still, byte for byte, what a local panel
        // would display.
        public sealed record MirrorTurn(
            [property: JsonPropertyName("r")] string Role,
            [property: JsonPropertyName("t")] string Text,
            [property: JsonPropertyName("u")] string? Uuid = null,
            [property: JsonPropertyName("a")] long At = 0,
            [property: JsonPropertyName("k")] MirrorRelay? Relay = null,
            [property: JsonPropertyName("c")] MirrorCompaction? Compaction = null,
            // CB-521: the id (hash:length, the AvatarIdOf form) of the picture a Muse turn carries, which the
            // near side fetches with MEDIA. Omitted when null, so every other turn is byte for byte as before.
            [property: JsonPropertyName("i")] string? Picture = null,
            // CB-552: the parser made this as a picture turn (ChatTurn.IsPicture), so its text is the picture's file
            // name, drawn as a caption, and a picture that never arrives draws no row at all, exactly as the local
            // panel does. Sent only as true and omitted otherwise, so every other turn is byte for byte as before; a
            // near Buddy that predates it ignores the key and draws the file name as the turn's text.
            [property: JsonPropertyName("p")] bool? IsPicture = null);

        // CB-356: a CompactionNote, with short names like the rest of the frame.
        // A new key rather than a new relay kind on purpose: MirrorRelay.ToRelayed
        // reads an unknown kind as Peer, so an older receiver would label a
        // compaction "From another session". With "c", an older receiver ignores
        // the key and draws Text, which is the note's Line, as a system line.
        // Omitted when null, so every other frame is byte for byte what it was.
        public sealed record MirrorCompaction(
            [property: JsonPropertyName("g")] string? Trigger,
            [property: JsonPropertyName("b")] long? PreTokens,
            [property: JsonPropertyName("o")] long? PostTokens,
            [property: JsonPropertyName("m")] long? DurationMs,
            [property: JsonPropertyName("s")] string? Summary,
            [property: JsonPropertyName("h")] bool HasBoundary)
        {
            public static MirrorCompaction From(CompactionNote n) =>
                new(n.Trigger, n.PreTokens, n.PostTokens, n.DurationMs, n.Summary, n.HasBoundary);

            // A count the sender could not have produced (negative) is dropped
            // the way the parser drops one, so the far side cannot put a number
            // on screen this side's own parser would refuse.
            public CompactionNote ToNote() =>
                new(Trigger,
                    PreTokens is >= 0 ? PreTokens : null,
                    PostTokens is >= 0 ? PostTokens : null,
                    DurationMs is >= 0 ? DurationMs : null,
                    Summary ?? "",
                    HasBoundary);
        }

        // CB-330: the fields of a RelayedMessage, with short names like the rest
        // of the frame. Optional on MirrorTurn and omitted when null, so a frame
        // without a relay is byte for byte what it was; a receiver that predates
        // it ignores the unknown "k" and draws the turn's Text as a system line.
        public sealed record MirrorRelay(
            [property: JsonPropertyName("d")] int Kind,
            [property: JsonPropertyName("n")] string? Name,
            [property: JsonPropertyName("c")] string? Color,
            [property: JsonPropertyName("y")] string Type,
            [property: JsonPropertyName("v")] string Verb,
            [property: JsonPropertyName("p")] string Preview,
            [property: JsonPropertyName("f")] string FullText)
        {
            public static MirrorRelay From(RelayedMessage r) =>
                new((int)r.Kind, r.Name, r.Color, r.PayloadType, r.Verb, r.Preview, r.FullText);

            // A Kind this build does not know is read as Peer, the plainer row.
            public RelayedMessage ToRelayed() =>
                new(Kind == (int)RelayKind.Teammate ? RelayKind.Teammate : RelayKind.Peer,
                    Name, Color, Type ?? "", Verb ?? "", Preview ?? "", FullText ?? "");
        }

        // One mirrored turn as the turn(s) this side draws, keyed for dedupe.
        // Key is the row's uuid for its first turn and uuid#n for the n-th turn
        // of the same row in the same frame: one transcript row can map to
        // several turns (a row with several tags does), and keying by uuid alone
        // would keep the first and drop the rest.
        public sealed record MirroredRow(string? Key, ChatTurn Turn, string? Picture = null);

        public static List<MirroredRow> AdoptTurns(IEnumerable<MirrorTurn> turns)
        {
            var result = new List<MirroredRow>();
            var perUuid = new Dictionary<string, int>(StringComparer.Ordinal);

            void Add(string? uuid, ChatTurn turn, string? picture = null)
            {
                var key = uuid;
                if (uuid is not null)
                {
                    perUuid.TryGetValue(uuid, out var n);
                    perUuid[uuid] = n + 1;
                    if (n > 0) key = uuid + "#" + n;
                }

                result.Add(new MirroredRow(key, turn, picture));
            }

            foreach (var t in turns)
            {
                var at = t.At > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(t.At).ToLocalTime()
                    : DateTimeOffset.Now;

                // CB-356: Text is rebuilt from the note rather than trusted, so the
                // row's line and its fields cannot disagree.
                if (t.Compaction is { } compaction)
                {
                    var note = compaction.ToNote();
                    Add(t.Uuid, new ChatTurn
                    {
                        Role = ChatRole.System, Text = note.Line, IsComplete = true, At = at, Compaction = note
                    });
                    continue;
                }

                if (t.Relay is { } frame)
                {
                    var relay = frame.ToRelayed();
                    Add(t.Uuid, new ChatTurn
                    {
                        Role = ChatRole.System, Text = t.Text, IsComplete = true, At = at, Relay = relay
                    });
                    continue;
                }

                // An older Orbweaver on the far side sends the raw wrapper as a
                // user turn. Compact it here so the row looks the same whichever
                // end is newer.
                var role = RoleOf(t.Role);
                if (role == ChatRole.User && RelayedMessage.Classify(t.Text) is { } old)
                {
                    foreach (var relay in old.Relays)
                        Add(t.Uuid, new ChatTurn
                        {
                            Role = ChatRole.System, Text = relay.Line, IsComplete = true, At = at, Relay = relay
                        });

                    if (old.OwnText is not null)
                        Add(t.Uuid, new ChatTurn { Role = ChatRole.User, Text = old.OwnText, IsComplete = true, At = at });
                    continue;
                }

                Add(t.Uuid, new ChatTurn { Role = role, Text = t.Text, IsComplete = true, At = at, IsPicture = t.IsPicture == true }, t.Picture);
            }

            return result;
        }

        private static readonly JsonSerializerOptions TurnJson = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static byte[] EncodeTurns(IReadOnlyList<MirrorTurn> turns) =>
            Gzip(JsonSerializer.SerializeToUtf8Bytes(turns, TurnJson));

        public static IReadOnlyList<MirrorTurn>? DecodeTurns(byte[] payload)
        {
            try
            {
                return JsonSerializer.Deserialize<List<MirrorTurn>>(Gunzip(payload), TurnJson);
            }
            catch
            {
                return null;
            }
        }

        // The mapped rows of a transcript, as turns ready to send.
        //
        // Goes through CliChatFormat so it is the same Map a local panel uses —
        // that is what keeps the two from drifting.
        //
        // CB-552: pictureId, when given, names the picture a mapped turn carries (an image path in a reply, or a
        // Read result's inline bytes) as an id MEDIA will serve, or null for none. The parse stays pure: the
        // caller owns the disk, the scope gate and the store. Without it every frame is byte for byte as before.
        public static List<MirrorTurn> TurnsFrom(
            IEnumerable<string> lines, string cli, Func<ChatTurn, string?>? pictureId = null) =>
            MirroredTurnsFrom(lines, cli, pictureId).Select(t => t.Turn).ToList();

        // One turn as it goes on the wire, with whether the parser made it as a picture turn (ChatTurn.IsPicture).
        // That marker does not cross the link; the server keeps it beside the turn because the window's sizing and
        // the store's bound both need it, and neither may infer it from the text, which is the picture's file name.
        internal readonly record struct SentTurn(MirrorTurn Turn, bool IsPicture);

        internal static List<SentTurn> MirroredTurnsFrom(
            IEnumerable<string> lines, string cli, Func<ChatTurn, string?>? pictureId = null)
        {
            var source = string.Equals(cli, CliGrok, StringComparison.OrdinalIgnoreCase)
                ? SessionSource.Grok
                : string.Equals(cli, CliCodex, StringComparison.OrdinalIgnoreCase)
                    ? SessionSource.Codex
                    : SessionSource.ClaudeCode;

            var mapped = CliChatFormat.For(source).Map(SelectInterestingRows(lines, cli));

            var turns = new List<SentTurn>(mapped.Count);
            foreach (var r in mapped)
            {
                var picture = pictureId?.Invoke(r.Turn);

                // CB-552: a picture turn with no id (outside the scope a click would be served from, gone, not a
                // picture, or a server that offers none) has nothing to show on the near side but its caption, and
                // the caption repeats a path the reply's own text already carries as a link. Dropped whole, never sent
                // caption-only.
                if (picture is null && r.Turn.IsPicture) continue;

                turns.Add(new SentTurn(new MirrorTurn(
                    r.Turn.Role switch
                    {
                        ChatRole.User => "u",
                        ChatRole.System => "s",
                        _ => "a"
                    },
                    r.Turn.Text,
                    r.Uuid,
                    r.Turn.At.ToUnixTimeSeconds(),
                    r.Turn.Relay is { } relay ? MirrorRelay.From(relay) : null,
                    r.Turn.Compaction is { } note ? MirrorCompaction.From(note) : null,
                    picture,
                    r.Turn.IsPicture ? true : null), r.Turn.IsPicture));
            }

            return turns;
        }

        public static ChatRole RoleOf(string role) => role switch
        {
            "u" => ChatRole.User,
            "s" => ChatRole.System,
            _ => ChatRole.Assistant
        };

        public static byte[] PackRows(IReadOnlyList<string> rows) =>
            Gzip(Encoding.UTF8.GetBytes(string.Join("\n", rows)));

        public static List<string>? UnpackRows(byte[] payload)
        {
            try
            {
                var text = Encoding.UTF8.GetString(Gunzip(payload));
                return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            catch
            {
                return null;
            }
        }

        // --- prompts over the link (CB-307 addendum item 3) -------------------

        public const string KeyField = "key";

        // An ANSWER that is an action rather than an option: "commit" moves a
        // multi-select question on with its ticks kept. Pressed as Right, the
        // one way on QA saw work (capture 10 reached the Submit tab with the
        // ticks intact); Enter on the unnumbered Submit row was not tried, so
        // it is not what this does.
        public const string ActionField = "act";
        public const string ActionCommit = "commit";

        // Set to "1" on a HELLO reply by a Buddy that answers PROMPT and
        // ANSWER. A Buddy that predates them ignores those frames and never
        // replies, so a near side asks only a far side that said it can: a
        // missing field is "no", and a panel then offers the terminal instead
        // of waiting out a timeout.
        public const string PromptsField = "pr";

        // Whether a HELLO reply's fields say the far Buddy answers prompts.
        // No fields is "no", like a missing field.
        public static bool SaysItAnswersPrompts(IReadOnlyDictionary<string, string>? fields) =>
            fields is not null && fields.TryGetValue(PromptsField, out var v) && v == "1";
        public const string FingerprintField = "fp";

        // --- a file a chat linked to (CB-363) ----------------------------------
        //
        // A FILE request carries the session's route in `n` (base64, like every
        // other request that names a session) and the path as the frame's
        // PAYLOAD, not as a field: `p` is the payload's own key in this grammar,
        // so a path sent as a free-text `p=` would be read as an unhashed
        // payload and nulled. As the payload it is UTF-8, hash-checked, and
        // still spells `p=<b64 path>` on the wire.
        //
        // `have=<mtimeMs>-<size>` is optional: the near side's newest cached
        // copy. A far side whose file still has that stamp answers a bare
        // `OK same=1` and sends nothing else.
        //
        // The answer is an ordinary CHUNK transfer in PictureChunkBytes pieces,
        // every piece carrying `sz` (bytes), `mt` (mtime, Unix ms) and `x`
        // ("1" when the file has an executable bit), so a near side reports
        // progress from the first piece. A refusal is ERR with one of the
        // codes below — underscored, the spelling the ticket and the phone's
        // list_dir already use; BuildFrame only refuses `;` and `=`.

        // Set to "1" on a HELLO reply by a Buddy that serves FILE. Missing is
        // "no", the same rule as PromptsField, so a near side never sends a
        // request an older far side would leave to time out.
        public const string FilesField = "rf";
        public const string HaveField = "have";
        public const string SameField = "same";
        public const string SizeField = "sz";
        public const string MtimeField = "mt";
        public const string ExecField = "x";

        public const string ErrRateLimited = "rate_limited";
        public const string ErrBadFrame = "bad_frame";
        public const string ErrBusy = "busy";
        public const string ErrForbiddenPath = "forbidden_path";
        public const string ErrNotFound = "not_found";
        public const string ErrTooLarge = "too_large";
        public const string ErrUnreadable = "unreadable";

        // Never on the wire: what the near side says when the far side could
        // not be reached or never answered, as distinct from a refusal.
        public const string ErrUnreachable = "unreachable";

        // The largest file served. 50 MB is the ticket's proposal: a PDF or a
        // screenshot clears it many times over, and a far side never holds
        // more than one of these per peer (ErrBusy).
        public const long MaxFileBytes = 50L * 1024 * 1024;

        // How long the far side's disk half of one FILE may take before it
        // answers unreadable and frees the peer's slot; see
        // RemoteMirrorServer.FileDeadline for why a read can block for good.
        //
        // **It must stay below FetchTimeoutSeconds**, and a unit case pins
        // that. Nothing is sent until the disk half is done, and the near side
        // gives up after FetchTimeoutSeconds of silence, so a deadline at or
        // above it can never be seen: the user is told `unreachable` while the
        // far side is still reading, and a retry meets `busy`. It was 60 and
        // was exactly that. 15 is still far beyond an honest 50 MB local read.
        public const int FileReadDeadlineSeconds = 15;

        // Whether a HELLO reply's fields say the far Buddy serves FILE.
        public static bool SaysItServesFiles(IReadOnlyDictionary<string, string>? fields) =>
            fields is not null && fields.TryGetValue(FilesField, out var v) && v == "1";

        // The `have` stamp for a file of this mtime and size, and back.
        public static string FileStamp(long mtimeMs, long size) => $"{mtimeMs}-{size}";

        public static (long MtimeMs, long Size)? ParseFileStamp(string? stamp)
        {
            if (stamp is null || stamp.Length < 3) return null;
            var dash = stamp.IndexOf('-', 1);
            if (dash < 0) return null;
            return long.TryParse(stamp.AsSpan(0, dash), System.Globalization.NumberStyles.AllowLeadingSign,
                       System.Globalization.CultureInfo.InvariantCulture, out var mt)
                   && long.TryParse(stamp.AsSpan(dash + 1), System.Globalization.NumberStyles.None,
                       System.Globalization.CultureInfo.InvariantCulture, out var sz)
                ? (mt, sz)
                : null;
        }

        // --- pictures pasted into a remote chat (CB-583) -------------------------
        //
        // A PICS request is one message: the caption and one to MaxPictures pictures, as one
        // payload (PeerPictures.Encode) cut into PictureChunkBytes pieces. Every piece is a PICS
        // frame with the same id, `n` (the session's route, base64), `seq`, `of` and a hash; the
        // last carries `H`, the hash of the whole, exactly as a CHUNK answer does. The far side
        // answers once, when the last piece has landed: OK with how the line went, or ERR.
        //
        // OK carries `via` (typed or msg), `rej` for each picture that did not arrive
        // (PeerPictures.EncodeRejected), `pth` for the files it kept (PeerPictures.EncodePaths)
        // and `agent` as an INPUT's OK does. An ERR carries `code` and `msg`, and `rej` as well
        // when pictures were refused before the text failed. The code is an INPUT code
        // (no-session, reply-off, no-pane, type-failed, not-at-prompt, not-registered,
        // deliver-failed, bad-hash), or ErrBadPicture when there was nothing to type at all.
        //
        // Set to "1" on a HELLO reply by a Buddy that serves PICS. A missing flag is "no", the
        // rule PromptsField and FilesField follow, because a Buddy that predates the request
        // never answers one: its HandleAsync switch has no default case, so a near side that sent
        // anyway would wait out a timeout and then not know whether the text had gone.
        public const string PicturesField = "ps";

        public static bool SaysItTakesPictures(IReadOnlyDictionary<string, string>? fields) =>
            fields is not null && fields.TryGetValue(PicturesField, out var v) && v == "1";

        public const string RejectedField = "rej";
        public const string PathsField = "pth";

        // Nothing to type: the caption was empty and no picture was usable.
        public const string ErrBadPicture = "bad-picture";

        // The roster's `pic`: whether a session takes pictures. "yes" for a CLI session whose
        // reader opens a path; "desktop" for one Claude Desktop hosts, which takes text and not
        // pictures. Missing means the far Buddy does not say, and is read as no.
        public const string PicYes = "yes";
        public const string PicDesktop = "desktop";

        // How long the near side waits for the far side's one answer. Longer than an INPUT's:
        // 50 MB crosses before anything is typed.
        public const int PicsTimeoutSeconds = 120;

        // Bounds on what a PROMPT answer carries, so a screen full of
        // something odd cannot become a large frame or a panel of buttons.
        public const int MaxPromptOptions = 12;
        public const int MaxPromptText = 200;
        public const int MaxPromptTitle = 600;

        // A dialog as it crosses the link: the parsed options and, for an
        // AskUserQuestion form, its tabs — never the raw screen. Fp names
        // exactly this dialog, so an ANSWER can say which one it was chosen
        // from and the far side can refuse when the screen has moved on.
        public sealed record WirePrompt(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("options")] IReadOnlyList<WireOption> Options,
            [property: JsonPropertyName("fp")] string Fingerprint,
            [property: JsonPropertyName("tabs")] IReadOnlyList<WireTab>? Tabs = null,
            [property: JsonPropertyName("current")] int Current = -1,
            [property: JsonPropertyName("freeText")] string? FreeTextKey = null,
            [property: JsonPropertyName("chatAbout")] string? ChatAboutKey = null,
            // From QA's real captures (item3/): a multi-select question's
            // ticked keys and its unnumbered Submit row, and the Submit tab's
            // review — what it lists and its two options by label.
            [property: JsonPropertyName("multi")] bool MultiSelect = false,
            [property: JsonPropertyName("checked")] IReadOnlyList<string>? Checked = null,
            [property: JsonPropertyName("submitRow")] bool HasSubmitRow = false,
            [property: JsonPropertyName("review")] IReadOnlyList<WireReviewItem>? Review = null,
            [property: JsonPropertyName("submitKey")] string? SubmitAnswersKey = null,
            [property: JsonPropertyName("cancelKey")] string? CancelKey = null,
            [property: JsonPropertyName("cursor")] string? CursorKey = null,
            // CB-400: the rows of a screen that is not a question (the /mobile
            // overlay), so the near panel can draw what the far terminal shows.
            // Optional both ways: an older peer ignores the property and still
            // gets a working Close button, and a frame without it decodes as null.
            [property: JsonPropertyName("body")] IReadOnlyList<string>? Body = null,
            // CB-429: the dialog is a plan approval ("ready to execute"), and the plan the
            // far transcript's pending ExitPlanMode carries, or null when it has none to
            // give. Optional both ways, like Body: an older peer ignores them and shows
            // the options alone; a frame without them decodes as no plan approval.
            [property: JsonPropertyName("planApproval")] bool PlanApproval = false,
            [property: JsonPropertyName("plan")] string? Plan = null);

        public sealed record WireReviewItem(
            [property: JsonPropertyName("q")] string Question,
            [property: JsonPropertyName("a")] string Answer);

        public sealed record WireOption(
            [property: JsonPropertyName("key")] string Key,
            [property: JsonPropertyName("label")] string Label);

        public sealed record WireTab(
            [property: JsonPropertyName("name")] string Name,
            [property: JsonPropertyName("state")] string State);

        // What a screen offers, read the one way both sides agree on: a form if
        // it is one, otherwise a plain dialog, otherwise nothing.
        // call: the transcript's pending AskUserQuestion (CB-327), which supplies a
        // form's words where the screen could not, or null for the screen alone.
        internal static WirePrompt? PromptFromScreen(string? screen, AskFormTranscript.Call? call = null)
        {
            if (string.IsNullOrWhiteSpace(screen)) return null;

            if (AskFormTranscript.ReadForm(screen, call) is { } form) return Bounded(form);

            // The transcript says this screen is an AskUserQuestion (a call is pending and
            // the form footer is drawn) and neither form reader could place it. The screen's
            // own numbered reading is then the wrong thing to serve: it glues each label to
            // its description row and keeps one row of a wrapped title, and it looks
            // plausible (CB-407). Nothing is offered, and the person is sent to the terminal.
            // An overlay is not that: it has no numbered rows to glue, and reads as its own.
            var dialog = ChatTranscript.ParseDialog(screen);
            if (call is not null && dialog?.Body is null && AskFormTranscript.HasFormFooter(screen)) return null;

            return dialog is not null
                ? Bounded(new AskForm(dialog, Array.Empty<AskTab>(), -1, null, null)) is var bounded
                    ? bounded with { PlanApproval = AskFormTranscript.IsPlanApproval(dialog.Title) }
                    : null
                : null;
        }

        // CB-429: the plan-approval prompt, with the plan the far transcript holds for it
        // (null when it holds none: the card then says so rather than showing nothing).
        internal static WirePrompt? WithPlan(WirePrompt? prompt, string? transcriptPath) =>
            prompt is { PlanApproval: true }
                ? prompt with { Plan = BoundedPlan(PlanOf(transcriptPath)) }
                : prompt;

        private static string? PlanOf(string? transcriptPath) =>
            !string.IsNullOrEmpty(transcriptPath) && File.Exists(transcriptPath)
                ? AskFormTranscript.PendingPlan(TranscriptReader.TailLines(transcriptPath))
                : null;

        // CB-560: the prompt of a request the hook reported, on the same wire a screen-read
        // one uses. No frame changes: `fp` is the request's step hash, which the far side
        // only stores and echoes in ANSWER, and an approval is a plain dialog (options, no
        // tabs, no cursor), so a build that predates the hook reads it as it reads any other.
        internal static string CutNote(int hidden) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\n[cut: {hidden:N0} more characters not shown]");

        // "Yes, and don't ask again for ..." in either apostrophe: the options that grant beyond this one call.
        internal static bool IsStandingGrant(string label) =>
            label.Replace('\u2019', '\'').Contains("don't ask again", StringComparison.OrdinalIgnoreCase);

        internal static WirePrompt PromptFromRequest(AskRequest request)
        {
            var shown = AskPromptView.Display(request);

            // A peer must never see a cut version of what it is about to grant or run as if it
            // were whole. An approval's option whose label the wire would clip (a "don't ask
            // again" carries the exact rule granted for good) is left out, so the peer is
            // offered the options it can read in full and the rest stay at the terminal, and
            // a title the wire would clip says so in its last line rather than ending mid-command.
            if (request.Kind == AskRequest.PermissionKind)
                shown = shown with { Options = shown.Options.Where(o => o.Label.Length <= MaxPromptText).ToList() };
            if (shown.Title.Length > MaxPromptTitle)
            {
                // A peer that cannot see the whole request must not be able to grant anything for good
                // on it, however short the grant's own label is.
                shown = shown with { Options = shown.Options.Where(o => !IsStandingGrant(o.Label)).ToList() };
                // The note says how much is missing, so it is sized for the largest count first.
                var keep = MaxPromptTitle - CutNote(shown.Title.Length).Length;
                shown = shown with { Title = shown.Title[..keep] + CutNote(shown.Title.Length - keep) };
            }

            var form = request.Form is { } f
                ? f with { Prompt = shown }
                : new AskForm(shown, Array.Empty<AskTab>(), -1, null, null);
            var wire = Bounded(form, request.StepHash);
            return request.Kind == AskRequest.PermissionKind && request.Plan is not null
                ? wire with { PlanApproval = true, Plan = BoundedPlan(request.Plan) }
                : wire;
        }

        private static WirePrompt Bounded(AskForm form, string? fingerprint = null)
        {
            var title = Clip(form.Prompt.Title, MaxPromptTitle);
            var options = form.Prompt.Options.Take(MaxPromptOptions)
                .Select(o => new WireOption(o.Key, Clip(o.Label, MaxPromptText))).ToList();
            var wireTabs = form.Tabs.Take(MaxPromptOptions)
                .Select(t => new WireTab(Clip(t.Name, MaxPromptText), t.State.ToString().ToLowerInvariant())).ToList();
            var ticked = (form.Checked ?? Array.Empty<string>()).Where(k => options.Any(o => o.Key == k)).ToList();
            var review = (form.Review ?? Array.Empty<AskReviewItem>()).Take(MaxPromptOptions)
                .Select(r => new WireReviewItem(Clip(r.Question, MaxPromptText), Clip(r.Answer, MaxPromptText))).ToList();

            string? Known(string? key) => options.Any(o => o.Key == key) ? key : null;

            return new WirePrompt(title, options, fingerprint ?? PromptFingerprint(title, options, form.CurrentTab, ticked, wireTabs),
                wireTabs, form.CurrentTab, Known(form.FreeTextKey), Known(form.ChatAboutKey),
                form.MultiSelect, ticked, form.HasSubmitRow, review,
                Known(form.SubmitAnswersKey), Known(form.CancelKey), Known(form.CursorKey),
                BoundedBody(form.Prompt.Body));
        }

        // CB-400: an overlay's rows, held to what a peer will accept — at most MaxBodyLines
        // of MaxBodyChars each, the same bounds OverlayScreen.Read applies, so a hostile or
        // buggy far side cannot make this side draw an unbounded block. Null stays null: no
        // body is how an ordinary dialog says it is not an overlay.
        public const int MaxBodyLines = 60;
        public const int MaxBodyChars = 200;

        // What the last row says when the body was cut, at rows or at columns, so a reader is
        // never shown a screen that looks whole and is not. The reader (OverlayScreen.CutMarker)
        // uses the same text, and a test pins that. The marker rides one row beyond MaxBodyLines,
        // so a cut body is at most MaxBodyLines + 1 rows. A body already inside both bounds, a
        // marked one included, passes unchanged, so cutting at the reader, the encoder and the
        // decoder says it once.
        public const string BodyCutMarker = "… (more in the terminal)";

        private static IReadOnlyList<string>? BoundedBody(IReadOnlyList<string>? body)
        {
            if (body is null) return null;

            var marked = body.Count > 0 && body[^1] == BodyCutMarker;
            var content = marked ? body.Take(body.Count - 1).ToList() : body;
            var cut = marked || content.Count > MaxBodyLines || content.Any(l => l.Length > MaxBodyChars);
            if (!cut) return body.ToList();

            var rows = content.Take(MaxBodyLines).Select(l => Clip(l, MaxBodyChars)).ToList();
            rows.Add(BodyCutMarker);
            return rows;
        }

        // CB-429: a plan is prose of any length; held to what a frame and a panel can carry,
        // at both ends, and cut visibly rather than silently.
        public const int MaxPlanChars = 20000;
        public const string PlanCutMarker = "\n… (plan cut; the rest is in the terminal)";

        internal static string? BoundedPlan(string? plan)
        {
            if (string.IsNullOrWhiteSpace(plan)) return null;
            return plan.Length <= MaxPlanChars + PlanCutMarker.Length ? plan : plan[..MaxPlanChars] + PlanCutMarker;
        }

        private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];

        // The dialog's identity: its question, its options in order, and which
        // tab is showing. A different tab of the same form is a different
        // dialog, which is the point — an answer chosen for question 1 must not
        // land on question 2. Sixteen hex characters is ample to tell two
        // screens apart and short enough to go in a field.
        // The boxes ticked are part of it too: a tick is an answer, and a
        // panel that saw a box clear must not toggle it again once it is set.
        // So are the tabs' states: which tab is showing cannot be read (see
        // ParseAskForm), so any change in the bar counts as a different
        // dialog — strictly more refusals, never fewer.
        public static string PromptFingerprint(
            string title, IEnumerable<WireOption> options, int current, IEnumerable<string>? ticked = null,
            IEnumerable<WireTab>? tabs = null)
        {
            var text = title + "\u0001" + string.Join("\u0002", options.Select(o => o.Key + "\u0003" + o.Label))
                       + "\u0001" + current + "\u0001" + string.Join(",", ticked ?? Array.Empty<string>())
                       + "\u0001" + string.Join(",", (tabs ?? Array.Empty<WireTab>()).Select(t => t.State + ":" + t.Name));
            return Hash(Encoding.UTF8.GetBytes(text))[..16];
        }

        public static byte[] EncodePrompt(WirePrompt prompt) => JsonSerializer.SerializeToUtf8Bytes(prompt);

        public static WirePrompt? DecodePrompt(byte[]? bytes)
        {
            if (bytes is null) return null;
            try
            {
                var prompt = JsonSerializer.Deserialize<WirePrompt>(bytes);
                // The body is bounded on the way in as well as out (CB-400): this side
                // draws it, and the far side is not trusted to have kept to the limits.
                return prompt is { Title: not null, Options: not null, Fingerprint: not null }
                    ? prompt with { Body = BoundedBody(prompt.Body), Plan = BoundedPlan(prompt.Plan) }
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // --- plumbing ---------------------------------------------------------

        public static string Hash(byte[] bytes) =>
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        public static string Encode(string text) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        public static string? Decode(string encoded)
        {
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
            catch { return null; }
        }

        public static byte[] Gzip(byte[] raw)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(raw, 0, raw.Length);
            }

            return output.ToArray();
        }

        public static byte[] Gunzip(byte[] packed)
        {
            using var input = new MemoryStream(packed);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }

        // Short, and short on purpose: it is only ever correlating requests
        // within one relay's conversation, where a handful are in flight at
        // once. Hex so it can never grow a character the grammar cares about.
        public static string NewId() =>
            Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    }
}
