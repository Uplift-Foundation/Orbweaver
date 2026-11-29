using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21), through the link: a Muse row, and every delta for one, goes only to a phone that
// said muse_rows true, and flipping the key re-sends a whole roster in either direction.
public partial class RelayLinkTests
{
    private static RelaySession MuseRow(string state = "idle") =>
        new("muse:main", "muse", "Muse", "", state, null, null, MuseDim: false);

    private static IEnumerable<JsonElement> StateFrames(FakePhone phone, IEnumerable<string> frames) =>
        frames.Select(f => J(f)).Where(e => e.GetProperty("class").GetString() == "state")
            .Select(e => phone.OpenFromDesktop(e.ToString()));

    [Fact]
    public void A_phone_that_did_not_ask_is_never_sent_a_muse_row_or_a_delta_for_one()
    {
        var (link, _, phone, _, _) = Paired();
        var first = RosterIn(phone, link.OnScan([Row("c1"), MuseRow()]));
        Assert.NotNull(first);
        Assert.Equal(["c1"], first!.Value.GetProperty("sessions").EnumerateArray().Select(r => r.GetProperty("session_id").GetString()));

        // The Muse row starts generating: no frame at all for this phone, and no sequence number spent.
        Assert.Empty(StateFrames(phone, link.OnScan([Row("c1"), MuseRow("generating")])));
        // A real change to a row it was sent is still a delta, numbered from where the roster left off.
        var delta = StateFrames(phone, link.OnScan([Row("c1", "generating"), MuseRow("generating")])).Single();
        Assert.Equal(("delta", 2L), (delta.GetProperty("t").GetString(), delta.GetProperty("seq").GetInt64()));
        // The Muse row ends: its removal is withheld too.
        Assert.DoesNotContain(StateFrames(phone, link.OnScan([Row("c1", "generating")])),
            f => f.TryGetProperty("session_id", out var s) && s.GetString() == "muse:main");
    }

    [Fact]
    public void A_phone_that_asked_is_sent_the_rows_and_their_deltas_and_flipping_the_key_resends_the_roster()
    {
        var (link, _, phone, _, _) = Paired();
        RosterIn(phone, link.OnScan([Row("c1"), MuseRow()]));

        var on = RosterIn(phone, link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"all","amber_members":true,"muse_rows":true}""")));
        Assert.NotNull(on);
        Assert.Equal("muse", RowOf(on!.Value, "muse:main").GetProperty("cli").GetString());

        var delta = StateFrames(phone, link.OnScan([Row("c1"), MuseRow("generating")])).Single();
        Assert.Equal("muse:main", delta.GetProperty("session_id").GetString());

        // A prefs frame that leaves muse_rows as it was sends no roster.
        Assert.Null(RosterIn(phone, link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"leads","muse_rows":true}"""))));
        // Turning it off takes the rows away with a fresh roster.
        var off = RosterIn(phone, link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"all"}""")));
        Assert.NotNull(off);
        Assert.DoesNotContain(off!.Value.GetProperty("sessions").EnumerateArray(), r => r.GetProperty("session_id").GetString() == "muse:main");
    }

    [Fact]
    public void The_roster_of_a_phone_that_did_not_ask_is_byte_for_byte_the_roster_without_muse_rows()
    {
        var gated = RelayRoster.ForPhone([Row("c1"), MuseRow()], paperclipPersonas: false);
        var never = new[] { Row("c1") };
        Assert.Equal(System.Text.Encoding.UTF8.GetString(new RelayPhoneStream().Roster(never)),
            System.Text.Encoding.UTF8.GetString(new RelayPhoneStream().Roster(gated)));
    }
}

public partial class RelayLinkTests
{
    [Fact]
    public void Chat_picture_windows_seal_to_the_asking_phone_as_chat_under_the_cimg_ck()
    {
        var (link, _, phone, _, _) = Paired();
        var hash = new string('a', 64);
        var window = link.SendChatImageWindow(phone.Id, hash, """{"t":"chat_image"}""").Single();
        Assert.Equal(("chat", RelayCrypto.Ck(RelayCrypto.CoalesceKey(phone.Base()), "cimg:" + hash)),
            (J(window).GetProperty("class").GetString(), CkOf(window)));
        Assert.Equal("chat_image", phone.OpenFromDesktop(window).GetProperty("t").GetString());

        Assert.Empty(link.SendChatImageWindow("ph_nobody", hash, "{}"));
        link.OnFrame(Presence(phone.Id, false));
        Assert.Empty(link.SendChatImageWindow(phone.Id, hash, "{}"));      // offline: dropped, never queued
        link.Disconnected();
        Assert.Empty(link.SendChatImageWindow(phone.Id, hash, "{}"));      // not welcomed
    }
}

public partial class RelayLinkTests
{
    private static RelaySession MuseDetailRow(string detail, string state = "idle") =>
        new("muse:main", "muse", "Muse", "", state, null, null, MuseDetail: detail);

    [Fact]
    public void A_snippet_change_on_a_live_row_is_no_roster_and_one_delta_per_window_to_a_phone_that_asked()
    {
        var (link, _, phone, _, _) = Paired();
        link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"all","amber_members":true,"muse_rows":true}"""));
        RosterIn(phone, link.OnScan([Row("c1"), MuseDetailRow("one")]));

        // The snippet changes straight away: held, so no frame at all this scan.
        Assert.Empty(StateFrames(phone, link.OnScan([Row("c1"), MuseDetailRow("two")])));
        // Past the window (a later scan, with the clock moved) it is one delta carrying the detail alone.
        _now += RelaySessionBook.DetailEvery;
        var frames = StateFrames(phone, link.OnScan([Row("c1"), MuseDetailRow("two")])).ToList();
        var delta = Assert.Single(frames);
        Assert.Equal(("delta", "muse:main", "two"), (delta.GetProperty("t").GetString(), delta.GetProperty("session_id").GetString(), delta.GetProperty("detail").GetString()));
        Assert.False(delta.TryGetProperty("state", out _));
    }

    [Fact]
    public void A_snippet_change_is_never_sent_to_a_phone_that_did_not_ask()
    {
        var (link, _, phone, _, _) = Paired();
        RosterIn(phone, link.OnScan([Row("c1"), MuseDetailRow("one")]));
        _now += RelaySessionBook.DetailEvery;
        Assert.Empty(StateFrames(phone, link.OnScan([Row("c1"), MuseDetailRow("two")])));
    }

    // Contract 2.18: the bound stays 48,000. A maximal chat_image window must still get through the real sealing path under
    // the relay's 65,536-byte frame limit, with the bytes it will really carry (base64url, so + and / are not in it).
    [Fact]
    public void A_maximal_chat_image_window_sealed_and_enveloped_by_the_link_is_under_the_relays_frame_limit()
    {
        var (link, _, phone, _, _) = Paired();
        var bytes = new byte[600_000];
        new Random(21).NextBytes(bytes);                    // random bytes: the worst base64url text, every character in use
        var hash = MusePictureOffer.HashOf(bytes);
        var windows = MusePictureFrames.Windows(hash, "image/jpeg", bytes);
        Assert.True(Encoding.UTF8.GetByteCount(windows[0]) > TranscriptWatch.MaxWindowBytes - 4);   // it is a maximal one
        var biggest = 0;
        foreach (var window in windows)
        {
            var envelope = Assert.Single(link.SendChatImageWindow(phone.Id, hash, window));
            biggest = Math.Max(biggest, Encoding.UTF8.GetByteCount(envelope));
            Assert.Equal("chat_image", phone.OpenFromDesktop(envelope).GetProperty("t").GetString());
        }
        Assert.True(biggest < RelayLink.MaxFrameBytes, $"{biggest} bytes against a limit of {RelayLink.MaxFrameBytes}");
    }
}
