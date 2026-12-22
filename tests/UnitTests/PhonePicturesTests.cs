using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-584: frames-v31's reassembly beyond the vectors' cases: one message in flight per phone, a repeated ref, the 30 s clock
/// (from the last part taken, not from any part), a part for a message that is not the one in flight, and a hash the header
/// never named. The vectors' own cases are RelayV31VectorTests.
/// </summary>
public class PhonePicturesTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly byte[] Bytes = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
    private static readonly string Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes)).ToLowerInvariant();
    private static readonly string Other = new('a', 64);

    private static string B64Url(byte[] raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static PicSendRequest Header(string reference = "r1", params PicHeader[] pics) =>
        new(reference, "s", "hi", pics.Length == 0 ? [new PicHeader(Hash, "image/png", 100)] : pics);

    private static PicPartRequest Part(string picRef, int from, int count, string? hash = null, long total = 100) =>
        new("e", picRef, hash ?? Hash, total, from, B64Url(Bytes[from..(from + count)]));

    private static PhonePictures Begun(out PicSendRequest header, string reference = "r1", string phone = "ph")
    {
        var pics = new PhonePictures();
        header = Header(reference);
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin(phone, header, [null], "ready", T0).Kind);
        return pics;
    }

    [Fact]
    public void A_message_in_flight_is_whole_when_its_parts_are_and_is_taken_once()
    {
        var pics = Begun(out _);
        pics.Part("ph", Part("r1", 0, 60), T0);
        Assert.Empty(pics.TakeFinished(T0));              // not whole, not 30 s
        pics.Part("ph", Part("r1", 60, 40), T0.AddSeconds(1));
        var f = Assert.Single(pics.TakeFinished(T0.AddSeconds(1)));
        Assert.Equal(Bytes, f.Bytes[0]);
        Assert.Null(f.Reassembly[0]);
        Assert.Empty(pics.TakeFinished(T0.AddDays(1)));   // taken: never delivered twice
    }

    [Fact]
    public void Thirty_seconds_run_from_the_last_part_taken()
    {
        var pics = Begun(out _);
        pics.Part("ph", Part("r1", 0, 60), T0.AddSeconds(20));
        Assert.Empty(pics.TakeFinished(T0.AddSeconds(49.9)));          // 30 s from the part, not from the header
        var f = Assert.Single(pics.TakeFinished(T0.AddSeconds(50)));
        Assert.Equal(PicFrames.MissingPart, f.Reassembly[0]);
        Assert.Null(f.Bytes[0]);
    }

    [Fact]
    public void An_identical_duplicate_does_not_restart_the_clock()
    {
        var pics = Begun(out _);
        pics.Part("ph", Part("r1", 0, 60), T0.AddSeconds(10));
        pics.Part("ph", Part("r1", 0, 60), T0.AddSeconds(35));          // taken before: ignored, so not "the last part taken"
        Assert.Single(pics.TakeFinished(T0.AddSeconds(40)));
    }

    [Fact]
    public void A_message_with_nothing_wanted_is_done_at_once()
    {
        var pics = new PhonePictures();
        pics.Begin("ph", Header(), [PeerPictures.NoPictures], "ready", T0);
        var f = Assert.Single(pics.TakeFinished(T0));
        Assert.Equal([PeerPictures.NoPictures], f.Screened);
        Assert.Null(f.Bytes[0]);
        Assert.Null(f.Reassembly[0]);        // screened out at the header: its code is the header's, never a second one
    }

    [Fact]
    public void A_second_header_while_one_is_in_flight_is_busy_and_is_not_started()
    {
        var pics = Begun(out _);
        Assert.Equal(PhonePictures.Begun.Busy, pics.Begin("ph", Header("r2"), [null], "ready2", T0).Kind);
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin("other-phone", Header("r2"), [null], "ready2", T0).Kind);   // one per phone
        pics.Part("ph", Part("r2", 0, 100), T0);                                                                         // r2 was never ph's message
        pics.Part("ph", Part("r1", 0, 100), T0);
        Assert.Equal("r1", pics.TakeFinished(T0).Single(x => x.Phone == "ph").Ref);
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin("ph", Header("r3"), [null], "ready3", T0).Kind);          // free again
    }

    [Fact]
    public void A_repeated_ref_gets_what_it_was_answered_with_for_ten_minutes_and_is_never_started_again()
    {
        var pics = Begun(out var header);
        var again = pics.Begin("ph", header, [null], "ignored", T0.AddSeconds(5));
        Assert.Equal((PhonePictures.Begun.Repeat, "ready"), again);

        pics.Part("ph", Part("r1", 0, 100), T0);
        pics.TakeFinished(T0);
        pics.Remember("ph", "r1", "final", T0);
        Assert.Equal((PhonePictures.Begun.Repeat, "final"), pics.Begin("ph", header, [null], "x", T0.AddSeconds(599)));
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin("ph", header, [null], "x", T0.AddSeconds(600)).Kind);       // forgotten
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin("other", header, [null], "x", T0).Kind);                       // a ref is a phone's own
    }

    [Fact]
    public void Parts_that_belong_to_no_message_in_flight_are_dropped_without_a_trace()
    {
        var pics = new PhonePictures();
        pics.Part("ph", Part("r1", 0, 100), T0);               // nothing in flight
        Begun(out _).Part("ph", Part("r1", 0, 100), T0);
        var live = Begun(out _);
        live.Part("ph", new PicPartRequest("e", "r1", null, 100, 0, "AAAA"), T0);       // names no hash: nobody to blame
        live.Part("ph", Part("other-ref", 0, 100), T0);
        Assert.Empty(live.TakeFinished(T0));
        var f = Assert.Single(live.TakeFinished(T0.AddSeconds(30)));
        Assert.Equal(PicFrames.MissingPart, f.Reassembly[0]);
        Assert.Empty(f.Strays);
    }

    [Fact]
    public void A_hash_nobody_named_is_a_stray_once_and_one_the_desk_refused_is_not_failed_twice()
    {
        var pics = new PhonePictures();
        var header = Header("r1", new PicHeader(Hash, "image/png", 100), new PicHeader(Other, "image/gif", 5));
        pics.Begin("ph", header, [null, PeerPictures.NotPicture], "ready", T0);
        pics.Part("ph", Part("r1", 0, 100), T0);                                       // completes
        pics.Part("ph", Part("r1", 0, 5, Other, 5), T0);                               // refused at the header: ignored
        var stray = new string('b', 64);
        pics.Part("ph", Part("r1", 0, 5, stray, 5), T0);
        pics.Part("ph", Part("r1", 0, 5, stray, 5), T0);
        var f = Assert.Single(pics.TakeFinished(T0));
        Assert.Equal([(stray, PicFrames.BadPart)], f.Strays);
        Assert.Equal([null, null], f.Reassembly);
    }

    [Fact]
    public void A_part_missing_a_field_or_wrong_in_its_data_fails_only_its_picture()
    {
        foreach (var bad in new[]
        {
            new PicPartRequest("e", "r1", Hash, 100, null, "AAAA"),                       // no from_byte
            new PicPartRequest("e", "r1", Hash, null, 0, "AAAA"),                         // no bytes_total
            new PicPartRequest("e", "r1", Hash, 100, 0, null),                            // no data
            new PicPartRequest("e", "r1", Hash, 100, 0, ""),                              // empty
            new PicPartRequest("e", "r1", Hash, 100, 0, "AAAA=="),                        // padded
            new PicPartRequest("e", "r1", Hash, 100, 0, "AAA+"),                          // standard alphabet
            new PicPartRequest("e", "r1", Hash, 100, 0, "AAAAA"),                         // an impossible length
            new PicPartRequest("e", "r1", Hash, 99, 0, "AAAA"),                           // another total
            new PicPartRequest("e", "r1", Hash, 100, 0, B64Url(new byte[101])),           // past the end
        })
        {
            var pics = Begun(out _);
            pics.Part("ph", bad, T0);
            Assert.Equal(PicFrames.BadPart, Assert.Single(pics.TakeFinished(T0)).Reassembly[0]);
        }
    }

    [Fact]
    public void A_duplicate_that_runs_past_what_is_held_is_a_different_part()
    {
        var pics = Begun(out _);
        pics.Part("ph", Part("r1", 0, 50), T0);
        pics.Part("ph", Part("r1", 0, 60), T0);       // starts at a held offset but says more than is held: not a duplicate
        Assert.Equal(PicFrames.BadPart, Assert.Single(pics.TakeFinished(T0)).Reassembly[0]);
    }

    [Fact]
    public void Base64url_reads_the_alphabet_and_nothing_else()
    {
        Assert.True(Base64Url.Valid("AAAA"));
        Assert.True(Base64Url.Valid("-_-_"));
        Assert.True(Base64Url.Valid("ab"));                 // 2 mod 4: unpadded base64
        Assert.False(Base64Url.Valid("a"));
        Assert.False(Base64Url.Valid("ab=="));
        Assert.False(Base64Url.Valid("a+bc"));
        Assert.Equal([0xFB, 0xFF], Base64Url.Decode("-_8"));
    }
}
