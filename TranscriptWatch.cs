using System.Text;

namespace Orbweaver
{
    // What a watched session's transcript becomes on the wire (CB-316,
    // frames-v4 `window`). Pure: parsed rows in, canonical window plaintexts
    // out. The parsers (ChatTranscript, CodexTranscript, GrokTranscript) stay
    // the authority on what a line is; this only numbers, cuts and chunks
    // their output, so the phone shows exactly what the chat panel shows.
    //
    // TranscriptWatcher owns the file and the timing; this owns every rule
    // the vectors pin, and the unit tests replay frames-v4-vectors.json's
    // window chunks through it byte for byte.
    internal static class TranscriptWatch
    {
        internal const int MaxWindowBytes = 48000;
        internal const int MaxLineBytes = 8000;
        internal const int BackfillLines = 200;
        private const string Ellipsis = "…";

        // CB-356: Kind, Body and BodyCut are set only on a compaction line, so
        // every other line, and every pinned vector, is byte for byte what it was.
        internal readonly record struct WireLine(
            string Role, string Text, long At, bool Error, bool Cut,
            string? Kind = null, string? Body = null, bool BodyCut = false,
            // CB-521 round 2 (frames-v21): the SHA-256 of the chat picture the desk will serve for this line, 64 lowercase
            // hex, written only on a Muse line that has one, so every other line is byte for byte what it was.
            string? Img = null);

        internal const string CompactionKind = "compaction";

        internal static string RoleOf(ChatRole role) => role switch
        {
            ChatRole.User => "user",
            ChatRole.Assistant => "assistant",
            _ => "system",
        };

        internal static WireLine From(ChatTurn turn)
        {
            var line = Line(RoleOf(turn.Role), turn.Text, turn.At.ToUnixTimeSeconds(), turn.IsError);
            if (turn.Compaction is not { } note) return line;

            // CB-356: text is the note's Line, so a phone that ignores kind shows
            // a muted aside that reads correctly. The summary rides as body,
            // under the same 8,000-byte cut as text: 76 of 77 real summaries are
            // over it, and the full text is on the desktop. Spreading it over
            // several lines would break "one line is one row of the parser's
            // output", which paging and the diff both lean on.
            if (!note.HasSummary) return line with { Kind = CompactionKind };
            var (body, cut) = CutText(note.Summary);
            return line with { Kind = CompactionKind, Body = body, BodyCut = cut };
        }

        internal static WireLine Line(string role, string text, long at, bool error = false)
        {
            var (kept, cut) = CutText(text);
            return new WireLine(role, kept, at, error, cut);
        }

        // A text over 8,000 UTF-8 bytes becomes its longest prefix ending on
        // a scalar boundary of at most 7,997 bytes, plus U+2026 (3 bytes).
        // Bytes, not chars: C# counts UTF-16 units and Swift grapheme
        // clusters, and the two disagree on exactly the text that matters.
        internal static (string Text, bool Cut) CutText(string text) => CutText(text, MaxLineBytes);

        // The same cut at another limit, which is how a Muse row's `detail` is held to 200 bytes (frames-v21).
        internal static (string Text, bool Cut) CutText(string text, int maxBytes)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= maxBytes) return (text, false);
            var keep = maxBytes - Encoding.UTF8.GetByteCount(Ellipsis);
            // Back to a scalar boundary. A .NET string encodes to valid UTF-8,
            // so at most three continuation bytes precede a lead byte; no floor
            // is needed below 7,997.
            while ((bytes[keep] & 0xC0) == 0x80) keep--;
            return (Encoding.UTF8.GetString(bytes, 0, keep) + Ellipsis, true);
        }

        internal static string LineJson(WireLine l)
        {
            var json = new CanonicalJson().Str("role", l.Role).Str("text", l.Text).Num("at", l.At)
                .Flag("error", l.Error).Flag("cut", l.Cut);
            if (l.Img is { } img) json = json.Str("img", img);
            if (l.Kind is { } kind) json = json.Str("kind", kind);
            if (l.Body is { } body) json = json.Str("body", body).Flag("body_cut", l.BodyCut);
            return json.ToString();
        }

        private static string Header(string sessionId, long fromLine, long total, bool live, bool reset) =>
            "{\"t\":\"window\",\"session_id\":" + CanonicalJson.Quote(sessionId)
            + ",\"from_line\":" + fromLine + ",\"total\":" + total + ",\"live\":" + (live ? "true" : "false")
            + (reset ? ",\"reset\":true" : "") + ",\"lines\":[";

        internal static string Window(string sessionId, long fromLine, long total, bool live, bool reset, IEnumerable<string> lineJsons) =>
            Header(sessionId, fromLine, total, live, reset) + string.Join(",", lineJsons) + "]}";

        // Greedy, in order: a line joins the open window while the canonical
        // window stays within 48,000 bytes, else it opens the next one, so
        // every window but the last is maximal. A single line always fits an
        // empty window (8,000-byte cap). reset rides only on the first.
        internal static List<string> Chunk(string sessionId, long first, long total, bool live, IReadOnlyList<WireLine> lines, bool reset = false)
        {
            var windows = new List<string>();
            var open = new List<string>();
            var start = first;
            var size = 0;
            foreach (var raw in lines)
            {
                var line = FitAlone(raw, sessionId, total, live, reset);
                var json = LineJson(line);
                var bytes = Encoding.UTF8.GetByteCount(json);
                var firstReset = reset && windows.Count == 0;
                var header = Encoding.UTF8.GetByteCount(Header(sessionId, start, total, live, firstReset)) + 2;   // + "]}"
                var trial = header + size + (open.Count > 0 ? 1 : 0) + bytes;
                if (open.Count > 0 && trial > MaxWindowBytes)
                {
                    windows.Add(Window(sessionId, start, total, live, firstReset, open));
                    start += open.Count;
                    open = [json];
                    size = bytes;
                }
                else
                {
                    size += (open.Count > 0 ? 1 : 0) + bytes;
                    open.Add(json);
                }
            }
            windows.Add(Window(sessionId, start, total, live, reset && windows.Count == 0, open));
            return windows;
        }

        // The 8,000-byte cap is on the text, but a window's budget is on its
        // escaped JSON, and the escaper writes a control character as six bytes:
        // 8,000 bytes of them would be a 48,000-byte line no window could hold
        // (CB-316). A line that cannot fit an empty window on its own is cut
        // further, on a scalar boundary, until it does — so the contract's "a
        // single line always fits an empty window" holds after escaping too.
        // The header is measured with a 20-digit from_line, the widest one.
        internal static WireLine FitAlone(WireLine line, string sessionId, long total, bool live, bool reset)
        {
            var room = MaxWindowBytes - Encoding.UTF8.GetByteCount(Header(sessionId, long.MaxValue, total, live, reset)) - 2;
            if (Encoding.UTF8.GetByteCount(LineJson(line)) <= room) return line;

            // CB-356: a compaction line's body goes before its text. The text is
            // the row's one-line label, the body the part the desktop still has.
            if (line.Body is { Length: > 0 } fullBody)
            {
                var body = line.BodyCut ? fullBody[..^1] : fullBody;
                int blo = 0, bhi = body.Length - 1;
                while (blo < bhi)
                {
                    var mid = (blo + bhi + 1) / 2;
                    var candidate = line with { Body = Prefix(body, mid) + Ellipsis, BodyCut = true };
                    if (Encoding.UTF8.GetByteCount(LineJson(candidate)) <= room) blo = mid; else bhi = mid - 1;
                }
                line = line with { Body = (blo == 0 ? "" : Prefix(body, blo)) + Ellipsis, BodyCut = true };
                if (Encoding.UTF8.GetByteCount(LineJson(line)) <= room) return line;
            }

            // A cut text always ends with the ellipsis CutText appended.
            var text = line.Cut ? line.Text[..^1] : line.Text;
            // At least one character always fits (a window's header is a few
            // hundred bytes, one escaped character at most six), and the whole
            // text never does, or this line would have fit to begin with.
            int lo = 1, hi = text.Length - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                var candidate = line with { Text = Prefix(text, mid) + Ellipsis, Cut = true };
                if (Encoding.UTF8.GetByteCount(LineJson(candidate)) <= room) lo = mid; else hi = mid - 1;
            }
            return line with { Text = Prefix(text, lo) + Ellipsis, Cut = true };
        }

        // The first n UTF-16 units (1 <= n < length), backed off a split surrogate pair.
        private static string Prefix(string text, int n) =>
            char.IsHighSurrogate(text[n - 1]) ? text[..(n - 1)] : text[..n];

        // The last 200 lines, or all of them when there are fewer.
        internal static List<string> Backfill(string sessionId, IReadOnlyList<WireLine> all, bool reset = false)
        {
            var from = Math.Max(0, all.Count - BackfillLines);
            return Chunk(sessionId, from, all.Count, live: false, Slice(all, from, all.Count), reset);
        }

        // Up to 200 lines ending at line before-1; before beyond total is
        // clamped to it. The caller has already refused before < 1.
        internal static List<string> Page(string sessionId, IReadOnlyList<WireLine> all, long before)
        {
            var end = (int)Math.Min(before, all.Count);
            var from = Math.Max(0, end - BackfillLines);
            return Chunk(sessionId, from, all.Count, live: false, Slice(all, from, end));
        }

        internal static List<string> Tail(string sessionId, IReadOnlyList<WireLine> all, int fromIndex) =>
            Chunk(sessionId, fromIndex, all.Count, live: true, Slice(all, fromIndex, all.Count));

        private static List<WireLine> Slice(IReadOnlyList<WireLine> all, int from, int to)
        {
            var list = new List<WireLine>(Math.Max(0, to - from));
            for (var i = from; i < to; i++) list.Add(all[i]);
            return list;
        }

        // Restate: the last row sent changed in place (with or without rows
        // after it), so the tail starts at that row's own index.
        internal enum Change { None, Tail, Restate, Reset }

        // Rows are append-only (frames-v4 window.rules): a count that did not
        // grow sends nothing, one that grew sends the new rows, and one that
        // shrank — or a first row that is no longer the one sent — means the
        // file was truncated or replaced, which is a reset backfill.
        //
        // Two refinements from CB-316's QA round. Rows are compared by what the
        // phone draws, never by `at`: every parser falls back to "now" for a
        // row with no timestamp, so the same row parsed twice differs in time
        // and an Equals compare reset on every change. And the last row sent
        // is compared too: Grok's parser coalesces streamed chunks into one
        // turn, so that row grows in place without the count moving. That is
        // a Restate — a live tail from the row's own index, which the phone
        // replaces by index — not a reset: a reset is a 200-line backfill
        // every 250 ms while a turn streams, and drops everything the phone
        // holds (PM decision, final). Reset stays for a shrink or a changed
        // first row.
        internal static Change Diff(int heldCount, WireLine? heldFirst, IReadOnlyList<WireLine> now, WireLine? heldLast = null)
        {
            if (now.Count < heldCount) return Change.Reset;
            if (heldCount > 0 && heldFirst is { } first && !Same(first, now[0])) return Change.Reset;
            if (heldCount > 0 && heldLast is { } last && !Same(last, now[heldCount - 1])) return Change.Restate;
            return now.Count > heldCount ? Change.Tail : Change.None;
        }

        // The same row as far as the diff is concerned: role and text, exactly
        // frames-v4's window.diff_rule (Mobile #31). Not `at` (see Diff); and
        // cut follows from the text, so it needs no compare of its own.
        //
        // CB-356: kind and body too. A boundary line whose summary arrives in a
        // later read keeps the same text, so without the body the phone would
        // never be sent the summary. Both are null on every other line, so the
        // rule there is unchanged.
        //
        // CB-552 (frames-v25): img too. A picture line's text is always empty, so a file that changed under the
        // same path changes nothing else, and without the hash the phone would keep asking for the old picture.
        // Null on every line without a picture, so the rule there is unchanged.
        internal static bool Same(WireLine a, WireLine b) =>
            a.Role == b.Role && a.Text == b.Text && a.Kind == b.Kind && a.Body == b.Body && a.Img == b.Img;

        // CB-552 (frames-v25 desk.stable): the watcher's rule, every row compared. Diff above looks only at the
        // first and last row sent, which was enough while rows were append-only and only the last could grow. A
        // picture line is not: one appears mid-thread when its file becomes offerable, its hash changes when the
        // file does, and it goes when the file does. So: a shrink or a changed first row is a reset backfill, as
        // before; otherwise the tail runs from the first row that differs (a restate the phone replaces by index),
        // or from the old count when rows were only appended; nothing differs and nothing is new, nothing. A
        // restated last row, the Grok case Diff exists for, comes out exactly as it did.
        internal static (Change Kind, int From) DiffRows(IReadOnlyList<WireLine> held, IReadOnlyList<WireLine> now)
        {
            if (now.Count < held.Count) return (Change.Reset, 0);
            if (held.Count > 0 && !Same(held[0], now[0])) return (Change.Reset, 0);
            for (var i = 1; i < held.Count; i++)
                if (!Same(held[i], now[i])) return (Change.Restate, i);
            return now.Count > held.Count ? (Change.Tail, held.Count) : (Change.None, 0);
        }

        // Where the window a change produces starts: the previous count, or
        // one before it for a restated last row. Null for none and reset.
        internal static int? Start(Change change, int heldCount) => change switch
        {
            Change.Tail => heldCount,
            Change.Restate => heldCount - 1,
            _ => null,
        };
    }
}
