using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-363 (frames-v24): file_request's shape, the window chunker, the caps name, and the desk's steps 5 to 10 over the
// folder picker's model filesystem. Every refusal sits beside a control the same settings serve. The real disk is
// tests/IntegrationTests' RelayFileServeDiskTests.
public class RelayV24Tests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    // ---- the request's shape --------------------------------------------------------------

    [Theory]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0}""", 0L, null)]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"17-5"}""", 0L, "17-5")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":40,"stamp":"-17-5"}""", 40L, "-17-5")]
    public void A_well_formed_request_parses(string frame, long from, string? stamp)
    {
        var r = Assert.IsType<FileRequest>(RelayRequests.Parse(J(frame), "R"));
        Assert.Equal(new FileRequest("R", "s", "/a/x.pdf", from, stamp, true), r);
    }

    [Theory]
    [InlineData("""{"t":"file_request","path":"/a/x.pdf","from_byte":0}""", null)]
    [InlineData("""{"t":"file_request","session_id":"","path":"/a/x.pdf","from_byte":0}""", null)]
    [InlineData("""{"t":"file_request","session_id":7,"path":"/a/x.pdf","from_byte":0}""", null)]
    [InlineData("""{"t":"file_request","session_id":"s","from_byte":0}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"","from_byte":0}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/\u0007.pdf","from_byte":0}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/\u202Efdp.exe","from_byte":0}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf"}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":-1}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":1.5}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":"0"}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":4}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":5}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"+17-5"}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"17-"}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"17 -5"}""", "s")]
    [InlineData("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"99999999999999999999-5"}""", "s")]
    public void A_shape_fault_parses_to_a_request_the_handler_refuses(string frame, string? sid)
    {
        var r = Assert.IsType<FileRequest>(RelayRequests.Parse(J(frame), "R"));
        Assert.False(r.ShapeOk);
        Assert.Null(r.Path);
        Assert.Equal(sid, r.SessionId);
    }

    [Fact]
    public void A_path_over_4096_bytes_and_a_stamp_over_40_characters_are_refused_and_their_controls_are_not()
    {
        string Req(string path, string stamp) =>
            $$"""{"t":"file_request","session_id":"s","path":"{{path}}","from_byte":0,"stamp":"{{stamp}}"}""";
        var longest = "/" + new string('a', BrowseLimits.MaxPathBytes - 1);
        Assert.True(FileFrames.Parse(J(Req(longest, "1-1")), "R").ShapeOk);
        Assert.False(FileFrames.Parse(J(Req(longest + "a", "1-1")), "R").ShapeOk);

        var stamp40 = "1-" + new string('0', 37) + "1";
        Assert.Equal(40, stamp40.Length);
        Assert.True(FileFrames.StampOk(stamp40));
        Assert.False(FileFrames.StampOk("1" + stamp40));
    }

    // ---- replies --------------------------------------------------------------------------

    [Fact]
    public void Only_not_openable_carries_a_why_and_file_same_is_an_ok_with_the_session()
    {
        Assert.Equal("""{"t":"err","ref":"r","code":"not_openable","session_id":"s","why":"Executable files can't be opened from the phone."}""",
            RelayReplies.Err("r", FileFrames.NotOpenable, "s", FileFrames.ExecutableWhy));
        Assert.Equal("""{"t":"err","ref":"r","code":"busy","session_id":"s"}""", RelayReplies.Err("r", FileFrames.Busy, "s", "ignored"));
        Assert.Equal("""{"t":"ok","ref":"r","code":"file_same","session_id":"s"}""", RelayReplies.Ok("r", FileFrames.Same, "s"));
        Assert.All(new[] { FileFrames.ExecutableWhy, FileFrames.KindWhy, FileFrames.OtherWhy }, w => Assert.InRange(w.Length, 1, 140));
        Assert.Contains(FileFrames.RequestType, RelayRequests.Types);
    }

    // ---- caps -----------------------------------------------------------------------------

    [Fact]
    public void Open_file_is_named_only_when_asked_and_sorts_in_by_bytes()
    {
        Assert.DoesNotContain("open_file", BrowseFrames.CapsFor(false));
        Assert.Equal(BrowseFrames.CapsFor(true, interrupt: true), BrowseFrames.CapsFor(true, interrupt: true, openFile: false));
        Assert.Equal("""{"t":"caps","caps":["interrupt","list_dir","muse_chat","open_file","paperclip_chat","resume","run_options"]}""",
            BrowseFrames.CapsFor(true, interrupt: true, museChat: true, openFile: true));
        Assert.Contains("\"open_file\"", RelayService.CapsFrame());
    }

    // ---- the chunker ----------------------------------------------------------------------

    private const string Stamp = "1700000000000-1000000";

    [Fact]
    public void A_batch_is_at_most_eight_maximal_windows_each_within_the_frame_bound()
    {
        var plan = FileFrames.Plan("01HZREF", Stamp, 1_000_000, 0);
        Assert.Equal(FileFrames.MaxWindowsPerRequest, plan.Count);
        long next = 0;
        foreach (var (from, count) in plan)
        {
            Assert.Equal(next, from);
            var json = FileFrames.Window("01HZREF", Stamp, 1_000_000, from, new byte[count]);
            Assert.InRange(Encoding.UTF8.GetByteCount(json), FileFrames.MaxWindowBytes - 3, FileFrames.MaxWindowBytes);
            // One byte more would not fit: maximal.
            Assert.True(Encoding.UTF8.GetByteCount(FileFrames.Window("01HZREF", Stamp, 1_000_000, from, new byte[count + 1])) > FileFrames.MaxWindowBytes);
            next = from + count;
        }
    }

    [Fact]
    public void The_window_reaching_the_total_is_the_only_short_one_and_a_later_batch_starts_where_asked()
    {
        var first = FileFrames.Plan("R", Stamp, 100_000, 0);
        Assert.Equal(3, first.Count);
        Assert.Equal(100_000, first[^1].From + first[^1].Count);
        Assert.True(first[^1].Count < first[0].Count);

        var later = FileFrames.Plan("R", Stamp, 100_000, 90_000);
        Assert.Equal((90_000L, 10_000), Assert.Single(later));
    }

    // Every residue of the room left for data, mod 4, which is what decides how many bytes the last characters carry:
    // the ref's length moves it one character at a time.
    [Theory]
    [InlineData("R")]
    [InlineData("RR")]
    [InlineData("RRR")]
    [InlineData("RRRR")]
    public void Every_window_is_maximal_whatever_room_the_ref_leaves(string reference)
    {
        foreach (var (from, count) in FileFrames.Plan(reference, Stamp, 1_000_000, 0))
        {
            Assert.True(Encoding.UTF8.GetByteCount(FileFrames.Window(reference, Stamp, 1_000_000, from, new byte[count])) <= FileFrames.MaxWindowBytes);
            Assert.True(Encoding.UTF8.GetByteCount(FileFrames.Window(reference, Stamp, 1_000_000, from, new byte[count + 1])) > FileFrames.MaxWindowBytes);
        }
    }

    [Fact]
    public void A_zero_length_file_is_one_window_carrying_nothing()
    {
        Assert.Equal((0L, 0), Assert.Single(FileFrames.Plan("R", "5-0", 0, 0)));
        Assert.Equal("""{"t":"file","ref":"R","stamp":"5-0","bytes_total":0,"from_byte":0,"data":""}""",
            FileFrames.Window("R", "5-0", 0, 0, []));
        Assert.Equal("""{"t":"file","ref":"R","stamp":"5-3","bytes_total":3,"from_byte":0,"data":"-___"}""",
            FileFrames.Window("R", "5-3", 3, 0, [0xfb, 0xff, 0xff]));
        Assert.Equal("file:R", FileFrames.CkFor("R"));
    }

    // ---- the desk's steps 5 to 10 ---------------------------------------------------------

    private const string Home = "/Users/dev";
    private const string App = "/Users/dev/Source/app";
    private const string Pdf = App + "/report.pdf";
    private const long Mtime = 1700000000000;

    internal sealed class Reader : IPeerFileSource
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public readonly HashSet<string> Exec = new(StringComparer.Ordinal);
        public long? StatSize;
        public long MtimeMs = Mtime;
        public Func<string, Stream?>? OpenOverride;
        public Action? OnOpen;

        public PeerFileStat Stat(string canonical) =>
            Files.TryGetValue(canonical, out var b) ? new PeerFileStat(PeerFileKind.Regular, StatSize ?? b.Length, MtimeMs, Exec.Contains(canonical))
            : canonical.EndsWith("/app", StringComparison.Ordinal) ? new PeerFileStat(PeerFileKind.Directory, 0, 0, false)
            : default;

        public Stream? Open(string canonical)
        {
            OnOpen?.Invoke();
            if (OpenOverride is { } o) return o(canonical);
            return Files.TryGetValue(canonical, out var b) ? new MemoryStream(b) : null;
        }
    }

    internal static FakeBrowseFileSystem Fs() =>
        new FakeBrowseFileSystem(Home, false, ["/", "/Users"], ["/System", "/Users/dev/Library"])
            .Add("/").Add("/Users").Add(Home).Add("/Users/dev/Source").Add(App)
            .Add(Pdf, BrowseKind.File).Add(App + "/run.sh", BrowseKind.File).Add(App + "/y.command", BrowseKind.File)
            .Add(App + "/x.pdf", BrowseKind.Link, App + "/y.command").Add(App + "/big.pdf", BrowseKind.File)
            .Add(App + "/x.pdf.exe", BrowseKind.File)
            .Add("/Users/dev/Other").Add("/Users/dev/Other/x.pdf", BrowseKind.File)
            .Add("/Users/dev/Library").Add("/Users/dev/Library/x.pdf", BrowseKind.File)
            .Add("/System");

    internal static (PeerFileEnv Env, Reader Reader) Env(IBrowseFileSystem? fs = null, byte[]? pdf = null)
    {
        var reader = new Reader();
        foreach (var p in new[] { App + "/run.sh", App + "/y.command", App + "/x.pdf.exe", "/Users/dev/Other/x.pdf", "/Users/dev/Library/x.pdf" })
            reader.Files[p] = "#!/bin/sh"u8.ToArray();
        reader.Files[Pdf] = pdf ?? "%PDF-1.7 hello"u8.ToArray();
        return (new PeerFileEnv(new BrowseSettings([], false), fs ?? Fs(), reader), reader);
    }

    private static RelayFileOutcome Serve(PeerFileEnv env, string path = Pdf, long from = 0, string? stamp = null, string? cwd = App) =>
        RelayFileServe.Serve("R", path, from, stamp, cwd, env);

    [Fact]
    public void A_pdf_in_the_sessions_folder_is_served_with_its_stamp()
    {
        var (env, reader) = Env();
        var o = Serve(env);
        Assert.Null(o.Err);
        Assert.False(o.Same);
        Assert.Equal(($"{Mtime}-14", 14L, 0L), (o.Stamp, o.Total, o.From));
        Assert.Equal(reader.Files[Pdf], o.Bytes);
    }

    [Theory]
    [InlineData("/Users/dev/Other/x.pdf")]                    // exists, outside every root
    [InlineData("/Users/dev/Library/x.pdf")]                  // a system folder
    [InlineData("/Users/dev/Source/app/../../Other/x.pdf")]   // `..` out of the root, resolved here
    [InlineData("Source/app/report.pdf")]                      // not absolute
    [InlineData("/Users/dev/Other/missing.pdf")]               // missing AND outside: the same answer
    public void Outside_the_roots_is_forbidden_whether_or_not_it_exists(string path)
    {
        var (env, _) = Env();
        Assert.Equal(RelayReplies.ForbiddenPath, Serve(env, path).Err);
        Assert.Null(Serve(env).Err);
    }

    [Fact]
    public void Without_the_sessions_folder_the_same_file_is_forbidden()
    {
        var (env, _) = Env();
        Assert.Equal(RelayReplies.ForbiddenPath, Serve(env, cwd: null).Err);
        Assert.Null(Serve(env, cwd: App).Err);
    }

    [Fact]
    public void The_contracts_own_cap_refuses_on_its_own_when_it_is_lower_than_the_peer_links()
    {
        var (env, _) = Env();
        Assert.Equal(FileFrames.TooLarge, RelayFileServe.Serve("R", Pdf, 0, null, App, env, maxBytes: 13).Err);
        Assert.Null(RelayFileServe.Serve("R", Pdf, 0, null, App, env, maxBytes: 14).Err);
    }

    // A network-shaped name ("//host/…") is never a file link, even where this desk's path rules would fold the
    // doubled slash away and find a file in scope.
    [Fact]
    public void A_path_the_link_rules_call_a_network_path_is_forbidden_even_when_it_resolves_in_scope()
    {
        var (env, _) = Env();
        var o = Serve(env, "/" + Pdf);
        Assert.Equal(RelayReplies.ForbiddenPath, o.Err);
        Assert.Null(Serve(env).Err);
    }

    [Theory]
    [InlineData(App + "/gone.pdf")]
    [InlineData(App)]
    public void A_missing_file_or_a_folder_in_scope_is_not_found(string path)
    {
        var (env, _) = Env();
        Assert.Equal(FileFrames.NotFound, Serve(env, path).Err);
    }

    [Fact]
    public void Over_fifty_megabytes_by_stat_is_too_large_before_any_read_and_exactly_fifty_is_served()
    {
        var (env, reader) = Env();
        var opened = 0;
        reader.OnOpen = () => opened++;
        reader.StatSize = FileFrames.MaxBytes + 1;
        Assert.Equal(FileFrames.TooLarge, Serve(env).Err);
        Assert.Equal(0, opened);

        reader.StatSize = FileFrames.MaxBytes;
        reader.OpenOverride = _ => new SizedStream(FileFrames.MaxBytes);
        var o = Serve(env);
        Assert.Null(o.Err);
        Assert.Equal(FileFrames.MaxBytes, o.Total);
        Assert.Equal(FileFrames.Plan("R", o.Stamp, o.Total, 0).Sum(w => w.Count), o.Bytes!.Length);
    }

    [Theory]
    [InlineData(App + "/run.sh", FileFrames.KindWhy)]        // a kind that is not a document
    [InlineData(App + "/x.pdf.exe", FileFrames.KindWhy)]     // the last extension is the one that counts
    [InlineData(App + "/x.pdf", FileFrames.KindWhy)]         // a .pdf whose link goes to a .command
    public void A_file_that_is_not_a_document_never_produces_a_window(string path, string why)
    {
        var (env, _) = Env();
        var o = Serve(env, path);
        Assert.Equal((FileFrames.NotOpenable, why), (o.Err, o.Why));
        Assert.Null(o.Bytes);
    }

    [Fact]
    public void An_executable_pdf_is_not_openable_and_its_control_is_the_same_pdf_without_the_bit()
    {
        var (env, reader) = Env();
        Assert.Null(Serve(env).Err);
        reader.Exec.Add(Pdf);
        var o = Serve(env);
        Assert.Equal((FileFrames.NotOpenable, FileFrames.ExecutableWhy), (o.Err, o.Why));
    }

    [Fact]
    public void A_matching_stamp_is_file_same_but_only_after_scope_and_policy()
    {
        var (env, reader) = Env();
        var stamp = Serve(env).Stamp;
        var same = Serve(env, stamp: stamp);
        Assert.True(same.Same);
        Assert.Null(same.Bytes);

        Assert.False(Serve(env, stamp: "1-14").Same);         // an older version: the bytes again
        reader.Exec.Add(Pdf);
        Assert.Equal(FileFrames.NotOpenable, Serve(env, stamp: stamp).Err);   // a cached copy is not blessed
        Assert.Equal(RelayReplies.ForbiddenPath, Serve(env, stamp: stamp, cwd: null).Err);
    }

    [Fact]
    public void A_later_batch_must_name_the_current_version_and_start_inside_it()
    {
        var (env, reader) = Env();
        var stamp = Serve(env).Stamp;
        var later = Serve(env, from: 5, stamp: stamp);
        Assert.Null(later.Err);
        Assert.Equal(reader.Files[Pdf][5..], later.Bytes);
        Assert.False(later.Same);                                // a later batch never asks "do I hold it"

        Assert.Equal(FileFrames.Changed, Serve(env, from: 5, stamp: "1-14").Err);
        Assert.Equal(FileFrames.Changed, Serve(env, from: 14, stamp: stamp).Err);
        reader.MtimeMs++;
        Assert.Equal(FileFrames.Changed, Serve(env, from: 5, stamp: stamp).Err);
    }

    [Fact]
    public void A_file_that_cannot_be_opened_changed_length_or_came_back_short_is_unreadable()
    {
        var (env, reader) = Env();
        reader.OpenOverride = _ => null;
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
        reader.OpenOverride = _ => new MemoryStream(new byte[13]);
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
        reader.OpenOverride = _ => new SizedStream(14, readable: 10);
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
        reader.OpenOverride = _ => new ThrowingStream(14);
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
        reader.OpenOverride = null;
        Assert.Null(Serve(env).Err);
    }

    [Fact]
    public void A_canonical_path_that_moved_between_the_check_and_the_open_is_unreadable()
    {
        var moving = new MovingFs(Fs());
        var (env, reader) = Env(moving);
        Assert.Null(Serve(env).Err);
        reader.OnOpen = () => moving.Swapped = true;
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
    }

    // The folder became a link to itself after the open: the path no longer canonicalises at all.
    [Fact]
    public void A_canonical_path_that_stops_resolving_after_the_open_is_unreadable()
    {
        var moving = new MovingFs(Fs());
        var (env, reader) = Env(moving);
        reader.OnOpen = () => moving.Ring = true;
        Assert.Equal(RelayReplies.Unreadable, Serve(env).Err);
    }

    [Fact]
    public void The_why_is_one_of_three_fixed_sentences()
    {
        var plain = new FileFacts(true, false, false);
        var link = new FileLink("/a/x.pdf", false);
        Assert.Equal(FileFrames.ExecutableWhy, RelayFileServe.WhyFor(link, plain with { Executable = true }, FileLinkVerdict.Reveal("x")));
        Assert.Equal(FileFrames.KindWhy, RelayFileServe.WhyFor(new FileLink("/a/x.sh", false), plain, FileLinkVerdict.Reveal("x")));
        Assert.Equal(FileFrames.KindWhy, RelayFileServe.WhyFor(link, plain with { Target = "/a/y.sh" }, FileLinkVerdict.Reveal("x")));
        Assert.Equal(FileFrames.OtherWhy, RelayFileServe.WhyFor(link, plain, FileLinkVerdict.Refuse("x")));
        Assert.Equal(FileFrames.OtherWhy, RelayFileServe.WhyFor(link, plain, FileLinkVerdict.Reveal("a folder")));
    }

    [Fact]
    public void On_windows_a_name_ending_in_a_dot_that_resolves_is_still_not_openable()
    {
        // The scope half resolves a trailing-dot name the way Windows does; the policy refuses it outright, so the
        // phone gets the third sentence rather than the bytes of whatever the dot was hiding.
        var fs = new FakeBrowseFileSystem(@"C:\Users\dev", true, [@"C:\", @"C:\Users"], [@"C:\Windows"])
            .Add(@"C:\").Add(@"C:\Users").Add(@"C:\Users\dev").Add(@"C:\Users\dev\p").Add(@"C:\Users\dev\p\x.pdf", BrowseKind.File);
        var reader = new Reader();
        reader.Files[@"C:\Users\dev\p\x.pdf"] = "%PDF"u8.ToArray();
        var env = new PeerFileEnv(new BrowseSettings([], false), fs, reader);
        Assert.Null(RelayFileServe.Serve("R", @"C:\Users\dev\p\x.pdf", 0, null, @"C:\Users\dev\p", env).Err);
        var o = RelayFileServe.Serve("R", @"C:\Users\dev\p\x.pdf.", 0, null, @"C:\Users\dev\p", env);
        Assert.NotNull(o.Err);
        Assert.Null(o.Bytes);
    }

    // ---- the phone's half, against windows the desk built ---------------------------------

    // A file across several batches reassembles byte-identical by SHA-256, each batch pulled with the stamp the first
    // window gave, exactly the loop relay-probe's `file` command runs against a real desk.
    [Fact]
    public void A_multi_batch_file_reassembles_byte_identical_through_the_phones_checks()
    {
        var bytes = RandomNumberGenerator.GetBytes(700_000);
        var (env, _) = Env(pdf: bytes);
        var phone = new PhoneFileTransfer("s", Pdf);
        var step = PhoneFileTransfer.Step.BatchDone;
        var n = 0;
        while (step == PhoneFileTransfer.Step.BatchDone)
        {
            var req = J(phone.NextRequest());
            var reference = "R" + n++;
            phone.Sent(reference);
            var o = RelayFileServe.Serve(reference, req.GetProperty("path").GetString()!, req.GetProperty("from_byte").GetInt64(),
                req.TryGetProperty("stamp", out var s) ? s.GetString() : null, App, env);
            Assert.Null(o.Err);
            var offset = 0;
            foreach (var (from, count) in FileFrames.Plan(reference, o.Stamp, o.Total, o.From))
            {
                step = phone.Accept(J(FileFrames.Window(reference, o.Stamp, o.Total, from, o.Bytes.AsSpan(offset, count))));
                offset += count;
            }
        }
        Assert.Equal(PhoneFileTransfer.Step.Complete, step);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), phone.Sha256);
        Assert.Equal(3, phone.Batches);
        Assert.Contains("bytes=700000", phone.Report(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_file_rewritten_between_batches_is_changed_on_the_next_pull()
    {
        var (env, reader) = Env(pdf: new byte[400_000]);
        var first = Serve(env);
        Assert.Null(first.Err);
        reader.MtimeMs += 1000;
        Assert.Equal(FileFrames.Changed, Serve(env, from: first.Bytes!.Length, stamp: first.Stamp).Err);
    }

    private static string W(string reference, string stamp, long total, long from, string data) =>
        $$"""{"t":"file","ref":"{{reference}}","stamp":"{{stamp}}","bytes_total":{{total}},"from_byte":{{from}},"data":"{{data}}"}""";

    [Fact]
    public void The_phone_refuses_every_window_the_contract_says_it_must()
    {
        PhoneFileTransfer Fresh()
        {
            var p = new PhoneFileTransfer("s", "/a/x.pdf");
            p.Sent("R");
            return p;
        }
        PhoneFileTransfer.Step Two(string second)
        {
            var p = Fresh();
            Assert.Equal(PhoneFileTransfer.Step.Continue, p.Accept(J(W("R", "1-6", 6, 0, "AAA"))));
            return p.Accept(J(second));
        }

        Assert.Equal(PhoneFileTransfer.Step.Complete, Two(W("R", "1-6", 6, 2, "AAAAAA")));             // the control
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "2-6", 6, 2, "AAA")));                  // stamp changed
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 7, 2, "AAA")));                  // total changed
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 3, "AAA")));                  // out of order
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 2, "AA==")));                 // padded
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 2, "AA+A")));                 // standard alphabet
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 2, "AAAAA")));                // impossible length
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 2, "")));                     // empty, total not 0
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two(W("R", "1-6", 6, 2, "AAAAAAAA")));             // past the total
        Assert.Equal(PhoneFileTransfer.Step.Continue, Two(W("OTHER", "1-6", 6, 2, "AAA")));            // a stray ref: ignored
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two("""{"t":"file","ref":"R","bytes_total":6,"from_byte":2,"data":"AAA"}"""));
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two("""{"t":"file","ref":"R","stamp":"1-6","from_byte":2,"data":"AAA"}"""));
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two("""{"t":"file","ref":"R","stamp":"1-6","bytes_total":6,"data":"AAA"}"""));
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two("""{"t":"file","ref":"R","stamp":"1-6","bytes_total":6,"from_byte":2}"""));
        Assert.Equal(PhoneFileTransfer.Step.Failed, Two("""{"t":"dir","ref":"R"}"""));

        var big = Fresh();
        Assert.Equal(PhoneFileTransfer.Step.Failed, big.Accept(J(W("R", "1-1", PhoneFileTransfer.MaxFileBytes + 1, 0, "AAA"))));
        Assert.Contains("didn't arrive intact", big.Failure);

        var nine = Fresh();
        for (var i = 0; i < 7; i++) Assert.Equal(PhoneFileTransfer.Step.Continue, nine.Accept(J(W("R", "1-99", 99, i * 3, "AAAA"))));
        Assert.Equal(PhoneFileTransfer.Step.BatchDone, nine.Accept(J(W("R", "1-99", 99, 21, "AAAA"))));
        Assert.Equal(PhoneFileTransfer.Step.Failed, nine.Accept(J(W("R", "1-99", 99, 24, "AAAA"))));

        var unsent = new PhoneFileTransfer("s", "/a/x.pdf");
        Assert.Equal(PhoneFileTransfer.Step.Continue, unsent.Accept(J(W("R", "1-6", 6, 0, "AAA"))));    // nothing outstanding
    }

    [Fact]
    public void The_phone_reads_same_and_err_for_its_own_ref_and_builds_requests_the_desk_parses()
    {
        var p = new PhoneFileTransfer("s", "/a/x.pdf", 0, "1-6");
        Assert.Equal("""{"t":"file_request","session_id":"s","path":"/a/x.pdf","from_byte":0,"stamp":"1-6"}""", p.NextRequest());
        Assert.True(((FileRequest)RelayRequests.Parse(J(p.NextRequest()), "R")!).ShapeOk);
        p.Sent("R");
        Assert.Equal(PhoneFileTransfer.Step.Same, p.Accept(J(RelayReplies.Ok("R", FileFrames.Same, "s"))));
        Assert.Equal(FileFrames.Same, p.Code);

        var q = new PhoneFileTransfer("s", "/a/x.sh");
        Assert.Equal("""{"t":"file_request","session_id":"s","path":"/a/x.sh","from_byte":0}""", q.NextRequest());
        q.Sent("Q");
        Assert.Equal(PhoneFileTransfer.Step.Refused, q.Accept(J(RelayReplies.Err("Q", FileFrames.NotOpenable, "s", FileFrames.KindWhy))));
        Assert.Equal((FileFrames.NotOpenable, FileFrames.KindWhy), (q.Code, q.Why));

        var z = new PhoneFileTransfer("s", "/a/empty.txt");
        z.Sent("Z");
        Assert.Equal(PhoneFileTransfer.Step.Complete, z.Accept(J(FileFrames.Window("Z", "1-0", 0, 0, []))));
        Assert.Empty(z.Bytes);
    }

    // ---- fakes ----------------------------------------------------------------------------

    internal sealed class SizedStream(long length, long? readable = null) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Max(0, Math.Min(count, (readable ?? length) - _pos));
            Array.Clear(buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => _pos = offset;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingStream(long length) : MemoryStream(new byte[length])
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("disk went away");
    }

    private sealed class MovingFs(FakeBrowseFileSystem inner) : IBrowseFileSystem
    {
        public bool Swapped;
        public bool Ring;
        public string Home => inner.Home;
        public bool IsWindows => inner.IsWindows;
        public bool CaseInsensitive => inner.CaseInsensitive;
        public IReadOnlyList<string> DeniedExact => inner.DeniedExact;
        public IReadOnlyList<string> DeniedTrees => inner.DeniedTrees;
        public BrowseEntry? Lookup(string parent, string name) =>
            name != "app" ? inner.Lookup(parent, name)
            : Ring ? new BrowseEntry("app", BrowseKind.Link, App)
            : Swapped ? new BrowseEntry("app", BrowseKind.Link, "/Users/dev/Other")
            : inner.Lookup(parent, name);
        public bool DirectoryExists(string path) => inner.DirectoryExists(path);
        public (IReadOnlyList<BrowseEntry> Entries, bool More)? Enumerate(string folder, int cap) => inner.Enumerate(folder, cap);
        public bool HiddenAttribute(string folder, string name) => inner.HiddenAttribute(folder, name);
        public bool PersonaAt(string folder) => inner.PersonaAt(folder);
    }
}
