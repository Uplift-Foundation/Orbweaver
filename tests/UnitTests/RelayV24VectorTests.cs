using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-363: the desk's half of frames-v24 (opening a chat file link from the phone), replayed against the committed
/// frames-v24-vectors.json, copied from Orbweaver-Mobile feature/open-file-links-from-phone whose independent check is
/// check_v24_vectors.py. Every request is parsed by the shipped parser; the transfers are served by RelayFileServe over
/// a model disk holding the vectors' bytes and compared window by window; every refusal case runs through RelayRemote's
/// handler over a model desk built from its facts; the policy table goes through FileLinkPolicy and the desk's why; the
/// accept table runs through the stand-in phone's PhoneFileTransfer; every sealed box is opened, written again and its
/// ck checked; and the planted strings are looked for in every field the relay reads. The offer, cache and copy tables
/// are the phones' to prove and are not read.
/// </summary>
public class RelayV24VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v24-vectors.json"))).RootElement;
    private static readonly JsonElement C = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v24.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static string? Opt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly string Session = Str(In, "session_id");
    private static readonly long Mtime = In.GetProperty("mtime_ms").GetInt64();
    private const string Ref = "01JCE0FILE00000000000000A1";

    [Fact]
    public void The_contract_limits_and_sentences_are_the_desks()
    {
        Assert.Equal(24, V.GetProperty("version").GetInt32());
        var l = C.GetProperty("limits");
        Assert.Equal(FileFrames.MaxBytes, l.GetProperty("max_file_bytes").GetInt64());
        Assert.Equal(FileFrames.MaxWindowBytes, l.GetProperty("max_window_plaintext_bytes").GetInt32());
        Assert.Equal(FileFrames.MaxWindowsPerRequest, l.GetProperty("max_windows_per_request").GetInt32());
        Assert.Equal(BrowseLimits.MaxPathBytes, l.GetProperty("max_path_bytes").GetInt32());
        Assert.Equal(FileFrames.MaxStampChars, l.GetProperty("max_stamp_chars").GetInt32());
        Assert.Equal(BrowseLimits.RateBurst, l.GetProperty("rate_burst").GetInt32());
        Assert.Equal(BrowseLimits.RateIntervalMs, l.GetProperty("rate_interval_ms").GetInt32());
        Assert.Equal(PhoneFileTransfer.MaxFileBytes, l.GetProperty("max_file_bytes").GetInt64());
        Assert.Equal(FileFrames.Cap, Str(C.GetProperty("caps"), "name"));
        var why = C.GetProperty("not_openable_why");
        Assert.Equal((FileFrames.ExecutableWhy, FileFrames.KindWhy, FileFrames.OtherWhy), (Str(why, "executable"), Str(why, "kind"), Str(why, "other")));
        // The order the handler and RelayFileServe check in, as their comments number it.
        Assert.Equal(new[]
            {
                RelayReplies.RateLimited, RelayReplies.BadFrame, RelayReplies.UnknownSession, FileFrames.Busy, RelayReplies.ForbiddenPath,
                FileFrames.NotFound, FileFrames.TooLarge, FileFrames.NotOpenable, FileFrames.Changed, RelayReplies.Unreadable,
            },
            C.GetProperty("refusal_order").GetProperty("steps").EnumerateArray().Select(s => Str(s, "code")).ToArray());
    }

    // ---- caps -------------------------------------------------------------------------------

    [Fact]
    public void Every_caps_case_is_written_by_the_desk()
    {
        var p = V.GetProperty("caps").GetProperty("plaintexts");
        Assert.Equal(Str(p, "open-file"), BrowseFrames.CapsFor(false, openFile: true));
        Assert.Equal(Str(p, "without"), BrowseFrames.CapsFor(false));
        Assert.Equal(Str(p, "every-name"), BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true,
            museChat: true, museSend: true, openFile: true));
    }

    // ---- requests ---------------------------------------------------------------------------

    [Fact]
    public void Every_request_parses_as_the_vectors_say_and_a_bad_frame_names_the_session_only_when_it_may()
    {
        foreach (var c in V.GetProperty("requests").EnumerateArray())
        {
            var name = Str(c, "name");
            var r = Assert.IsType<FileRequest>(RelayRequests.Parse(J(Str(c, "plaintext")), "R"));
            Assert.True((Str(c, "reads") == "ok") == r.ShapeOk, name);
            Assert.True(Opt(c, "err_session_id") == r.SessionId, name);
        }
        Assert.Equal(36, V.GetProperty("requests").GetArrayLength());
    }

    // ---- transfers, served by the desk over a model disk ------------------------------------

    private const string App = "/Users/dev/Source/app";

    private static byte[] BigBytes() =>
        Enumerable.Range(0, 9375).SelectMany(i => SHA256.HashData(Encoding.ASCII.GetBytes($"cb363-file-{i}"))).ToArray();

    private static PeerFileEnv DiskWith(string path, byte[] bytes, long? statSize = null, bool exec = false)
    {
        var fs = new FakeBrowseFileSystem("/Users/dev", false, ["/", "/Users"], ["/System"])
            .Add("/").Add("/Users").Add("/Users/dev").Add("/Users/dev/Source").Add(App).Add(App + "/docs")
            .Add("/Users/dev/Other").Add("/Users/dev/Other/x.pdf", BrowseKind.File);
        var parent = path[..path.LastIndexOf('/')];
        if (fs.Lookup(parent[..parent.LastIndexOf('/')], parent[(parent.LastIndexOf('/') + 1)..]) is null) fs.Add(parent);
        fs.Add(path, BrowseKind.File);
        var reader = new RelayV24Tests.Reader { MtimeMs = Mtime, StatSize = statSize };
        reader.Files[path] = bytes;
        if (exec) reader.Exec.Add(path);
        return new PeerFileEnv(new BrowseSettings([], false), fs, reader);
    }

    private static List<string> Served(string reference, string request, PeerFileEnv env)
    {
        var q = (FileRequest)RelayRequests.Parse(J(request), reference)!;
        var o = RelayFileServe.Serve(reference, q.Path!, q.FromByte, q.Stamp, App, env);
        Assert.Null(o.Err);
        var windows = new List<string>();
        var offset = 0;
        foreach (var (from, count) in FileFrames.Plan(reference, o.Stamp, o.Total, o.From))
        {
            windows.Add(FileFrames.Window(reference, o.Stamp, o.Total, from, o.Bytes.AsSpan(offset, count)));
            offset += count;
        }
        return windows;
    }

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Fact]
    public void The_big_transfer_is_served_batch_by_batch_and_resumed_to_the_vectors_bytes()
    {
        var big = V.GetProperty("transfers").GetProperty("big");
        var bytes = BigBytes();
        Assert.Equal(Str(big.GetProperty("bytes"), "sha256"), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        var env = DiskWith(Str(In, "path"), bytes);

        foreach (var batch in big.GetProperty("batches").EnumerateArray().Append(big.GetProperty("resume")))
        {
            var served = Served(Str(batch, "ref"), Str(batch, "request"), env);
            var want = batch.GetProperty("windows").EnumerateArray().ToList();
            Assert.Equal(want.Count, served.Count);
            for (var i = 0; i < want.Count; i++)
            {
                var w = J(served[i]);
                Assert.Equal(want[i].GetProperty("from_byte").GetInt64(), w.GetProperty("from_byte").GetInt64());
                Assert.Equal(want[i].GetProperty("frame_bytes").GetInt32(), Encoding.UTF8.GetByteCount(served[i]));
                Assert.Equal(Str(want[i], "frame_sha256"), Sha(served[i]));
                Assert.Equal(Str(big, "stamp"), Str(w, "stamp"));
            }
        }
    }

    [Fact]
    public void The_small_and_empty_transfers_and_file_same_are_the_desks_bytes()
    {
        var t = V.GetProperty("transfers");
        var small = t.GetProperty("small");
        var smallBytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("A small report.\n", 40)));
        Assert.Equal(Str(small.GetProperty("bytes"), "sha256"), Convert.ToHexString(SHA256.HashData(smallBytes)).ToLowerInvariant());
        Assert.Equal(small.GetProperty("windows").EnumerateArray().Select(w => w.GetString()!),
            Served(Str(small, "ref"), Str(small, "request"), DiskWith(App + "/notes.txt", smallBytes)));

        var empty = t.GetProperty("empty");
        Assert.Equal(empty.GetProperty("windows").EnumerateArray().Select(w => w.GetString()!),
            Served(Str(empty, "ref"), Str(empty, "request"), DiskWith(App + "/empty.txt", [])));

        var same = t.GetProperty("file_same");
        var q = (FileRequest)RelayRequests.Parse(J(Str(same, "request")), Ref)!;
        Assert.True(RelayFileServe.Serve(Ref, q.Path!, 0, q.Stamp, App, DiskWith(Str(In, "path"), BigBytes())).Same);
        Assert.Equal(Str(same, "reply"), RelayReplies.Ok(Ref, FileFrames.Same, Session));
    }

    // ---- the refusal order, through the real handler over a model desk ------------------------

    private sealed class Sent : IRemoteSender
    {
        public readonly List<string> Replies = [];
        public int Windows;
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add(plaintext); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool FileWindow(string phoneId, string reference, string plaintext) { Interlocked.Increment(ref Windows); return true; }
    }

    private sealed class KindReader(RelayV24Tests.Reader inner, PeerFileKind kind) : IPeerFileSource
    {
        public PeerFileStat Stat(string canonical) =>
            kind == PeerFileKind.Regular ? inner.Stat(canonical) : new PeerFileStat(kind, 0, 0, false);
        public Stream? Open(string canonical) => inner.Open(canonical);
    }

    [Fact]
    public async Task Every_refusal_case_is_answered_by_the_handler_in_the_contracts_order()
    {
        var defaults = V.GetProperty("refusals").GetProperty("defaults");
        foreach (var c in V.GetProperty("refusals").GetProperty("cases").EnumerateArray())
        {
            var name = Str(c, "name");
            var f = c.GetProperty("facts");
            bool B(string k) => (f.TryGetProperty(k, out var v) ? v : defaults.GetProperty(k)).GetBoolean();
            string? S(string k) => f.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.Null ? null : v.GetString()) : Opt(defaults, k);
            long N(string k) => (f.TryGetProperty(k, out var v) ? v : defaults.GetProperty(k)).GetInt64();

            var policy = S("policy")!;
            var file = App + "/docs/" + (policy == "kind" ? "run.sh" : "report.pdf");
            var path = B("in_scope") ? file : "/Users/dev/Other/x.pdf";
            var size = N("size");

            var reader = new RelayV24Tests.Reader { MtimeMs = Mtime, StatSize = size };
            reader.Files[file] = [];
            reader.Files["/Users/dev/Other/x.pdf"] = [];
            if (policy == "executable") reader.Exec.Add(file);
            var reads = B("read_ok");
            reader.OpenOverride = _ => reads ? new RelayV24Tests.SizedStream(size) : null;
            var kind = S("kind") switch
            {
                "regular" => PeerFileKind.Regular, "missing" => PeerFileKind.Missing, "folder" => PeerFileKind.Directory, _ => PeerFileKind.Other,
            };
            var fs = new FakeBrowseFileSystem("/Users/dev", false, ["/", "/Users"], ["/System"])
                .Add("/").Add("/Users").Add("/Users/dev").Add("/Users/dev/Source").Add(App).Add(App + "/docs")
                .Add("/Users/dev/Other").Add("/Users/dev/Other/x.pdf", BrowseKind.File).Add(file, BrowseKind.File);
            var gate = new ManualResetEventSlim();
            var opens = 0;
            IPeerFileSource source = new KindReader(reader, kind);
            if (B("busy"))
            {
                reader.Files[App + "/docs/held.pdf"] = [];
                fs.Add(App + "/docs/held.pdf", BrowseKind.File);
                var inner = reader.OpenOverride;
                reader.OpenOverride = p => { if (p.EndsWith("held.pdf", StringComparison.Ordinal)) { Interlocked.Increment(ref opens); gate.Wait(); } return inner(p); };
            }

            var sent = new Sent();
            var now = DateTimeOffset.FromUnixTimeSeconds(1794111792);
            var seams = new RelayRemote.Seams(
                () => now, _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null),
                    (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                _ => { })
            {
                Browse = new RelayRemote.BrowseSeams(fs, () => new BrowseSettings([], false), TimeSpan.FromSeconds(5)) { Files = source },
            };
            var remote = new RelayRemote(seams, sent, new NonceWindow());
            remote.OnStatuses([(Session, new SessionStatus { Source = SessionSource.ClaudeCode, Cwd = App })]);

            if (!B("rate_ok"))
                for (var i = 0; i < BrowseLimits.RateBurst; i++) await remote.HandleAsync("ph", [], new FileRequest("x" + i, null, null, 0, null, false));
            Task? held = null;
            if (B("busy"))
            {
                held = remote.HandleAsync("ph", [], new FileRequest("held", Session, App + "/docs/held.pdf", 0, null, true));
                while (Volatile.Read(ref opens) == 0) await Task.Delay(1);
            }
            sent.Replies.Clear();

            var request = new FileRequest(Ref, B("local") ? Session : "gone", B("shape_ok") ? path : null, N("from_byte"), S("stamp_sent"), B("shape_ok"));
            await remote.HandleAsync("ph", [], request);
            gate.Set();
            if (held is not null) await held;

            var reply = Str(c, "reply");
            if (reply == "windows")
            {
                Assert.True(sent.Replies.Count == 0, $"{name}: {string.Join(" ", sent.Replies)}");
                Assert.True(sent.Windows > 0, name);
                continue;
            }
            var body = J(Assert.Single(sent.Replies.Where(r => J(r).GetProperty("ref").GetString() == Ref)));
            var code = reply == "file_same" ? FileFrames.Same : reply;
            Assert.True(code == Str(body, "code"), $"{name}: wanted {code}, got {Str(body, "code")}");
        }
    }

    // ---- the policy table -------------------------------------------------------------------

    [Fact]
    public void Every_policy_row_is_the_desks_verdict_and_reply()
    {
        foreach (var p in V.GetProperty("policy").EnumerateArray())
        {
            var path = Str(p, "path");
            var windows = path.Length > 1 && path[1] == ':';
            var link = new FileLink(path, windows);
            var facts = new FileFacts(true, false, p.GetProperty("executable").GetBoolean(), Opt(p, "target"));
            var verdict = FileLinkPolicy.Decide(link, facts, windows);
            var want = Str(p, "verdict");
            if (want == "open")
            {
                Assert.True(verdict.Action == FileLinkAction.Open, Str(p, "name"));
                continue;
            }
            Assert.NotEqual(FileLinkAction.Open, verdict.Action);
            var why = RelayFileServe.WhyFor(link, facts, verdict);
            Assert.Equal(Str(C.GetProperty("not_openable_why"), want), why);
            Assert.Equal(Str(p, "reply"), RelayReplies.Err(Ref, FileFrames.NotOpenable, Session, why));
        }
    }

    // ---- the phone's acceptance table, through the stand-in phone -----------------------------

    [Fact]
    public void Every_accept_case_is_what_the_stand_in_phone_decides()
    {
        foreach (var a in V.GetProperty("accept").EnumerateArray())
        {
            var o = a.GetProperty("outstanding");
            var phone = new PhoneFileTransfer(Session, Str(In, "path"), o.GetProperty("from_byte").GetInt64(), Opt(o, "stamp"));
            phone.Sent(Str(o, "ref"));
            var step = PhoneFileTransfer.Step.Continue;
            foreach (var w in a.GetProperty("windows").EnumerateArray())
            {
                step = phone.Accept(J(w.GetString()!));
                if (step == PhoneFileTransfer.Step.Failed) break;
            }
            var got = step switch
            {
                PhoneFileTransfer.Step.Complete => "complete",
                PhoneFileTransfer.Step.Failed => "dropped",
                PhoneFileTransfer.Step.BatchDone => "next-batch",
                _ => "waiting",
            };
            Assert.True(Str(a, "result") == got, $"{Str(a, "name")}: wanted {Str(a, "result")}, got {got}");
        }
    }

    // ---- the sealed boxes -------------------------------------------------------------------

    private static readonly JsonElement SealedIn = V.GetProperty("sealed").GetProperty("inputs");
    private static readonly byte[] Key = Convert.FromHexString(Str(SealedIn, "session_key_epoch0"));
    private static readonly byte[] CkKey = Convert.FromHexString(Str(SealedIn, "ck_key"));

    [Fact]
    public void Every_sealed_box_opens_and_is_written_again_by_the_desk_and_each_ck_is_the_one_the_desk_uses()
    {
        var desk = Str(SealedIn, "desktop_id");
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        Assert.Equal(7, boxes.Count);
        foreach (var box in boxes)
        {
            var name = Str(box, "name");
            var plaintext = Str(box, "plaintext");
            var direction = Str(box, "from") == desk ? DesktopToPhone : PhoneToDesktop;
            var aad = Convert.FromHexString(Str(box, "aad"));
            Assert.Equal(Aad(Str(box, "from"), Str(box, "to"), Str(box, "class")), aad);
            Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(Key, Str(box, "ct"), aad, direction)!));
            Assert.Equal(Str(box, "ct"), Seal(Key, Convert.FromHexString(Str(box, "nonce")), Encoding.UTF8.GetBytes(plaintext), aad));

            var p = J(plaintext);
            var t = Str(p, "t");
            var expected = t switch
            {
                "caps" => Ck(CkKey, BrowseFrames.CapsCk),
                "file" => Ck(CkKey, FileFrames.CkFor(Str(p, "ref"))),
                FileFrames.RequestType => "",
                _ => Opt(p, "session_id") is { } sid ? Ck(CkKey, sid) : "",
            };
            Assert.True(expected == Str(box, "ck"), $"{name}: ck");
            if (t == "file") Assert.Equal("chat", Str(box, "class"));
            if (t == "ok") Assert.Equal(plaintext, RelayReplies.Ok(Str(p, "ref"), Str(p, "code"), Str(p, "session_id")));
            else if (t == "err") Assert.Equal(plaintext, RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Opt(p, "session_id"), Opt(p, "why")));
            else if (t == "caps") Assert.Contains(plaintext, V.GetProperty("caps").GetProperty("plaintexts").EnumerateObject().Select(o => o.Value.GetString()));
            else if (t == FileFrames.RequestType) Assert.True(((FileRequest)RelayRequests.Parse(p, "r")!).ShapeOk);
        }
    }

    [Fact]
    public void The_relay_reads_none_of_the_planted_strings_in_any_envelope_field()
    {
        var planted = V.GetProperty("sealed").GetProperty("planted").EnumerateArray().Select(p => p.GetString()!).ToList();
        Assert.NotEmpty(planted);
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        // The positive control: each planted string really is carried somewhere sealed, in a plaintext, inside a file
        // window's decoded bytes, or in a transfer's request (whose box is the one file_request box).
        var carried = boxes.Select(b => Str(b, "plaintext"))
            .Concat(boxes.Select(b => J(Str(b, "plaintext"))).Where(p => Str(p, "t") == "file")
                .Select(p => Encoding.UTF8.GetString(PhoneFileTransfer.Decode(Str(p, "data"))!)))
            .Concat(V.GetProperty("transfers").EnumerateObject().Select(t => Opt(t.Value, "request") ?? ""))
            .ToList();
        foreach (var s in planted)
        {
            Assert.Contains(carried, c => c.Contains(s, StringComparison.Ordinal));
            foreach (var b in boxes)
                foreach (var field in new[] { "from", "to", "class", "push", "ck", "aad", "nonce" })
                {
                    var seen = b.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                    Assert.DoesNotContain(s, seen, StringComparison.Ordinal);
                    Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)), seen, StringComparison.Ordinal);
                }
        }
    }
}
