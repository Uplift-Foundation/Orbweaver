using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 (frames-v25): a Claude Code, Codex or Grok session's pictures on the phone. Which picture turns become lines
// and with which hash, the scope gate (a phone's file_request rule), the per-source memo that keeps a re-parse from
// re-encoding, pinning for the life of a watch, chat_image answered for a CLI hash, and the watcher's every-row diff.
public class RelayCliPicturesTests
{
    private const string Home = "/Users/dev";
    private const string Cwd = "/Users/dev/Source/app";
    private const string InCwd = "/Users/dev/Source/app/shot.png";
    private const string InRoot = "/Users/dev/Pictures/cat.png";
    private const string Outside = "/Users/dev/Documents/tax.png";
    private const string NotAPicture = "/Users/dev/Source/app/notes.png";

    private static FakeBrowseFileSystem Fs() =>
        new FakeBrowseFileSystem(Home, false, ["/", "/Users"], ["/System"])
            .Add("/").Add("/Users").Add(Home).Add("/Users/dev/Source").Add(Cwd)
            .Add(InCwd, BrowseKind.File).Add(NotAPicture, BrowseKind.File)
            .Add("/Users/dev/Pictures").Add(InRoot, BrowseKind.File)
            .Add("/Users/dev/Documents").Add(Outside, BrowseKind.File);

    // Every .png the fake disk holds is a regular file; its mtime and size can be moved to stand for an edit.
    private sealed class Reader(FakeBrowseFileSystem fs) : IPeerFileSource
    {
        public readonly Dictionary<string, (long Size, long Mtime)> Stats = new();
        public PeerFileStat Stat(string canonical) =>
            fs.DirectoryExists(canonical) ? new PeerFileStat(PeerFileKind.Directory, 0, 0, false)
            : canonical.EndsWith(".png") && fs.Lookup(canonical[..canonical.LastIndexOf('/')], canonical[(canonical.LastIndexOf('/') + 1)..]) is not null
                ? Stats.TryGetValue(canonical, out var s) ? new PeerFileStat(PeerFileKind.Regular, s.Size, s.Mtime, false)
                    : new PeerFileStat(PeerFileKind.Regular, 10, 1700000000000, false)
                : default;
        public Stream? Open(string canonical) => null;
    }

    // A rendition that names its source and its version, so a test sees which picture was offered.
    private sealed class World
    {
        public readonly FakeBrowseFileSystem Fs = Fs();
        public readonly Reader Files;
        public readonly MusePictureOffer Store = new(capacity: 4);
        public readonly RelayCliPictures Pictures;
        public readonly List<string> PathReads = [];
        public int Version;
        public PeerFileEnv? Env;

        public World()
        {
            Files = new Reader(Fs);
            Env = new PeerFileEnv(new BrowseSettings(["/Users/dev/Pictures"], false), Fs, Files);
            Pictures = new RelayCliPictures(new RelayCliPictures.Seams(
                Store,
                path =>
                {
                    PathReads.Add(path);
                    return path == NotAPicture ? null : Offered("jpeg of " + path + " v" + Version);
                },
                bytes => bytes.Length == 1 && bytes[0] == 0 ? null : Offered("small " + Convert.ToHexString(bytes))));
        }

        public RelayCliPictures.Lease Lease() => Pictures.Watch(() => Env, () => Cwd);
    }

    private static MusePictureOffer.Offered Offered(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new MusePictureOffer.Offered(MusePictureOffer.HashOf(bytes), "image/jpeg", bytes);
    }

    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1796025600);
    private static ChatTurn Text(ChatRole role, string text) => new() { Role = role, Text = text, IsComplete = true, At = At };
    // Picture turns as the parsers make them since the caption ruling: marked, and captioned with the file's name.
    private static ChatTurn Path(string path, ChatRole role = ChatRole.Assistant) =>
        new() { Role = role, Text = path[(path.LastIndexOf('/') + 1)..], IsComplete = true, At = At, PicturePath = path, IsPicture = true };
    private static ChatTurn Inline(byte[] bytes, ChatRole role = ChatRole.System) =>
        new() { Role = role, Text = "image", IsComplete = true, At = At, ImageBytes = bytes, IsPicture = true };

    // ---- which turns are pictures, and which are offered ---------------------------------------------------------

    [Fact]
    public void Only_a_marked_turn_is_a_picture_line_and_a_marked_turn_with_nothing_to_offer_goes_whole()
    {
        var w = new World();
        var pasted = new ChatTurn { Role = ChatRole.User, Text = "look", IsComplete = true, At = At, ImageBytes = [1, 2] };
        var named = new ChatTurn { Role = ChatRole.Assistant, Text = "shot.png", IsComplete = true, At = At, PicturePath = InCwd };
        var hollow = new ChatTurn { Role = ChatRole.Assistant, Text = "image", IsComplete = true, At = At, IsPicture = true };
        var lines = w.Lease().Lines([pasted, named, hollow]);
        Assert.Equal(["look", "shot.png"], lines.Select(l => l.Text));      // unmarked turns are the lines they always were
        Assert.All(lines, l => Assert.Null(l.Img));
        Assert.Empty(w.PathReads);
    }

    [Fact]
    public void Offered_pictures_carry_their_hash_and_the_rest_are_left_out_so_no_empty_line_is_sent()
    {
        var w = new World();
        var turns = new[]
        {
            Text(ChatRole.User, "show me"),
            Text(ChatRole.Assistant, "here:\n" + InCwd + "\n" + InRoot + "\n" + Outside),
            Path(InCwd), Path(InRoot), Path(Outside), Path(NotAPicture), Path("/Users/dev/Source/app/missing.png"),
            Text(ChatRole.System, "Read: c.png"), Inline([7, 7]), Inline([0]),
        };
        var lines = w.Lease().Lines(turns);

        Assert.Equal(["user", "assistant", "assistant", "assistant", "system", "system"], lines.Select(l => l.Role).ToArray());
        Assert.Equal(Offered("jpeg of " + InCwd + " v0").Hash, lines[2].Img);
        Assert.Equal(Offered("jpeg of " + InRoot + " v0").Hash, lines[3].Img);
        Assert.Equal(Offered("small 0707").Hash, lines[5].Img);
        Assert.Equal(["shot.png", "cat.png", "image"], lines.Where(l => l.Img is not null).Select(l => l.Text));   // each with its caption
        Assert.All(lines.Where(l => l.Img is null), l => Assert.NotEqual("", l.Text));
        Assert.DoesNotContain(Outside, w.PathReads);                          // the gate refused it before any read
        Assert.Contains(NotAPicture, w.PathReads);                            // in scope, read, and did not decode
        Assert.NotNull(w.Store.ByHash(lines[2].Img!));
        Assert.NotNull(w.Store.ByHash(lines[5].Img!));
    }

    [Fact]
    public void A_desk_with_nothing_to_share_offers_no_path_picture_but_still_offers_a_read_results_bytes()
    {
        var w = new World { Env = null };
        var lines = w.Lease().Lines([Text(ChatRole.Assistant, InCwd), Path(InCwd), Inline([1])]);
        Assert.Equal([null, Offered("small 01").Hash], lines.Select(l => l.Img));
        Assert.Empty(w.PathReads);
    }

    [Fact]
    public void A_path_that_is_not_a_regular_file_with_a_size_inside_the_source_cap_is_never_read()
    {
        var w = new World();
        const string Folder = "/Users/dev/Source/app/folder.png";
        const string Empty = "/Users/dev/Source/app/empty.png";
        const string Huge = "/Users/dev/Source/app/huge.png";
        w.Fs.Add(Folder).Add(Empty, BrowseKind.File).Add(Huge, BrowseKind.File);
        w.Files.Stats[Empty] = (0, 1);
        w.Files.Stats[Huge] = (MusePictureOffer.MaxSourceBytes + 1L, 1);
        var lines = w.Lease().Lines([Path(Folder), Path(Empty), Path(Huge), Path(InCwd)]);
        Assert.Equal(Offered("jpeg of " + InCwd + " v0").Hash, lines.Single().Img);
        Assert.Equal([InCwd], w.PathReads);
    }

    [Fact]
    public void A_tilde_path_is_judged_against_this_desks_home()
    {
        var w = new World();
        var lines = w.Lease().Lines([Path("~/Source/app/shot.png"), Path("~/Documents/tax.png")]);
        Assert.Equal(Offered("jpeg of " + InCwd + " v0").Hash, lines.Single().Img);
    }

    // ---- the memo: a re-parse re-encodes nothing; an edit is a new picture ---------------------------------------

    [Fact]
    public void A_re_parse_gives_the_same_lines_without_encoding_again_and_a_changed_file_is_a_new_hash()
    {
        var w = new World();
        var lease = w.Lease();
        var turns = new[] { Path(InCwd), Path(NotAPicture), Inline([3]) };
        var first = lease.Lines(turns);
        Assert.Equal(3, w.Pictures.Encodes);
        Assert.Equal(first, lease.Lines(turns));
        Assert.Equal(3, w.Pictures.Encodes);                                  // a refusal is remembered too

        w.Version = 1;
        w.Files.Stats[InCwd] = (11, 1700000009999);
        var edited = lease.Lines(turns);
        Assert.Equal(4, w.Pictures.Encodes);
        Assert.Equal(Offered("jpeg of " + InCwd + " v1").Hash, edited[0].Img);
        Assert.NotEqual(first[0].Img, edited[0].Img);

        // Edited back: a new stat, so read again, and the picture it makes is the one first offered, served from its path.
        w.Version = 0;
        w.Files.Stats[InCwd] = (10, 1700000019999);
        Assert.Equal(first[0].Img, lease.Lines(turns)[0].Img);
        Assert.Equal(5, w.Pictures.Encodes);
    }

    [Fact]
    public void The_memo_and_the_path_map_are_bounded_oldest_first()
    {
        var w = new World();
        var store = new MusePictureOffer(capacity: 1);
        var reads = 0;
        var pictures = new RelayCliPictures(new RelayCliPictures.Seams(store, p => { reads++; return Offered("jpeg of " + p); }, b => Offered("small " + b[0])),
            memoCapacity: 2);
        var lease = pictures.Watch(() => w.Env, () => Cwd);
        foreach (var b in new byte[] { 1, 2, 3 }) lease.Lines([Inline([b])], pinRows: 0);
        Assert.Equal(3, pictures.Encodes);
        lease.Lines([Inline([3])], pinRows: 0);
        Assert.Equal(3, pictures.Encodes);                                    // the newest is still remembered
        lease.Lines([Inline([1])], pinRows: 0);
        Assert.Equal(4, pictures.Encodes);                                    // the oldest was let go

        // Three path pictures through a map that remembers two: the oldest path's picture, let go by the one-picture
        // store, can no longer be made again from its path, and the newest still can.
        const string Second = "/Users/dev/Pictures/two.png";
        const string Third = "/Users/dev/Pictures/three.png";
        w.Fs.Add(Second, BrowseKind.File).Add(Third, BrowseKind.File);
        var hashes = new[] { InCwd, Second, Third }.Select(p => lease.Lines([Path(p)], pinRows: 0).Single().Img!).ToList();
        Assert.Null(pictures.ByHash(hashes[0]));
        Assert.Equal(hashes[2], pictures.ByHash(hashes[2])!.Hash);
        Assert.Equal(hashes[1], pictures.ByHash(hashes[1])!.Hash);
        Assert.Equal(4, reads);                                               // three offers, then one made again
    }

    // ---- pins, and what chat_image answers from ----------------------------------------------------------------

    [Fact]
    public void A_watch_pins_its_recent_pictures_moves_its_pins_with_the_thread_and_lets_them_all_go_at_the_end()
    {
        var w = new World();
        var lease = w.Lease();
        var lines = lease.Lines([Path(InCwd), Inline([1]), Inline([2])], pinRows: 2);
        Assert.Equal(new[] { lines[1].Img, lines[2].Img }.Order(), lease.Pinned.Order());

        // Fill the four-picture store past its capacity: pinned pictures stay, the unpinned one goes.
        for (var b = 10; b < 16; b++) w.Store.Hold(Offered("filler " + b));
        Assert.Null(w.Store.ByHash(lines[0].Img!));
        Assert.NotNull(w.Store.ByHash(lines[1].Img!));
        Assert.NotNull(w.Store.ByHash(lines[2].Img!));

        var next = lease.Lines([Path(InCwd), Inline([2])], pinRows: 1);
        Assert.Equal([next[1].Img], lease.Pinned);

        lease.Release();
        Assert.Empty(lease.Pinned);
        lease.Release();                                                      // idempotent
        lease.Lines([Inline([9])]);
        Assert.Empty(lease.Pinned);                                           // a released watch pins nothing again
    }

    [Fact]
    public void A_row_the_phone_is_sent_now_puts_its_picture_back_when_the_store_let_it_go()
    {
        var w = new World();
        var lease = w.Lease();
        var hash = lease.Lines([Inline([5])], pinRows: 0).Single().Img!;
        for (var b = 20; b < 26; b++) w.Store.Hold(Offered("filler " + b));
        Assert.Null(w.Store.ByHash(hash));

        Assert.Equal(hash, lease.Lines([Inline([5])], pinRows: 0).Single().Img);
        Assert.Null(w.Store.ByHash(hash));                                    // an older row: the hash, not the bytes

        Assert.Equal(hash, lease.Lines([Inline([5])], pinRows: 1).Single().Img);
        Assert.NotNull(w.Store.ByHash(hash));                                 // a row being sent: held again
    }

    [Fact]
    public void Chat_image_finds_a_held_picture_remakes_a_let_go_path_picture_and_knows_nothing_else()
    {
        var w = new World();
        var lines = w.Lease().Lines([Path(InCwd), Inline([4])], pinRows: 0);
        Assert.Equal(lines[0].Img, w.Pictures.ByHash(lines[0].Img!)!.Hash);
        for (var b = 30; b < 36; b++) w.Store.Hold(Offered("filler " + b));

        var remade = w.Pictures.ByHash(lines[0].Img!);
        Assert.Equal(lines[0].Img, remade!.Hash);
        Assert.NotNull(w.Store.ByHash(lines[0].Img!));                        // and held again
        Assert.Null(w.Pictures.ByHash(lines[1].Img!));                        // inline bytes cannot be remade: unknown_image
        Assert.Null(w.Pictures.ByHash(new string('e', 64)));

        // A file that changed since is not served under the old hash.
        for (var b = 40; b < 46; b++) w.Store.Hold(Offered("filler " + b));
        w.Version = 2;
        Assert.Null(w.Pictures.ByHash(lines[0].Img!));
    }

    // ---- the watcher's diff ---------------------------------------------------------------------------------------

    private static TranscriptWatch.WireLine L(string role, string text, string? img = null) =>
        TranscriptWatch.Line(role, text, 1) with { Img = img };

    [Fact]
    public void Every_row_is_compared_and_the_tail_runs_from_the_first_that_differs()
    {
        var a = new string('a', 64);
        var b = new string('b', 64);
        List<TranscriptWatch.WireLine> held = [L("user", "hi"), L("assistant", "here"), L("assistant", "", a), L("system", "Read")];

        Assert.Equal((TranscriptWatch.Change.None, 0), TranscriptWatch.DiffRows(held, [.. held]));
        Assert.Equal((TranscriptWatch.Change.Tail, 4), TranscriptWatch.DiffRows(held, [.. held, L("assistant", "more")]));
        Assert.Equal((TranscriptWatch.Change.Restate, 2), TranscriptWatch.DiffRows(held, [held[0], held[1], L("assistant", "", b), held[3]]));
        Assert.Equal((TranscriptWatch.Change.Restate, 2), TranscriptWatch.DiffRows(held, [held[0], held[1], L("assistant", "", b), L("assistant", "", a), held[3]]));
        Assert.Equal((TranscriptWatch.Change.Restate, 3), TranscriptWatch.DiffRows(held, [held[0], held[1], held[2], L("system", "Read more")]));
        Assert.Equal((TranscriptWatch.Change.Reset, 0), TranscriptWatch.DiffRows(held, [held[0], held[1], held[3]]));
        Assert.Equal((TranscriptWatch.Change.Reset, 0), TranscriptWatch.DiffRows(held, [L("user", "other"), held[1], held[2], held[3]]));
        Assert.Equal((TranscriptWatch.Change.Tail, 0), TranscriptWatch.DiffRows([], [L("user", "hi")]));
        Assert.False(TranscriptWatch.Same(L("assistant", "", a), L("assistant", "", b)));
        Assert.True(TranscriptWatch.Same(L("assistant", "x"), TranscriptWatch.Line("assistant", "x", 99)));
    }

    [Fact]
    public void A_picture_line_appearing_mid_thread_is_restated_from_its_row_not_the_last()
    {
        var a = new string('a', 64);
        var file = new List<TranscriptWatch.WireLine> { L("user", "hi"), L("assistant", "here"), L("system", "Read") };
        var stamp = 1L;
        var watcher = new TranscriptWatcher("ph", "s", new TranscriptWatcher.Seams(() => "/t",
            p => new TranscriptWatcher.Stamp(p, stamp, DateTime.UnixEpoch), _ => file));
        watcher.Start();

        file = [file[0], file[1], L("assistant", "", a), file[2]];
        stamp = 2;
        var now = DateTimeOffset.UnixEpoch;
        Assert.Empty(watcher.Poll(now));
        var window = JsonDocument.Parse(watcher.Poll(now.AddMilliseconds(300)).Single()).RootElement;
        Assert.Equal((2, 4, true), (window.GetProperty("from_line").GetInt32(), window.GetProperty("total").GetInt32(), window.GetProperty("live").GetBoolean()));
        Assert.Equal([a, null], window.GetProperty("lines").EnumerateArray().Select(l => l.TryGetProperty("img", out var i) ? i.GetString() : null));
    }

    [Fact]
    public void A_watchers_release_runs_its_seams_release_and_a_seam_without_one_is_fine()
    {
        var released = 0;
        new TranscriptWatcher("ph", "s", new TranscriptWatcher.Seams(() => null, _ => null, _ => null) { Release = () => released++ }).Release();
        new TranscriptWatcher("ph", "s", new TranscriptWatcher.Seams(() => null, _ => null, _ => null)).Release();
        Assert.Equal(1, released);
    }
}
