using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 (frames-v25) through RelayRemote's handler: a watched Claude Code session's backfill carries img on its
// picture lines, chat_image serves a CLI hash and refuses one never offered, and every way a watch ends (unwatch,
// re-watch, a page's own read, a disconnect, the phone going offline, the session leaving) lets its pins go.
public class RelayCliPictureWatchTests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, JsonElement Body)> Replies = [];
        public readonly List<JsonElement> Windows = [];
        public readonly List<JsonElement> Images = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, J(plaintext))); }
        public void Window(string phoneId, string sessionId, string plaintext) { lock (this) Windows.Add(J(plaintext)); }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => true;
        public bool ChatImageWindow(string phoneId, string hash, string plaintext) { lock (this) Images.Add(J(plaintext)); return true; }
    }

    private const string Cwd = "/Users/dev/Source/app";
    private const string Shot = "/Users/dev/Source/app/shot.png";

    private static MusePictureOffer.Offered Offered(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new MusePictureOffer.Offered(MusePictureOffer.HashOf(bytes), "image/jpeg", bytes);
    }

    private sealed class Reader : IPeerFileSource
    {
        public PeerFileStat Stat(string canonical) => canonical == Shot ? new PeerFileStat(PeerFileKind.Regular, 10, 1, false) : default;
        public Stream? Open(string canonical) => null;
    }

    private sealed class Desk
    {
        public readonly Sent Sent = new();
        public readonly MusePictureOffer Store = new(capacity: 8);
        public readonly RelayCliPictures Pictures;
        public readonly RelayRemote Remote;
        public List<ChatTurn> Turns;
        public long Length = 1;
        public Action? OnRead;

        public Desk(bool pictures = true, bool browse = true, bool turnsSeam = true)
        {
            Pictures = new RelayCliPictures(new RelayCliPictures.Seams(Store, p => Offered("jpeg of " + p), b => Offered("small " + b.Length)));
            Turns =
            [
                new ChatTurn { Role = ChatRole.User, Text = "show me", At = DateTimeOffset.UnixEpoch },
                new ChatTurn { Role = ChatRole.Assistant, Text = "here:\n" + Shot, At = DateTimeOffset.UnixEpoch },
                new ChatTurn { Role = ChatRole.Assistant, Text = "shot.png", At = DateTimeOffset.UnixEpoch, PicturePath = Shot, IsPicture = true },
                new ChatTurn { Role = ChatRole.System, Text = "Read: c.png", At = DateTimeOffset.UnixEpoch },
                new ChatTurn { Role = ChatRole.System, Text = "c.png", At = DateTimeOffset.UnixEpoch, ImageBytes = [1, 2, 3], IsPicture = true },
            ];
            var fs = new FakeBrowseFileSystem("/Users/dev", false, ["/", "/Users"], [])
                .Add("/").Add("/Users").Add("/Users/dev").Add("/Users/dev/Source").Add(Cwd).Add(Shot, BrowseKind.File);
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => DateTimeOffset.FromUnixTimeSeconds(1796025600),
                _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => "/t", p => new TranscriptWatcher.Stamp(p, Length, DateTime.UnixEpoch),
                        _ => Turns.Where(t => !ChatTailWindow.IsPictureTurn(t)).Select(TranscriptWatch.From).ToList())
                    { Turns = turnsSeam ? _ => { OnRead?.Invoke(); return Turns; } : null },
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
                _ => { })
            {
                ChatImages = Pictures.ByHash,
                CliPictures = pictures ? Pictures : null,
                Browse = browse ? new RelayRemote.BrowseSeams(fs, () => new BrowseSettings([], false), TimeSpan.FromSeconds(5)) { Files = new Reader() } : null,
            }, Sent, new NonceWindow());
            Remote.OnStatuses([("s1", new SessionStatus { Source = SessionSource.ClaudeCode, TranscriptPath = "/t", Cwd = Cwd })]);
        }

        public List<JsonElement> Lines(int window = 0) => Sent.Windows[window].GetProperty("lines").EnumerateArray().ToList();
        public static string? Img(JsonElement line) => line.TryGetProperty("img", out var i) ? i.GetString() : null;
        public bool Pinned(string hash)
        {
            // A pinned picture survives the store filling past its capacity.
            for (var i = 0; i < 12; i++) Store.Hold(Offered("filler " + i + " " + Guid.NewGuid()));
            return Store.ByHash(hash) is not null;
        }
    }

    private static readonly string ShotHash = Offered("jpeg of " + Shot).Hash;
    private static readonly string ReadHash = Offered("small 3").Hash;

    [Fact]
    public async Task A_watched_cli_session_backfills_its_pictures_and_chat_image_serves_them()
    {
        var d = new Desk();
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        Assert.Equal(5, d.Sent.Replies.Single().Body.GetProperty("total").GetInt32());
        var lines = d.Lines();
        Assert.Equal([null, null, ShotHash, null, ReadHash], lines.Select(Desk.Img));
        Assert.Equal(["user", "assistant", "assistant", "system", "system"], lines.Select(l => l.GetProperty("role").GetString()));
        Assert.Equal(("shot.png", "c.png"), (lines[2].GetProperty("text").GetString(), lines[4].GetProperty("text").GetString()));

        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r2", ShotHash));
        Assert.Equal(ShotHash, d.Sent.Images.Single().GetProperty("hash").GetString());

        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r3", new string('e', 64)));
        Assert.Equal("unknown_image", d.Sent.Replies.Last().Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Without_a_picture_host_or_a_turns_seam_the_picture_lines_are_left_out_and_a_path_needs_the_browse_seam()
    {
        foreach (var d in new[] { new Desk(pictures: false), new Desk(turnsSeam: false) })
        {
            await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
            Assert.Equal(["show me", "here:\n" + Shot, "Read: c.png"], d.Lines().Select(l => l.GetProperty("text").GetString()));
        }

        var noShare = new Desk(browse: false);
        await noShare.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        Assert.Equal([null, null, null, ReadHash], noShare.Lines().Select(Desk.Img));
    }

    [Fact]
    public async Task Unwatch_lets_the_watchs_pictures_go()
    {
        var d = new Desk();
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        Assert.True(d.Pinned(ShotHash));
        await d.Remote.HandleAsync("ph", [], new UnwatchRequest("r2", "s1"));
        Assert.False(d.Pinned(ShotHash));
    }

    [Fact]
    public async Task A_re_watch_replaces_the_pins_rather_than_doubling_them()
    {
        var d = new Desk();
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r2", "s1", null));
        await d.Remote.HandleAsync("ph", [], new UnwatchRequest("r3", "s1"));
        Assert.False(d.Pinned(ReadHash));
    }

    [Fact]
    public async Task A_page_reads_without_pinning_and_the_subscription_keeps_its_own()
    {
        var d = new Desk();
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r2", "s1", 3));
        Assert.Equal(ShotHash, Desk.Img(d.Lines(1)[2]));
        Assert.True(d.Pinned(ShotHash));
        await d.Remote.HandleAsync("ph", [], new UnwatchRequest("r3", "s1"));
        Assert.False(d.Pinned(ShotHash));
    }

    [Fact]
    public async Task A_disconnect_the_phone_going_offline_or_the_session_leaving_ends_the_pins()
    {
        var a = new Desk();
        await a.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        a.Remote.Disconnected();
        Assert.False(a.Pinned(ShotHash));

        var b = new Desk();
        await b.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        b.Remote.PhoneOffline("ph");
        Assert.False(b.Pinned(ShotHash));

        var c = new Desk();
        await c.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        c.Remote.OnStatuses([]);
        Assert.False(c.Pinned(ShotHash));
    }

    [Fact]
    public async Task Unwatching_what_was_never_watched_is_still_unwatched_and_a_vanished_transcript_reads_as_none()
    {
        var d = new Desk();
        await d.Remote.HandleAsync("ph", [], new UnwatchRequest("r1", "s1"));
        Assert.Equal("unwatched", d.Sent.Replies.Single().Body.GetProperty("code").GetString());

        d.Turns = null!;
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r2", "s1", null));
        Assert.Equal(0, d.Sent.Replies.Last().Body.GetProperty("total").GetInt32());
        Assert.Empty(d.Sent.Windows);
    }

    // The scan lands between the watch's lookup and its read: the session has no folder any more, so a picture that only
    // its folder let through is not offered by that read.
    [Fact]
    public async Task A_session_leaving_the_roster_mid_read_offers_no_picture_its_folder_let_through()
    {
        var d = new Desk();
        d.OnRead = () => d.Remote.OnStatuses([]);
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        Assert.Equal([null, null, null, ReadHash], d.Lines().Select(Desk.Img));
    }

    [Fact]
    public async Task A_picture_that_becomes_offerable_mid_thread_is_restated_from_its_row()
    {
        var d = new Desk();
        var hidden = d.Turns[2];
        d.Turns.RemoveAt(2);
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        Assert.Equal(4, d.Lines().Count);

        d.Turns.Insert(2, hidden);
        d.Length = 2;
        var now = DateTimeOffset.FromUnixTimeSeconds(1796025600);
        d.Remote.Tick(now);
        d.Remote.Tick(now.AddMilliseconds(300));
        var tail = d.Sent.Windows.Last();
        Assert.Equal((2, 5, true), (tail.GetProperty("from_line").GetInt32(), tail.GetProperty("total").GetInt32(), tail.GetProperty("live").GetBoolean()));
        Assert.Equal([ShotHash, null, ReadHash], tail.GetProperty("lines").EnumerateArray().Select(Desk.Img));
    }
}
