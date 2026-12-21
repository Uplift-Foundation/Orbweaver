using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-584: relay-probe's stand-in phone writes frames-v31 the way a phone does, so what QA sends a real desk from the mini is
/// byte for byte what the vectors say a phone sends. The parts are cut greedily at 40,000 bytes and the last is what is left.
/// </summary>
public class PhonePictureSendTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v31-vectors.json"))).RootElement;
    private static readonly JsonElement Jpeg = V.GetProperty("picture");
    private static readonly JsonElement Png = Jpeg.GetProperty("png");
    private static readonly string Ref = Jpeg.GetProperty("ref").GetString()!;

    private static PhonePictureSend.Picture PictureOf(JsonElement p) => PhonePictureSend.Of(Convert.FromBase64String(p.GetProperty("bytes_b64").GetString()!));

    [Fact]
    public void The_picture_is_read_for_what_it_is_by_its_bytes_and_its_hash_is_the_vectors()
    {
        var jpeg = PictureOf(Jpeg);
        Assert.Equal((Jpeg.GetProperty("hash").GetString(), "image/jpeg", 85206), (jpeg.Hash, jpeg.Mime, jpeg.Bytes.Length));
        var png = PictureOf(Png);
        Assert.Equal((Png.GetProperty("hash").GetString(), "image/png"), (png.Hash, png.Mime));
        Assert.Equal("application/octet-stream", PhonePictureSend.Of([1, 2, 3]).Mime);
        Assert.Equal("image/png", PhonePictureSend.Of([1, 2, 3], "image/png").Mime);            // a text file declared as a picture: the negative control
    }

    [Fact]
    public void The_header_is_the_vectors_bytes()
    {
        var one = V.GetProperty("headers").GetProperty("cases").EnumerateArray().First(c => c.GetProperty("name").GetString() == "one_picture");
        var send = new PhonePictureSend(V.GetProperty("inputs").GetProperty("session_id").GetString()!, "look at this", [PictureOf(Jpeg)]);
        Assert.Equal(one.GetProperty("frame").GetString(), send.Header());

        var two = V.GetProperty("headers").GetProperty("cases").EnumerateArray().First(c => c.GetProperty("name").GetString() == "two_pictures_empty_caption");
        Assert.Equal(two.GetProperty("frame").GetString(), new PhonePictureSend("0f6c4f2a", "", [PictureOf(Jpeg), PictureOf(Png)]).Header());
    }

    [Fact]
    public void The_parts_are_cut_where_the_vectors_cut_them_and_each_fits_40000_bytes()
    {
        var expected = Jpeg.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("plaintext").GetString()).ToList();
        var parts = PhonePictureSend.Parts(Ref, PictureOf(Jpeg)).ToList();
        Assert.Equal(expected, parts);
        Assert.All(parts, p => Assert.True(System.Text.Encoding.UTF8.GetByteCount(p) <= 40_000));
        Assert.Equal(3, parts.Count);
        Assert.Equal(Png.GetProperty("parts")[0].GetProperty("plaintext").GetString(), Assert.Single(PhonePictureSend.Parts(Ref, PictureOf(Png))));
    }

    [Fact]
    public void Only_the_wanted_pictures_are_sent_in_header_order()
    {
        var send = new PhonePictureSend("s", "", [PictureOf(Jpeg), PictureOf(Png)]);
        Assert.Equal(1, send.PartsFor(Ref, [PictureOf(Png).Hash]).Count());
        Assert.Equal(4, send.PartsFor(Ref, [PictureOf(Png).Hash, PictureOf(Jpeg).Hash]).Count());
        Assert.Empty(send.PartsFor(Ref, []));
        Assert.Contains(PictureOf(Jpeg).Hash, send.PartsFor(Ref, [PictureOf(Png).Hash, PictureOf(Jpeg).Hash]).First());      // jpeg first: header order, not want order
    }

    [Fact]
    public void A_reply_is_read_for_its_want_and_described_in_a_line()
    {
        var ready = JsonDocument.Parse(PicFrames.ReadyReply(Ref, "s", ["a", "b"])).RootElement;
        Assert.Equal(["a", "b"], PhonePictureSend.Want(ready));
        var sent = JsonDocument.Parse(PicFrames.SentReply(Ref, "s", [(new string('f', 64), "not_picture")])).RootElement;
        Assert.Null(PhonePictureSend.Want(sent));
        Assert.Equal("ok pic_sent failed=[ffffffff:not_picture]", PhonePictureSend.Describe(sent));
        var err = JsonDocument.Parse(PicFrames.ErrReply(Ref, "not_at_prompt", "s", "waiting on a dialog", [])).RootElement;
        Assert.Equal("err not_at_prompt why=\"waiting on a dialog\"", PhonePictureSend.Describe(err));
        Assert.Null(PhonePictureSend.Want(JsonDocument.Parse("{\"t\":\"ok\",\"code\":\"typed\"}").RootElement));
    }
}
