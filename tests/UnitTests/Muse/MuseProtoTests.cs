using System.Text;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// Every expected hex string here was produced by the reference protobuf
// library (Python google.protobuf) from muse-cli's desc0.bin / desc1.bin,
// building the messages the way muse-cli's gateway.py builds them. So these
// compare against the wire format the working client emits, not against this
// codec's own idea of it.
public class MuseProtoTests
{
    private const string FrameGet =
        "080112540a0347455412152f636861742f686973746f72793f6c696d69743d311a340a0c782d726571756573742d6964122430303030303030302d303030302d343030302d383030302d3030303030303030303030312801";

    private static string Hex(byte[] b) => Convert.ToHexStringLower(b);
    private static byte[] Bin(string s) => Convert.FromHexString(s);

    private static MuseServiceFrame GetFrame() => new(1)
    {
        Request = new MuseAppRequest("GET", "/chat/history?limit=1",
            [new MuseHeader("x-request-id", "00000000-0000-4000-8000-000000000001")], [], true),
    };

    [Fact]
    public void A_get_request_encodes_exactly_as_the_reference_client_sends_it()
    {
        var frame = GetFrame().Encode();
        Assert.Equal(FrameGet, Hex(frame));

        // service 0 is the proto3 default and is not written.
        var request = MuseEnvelope.EncodeRequest(MuseService.Daemon, frame);
        Assert.Equal("1258" + FrameGet, Hex(request));

        // chunk_index 0 IS written: the transport frame's fields are optional.
        var transport = new MuseTransportFrame(-2, 0, 1, request).Encode();
        Assert.Equal("08feffffffffffffffff0110001801225a1258" + FrameGet, Hex(transport));
    }

    [Fact]
    public void A_post_with_a_body_to_another_service_matches_the_reference()
    {
        var frame = new MuseServiceFrame(300)
        {
            Request = new MuseAppRequest("POST", "/chat/send",
                [new MuseHeader("x-request-id", "r"), new MuseHeader("content-type", "application/json")],
                Encoding.UTF8.GetBytes("{\"text\":\"hi\"}"), true),
        };

        var wire = MuseEnvelope.EncodeRequest(MuseService.Vault, frame.Encode());

        Assert.Equal(
            "0802125d08ac0212580a04504f5354120a2f636861742f73656e641a110a0c782d726571756573742d69641201721a200a0c636f6e74656e742d7479706512106170706c69636174696f6e2f6a736f6e220d7b2274657874223a226869227d2801",
            Hex(wire));

        var (service, inner) = MuseEnvelope.DecodeRequest(wire);
        Assert.Equal(MuseService.Vault, service);

        var back = MuseServiceFrame.Decode(inner);
        Assert.Equal(300, back.StreamId);
        Assert.Equal("POST", back.Request!.Verb);
        Assert.Equal("/chat/send", back.Request.Path);
        Assert.Equal(new MuseHeader("content-type", "application/json"), back.Request.Headers[1]);
        Assert.Equal("{\"text\":\"hi\"}", Encoding.UTF8.GetString(back.Request.Body));
        Assert.True(back.Request.EndBody);
    }

    [Fact]
    public void A_response_decodes_from_the_bytes_the_server_side_library_writes()
    {
        var frame = MuseServiceFrame.Decode(MuseEnvelope.DecodeResponse(Bin(
            "0a3808071a3408c80112200a0c436f6e74656e742d5479706512106170706c69636174696f6e2f6a736f6e1a0b7b226f6b223a747275657d2001")));

        Assert.Equal(7, frame.StreamId);
        Assert.Null(frame.Request);
        Assert.Equal(200, frame.Response!.Status);
        Assert.Equal(new MuseHeader("Content-Type", "application/json"), Assert.Single(frame.Response.Headers));
        Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(frame.Response.Body));
        Assert.True(frame.Response.EndBody);

        // ...and encodes back to the same bytes, which is what a fake gateway
        // in the integration suite relies on.
        Assert.Equal(
            "0a3808071a3408c80112200a0c436f6e74656e742d5479706512106170706c69636174696f6e2f6a736f6e1a0b7b226f6b223a747275657d2001",
            Hex(MuseEnvelope.EncodeResponse(frame.Encode())));
    }

    [Fact]
    public void An_open_response_body_chunks_and_a_reset_all_round_trip()
    {
        var open = MuseServiceFrame.Decode(Bin("08071a03089403"));
        Assert.Equal(404, open.Response!.Status);
        Assert.False(open.Response.EndBody);
        Assert.Empty(open.Response.Body);
        Assert.Equal("08071a03089403", Hex(open.Encode()));

        var chunk = MuseServiceFrame.Decode(Bin("080922070a056c696e650a"));
        Assert.Equal("line\n", Encoding.UTF8.GetString(chunk.BodyChunk!.Data));
        Assert.False(chunk.BodyChunk.EndBody);
        Assert.Equal("080922070a056c696e650a", Hex(chunk.Encode()));

        var end = MuseServiceFrame.Decode(Bin("080922021001"));
        Assert.True(end.BodyChunk!.EndBody);
        Assert.Empty(end.BodyChunk.Data);
        Assert.Equal("080922021001", Hex(end.Encode()));

        var reset = MuseServiceFrame.Decode(Bin("08042a0d08061209766d2061736c656570"));
        Assert.Equal(new MuseReset(6, "vm asleep"), reset.Reset);
        Assert.Equal("08042a0d08061209766d2061736c656570", Hex(reset.Encode()));
    }

    [Fact]
    public void A_transport_chunk_round_trips_including_a_64_bit_id()
    {
        var frame = MuseTransportFrame.Decode(Bin("0881808080808080101002180322020102"));

        Assert.Equal(9007199254740993, frame.ChunkId);
        Assert.Equal(2u, frame.ChunkIndex);
        Assert.Equal(3u, frame.TotalChunks);
        Assert.Equal(new byte[] { 1, 2 }, frame.Payload);
        Assert.Equal("0881808080808080101002180322020102", Hex(frame.Encode()));

        Assert.Equal(-2, MuseTransportFrame.Decode(new MuseTransportFrame(-2, 0, 1, []).Encode()).ChunkId);
    }

    [Fact]
    public void Empty_messages_decode_to_defaults()
    {
        var transport = MuseTransportFrame.Decode([]);
        Assert.Equal(new MuseTransportFrame(0, 0, 0, transport.Payload), transport);
        Assert.Empty(transport.Payload);

        var frame = MuseServiceFrame.Decode([]);
        Assert.Equal(0, frame.StreamId);
        Assert.Null(frame.Response);
        Assert.Empty(new MuseServiceFrame(0).Encode());

        Assert.Empty(MuseEnvelope.DecodeResponse([]));
        Assert.Empty(MuseEnvelope.EncodeResponse([]));
        Assert.Equal((MuseService.Daemon, Array.Empty<byte>()), MuseEnvelope.DecodeRequest([]));

        // Each nested kind, present but empty.
        Assert.Equal("", MuseServiceFrame.Decode(Bin("1200")).Request!.Verb);
        Assert.Equal(0, MuseServiceFrame.Decode(Bin("1a00")).Response!.Status);
        Assert.Empty(MuseServiceFrame.Decode(Bin("2200")).BodyChunk!.Data);
        Assert.Equal(new MuseReset(0, ""), MuseServiceFrame.Decode(Bin("2a00")).Reset);
        Assert.Equal("2a00", Hex(new MuseServiceFrame(0) { Reset = new MuseReset(0, "") }.Encode()));
    }

    // The schema is the server's and can grow: a field this client has never
    // heard of, at every nesting level and in every wire type, is stepped over.
    [Fact]
    public void Unknown_fields_are_skipped_at_every_level()
    {
        // field 15: varint(78), fixed64(79), bytes(7a), fixed32(7d)
        const string junk = "7801" + "790102030405060708" + "7a03616263" + "7d01020304";

        var transport = MuseTransportFrame.Decode(Bin(junk + "1801"));
        Assert.Equal(1u, transport.TotalChunks);

        Assert.Equal(new byte[] { 5 }, MuseEnvelope.DecodeResponse(Bin(junk + "0a0105")));
        Assert.Equal(MuseService.Authd, MuseEnvelope.DecodeRequest(Bin(junk + "0803")).Service);

        var header = junk + "0a016b";                       // Header{key="k"} + junk
        var headerField = "0a" + Len(header) + header;
        Assert.Equal("k", MuseServiceFrame.Decode(Bin(junk + Wrap("12", junk + "1a" + Len(header) + header)))
            .Request!.Headers[0].Key);
        Assert.Equal("k", MuseServiceFrame.Decode(Bin(Wrap("1a", junk + "12" + Len(header) + header)))
            .Response!.Headers[0].Key);
        Assert.True(MuseServiceFrame.Decode(Bin(Wrap("22", junk + "1001"))).BodyChunk!.EndBody);
        Assert.Equal(2, MuseServiceFrame.Decode(Bin(Wrap("2a", junk + "0802"))).Reset!.Code);
        Assert.NotEmpty(headerField);

        static string Len(string hex) => (hex.Length / 2).ToString("x2");
        static string Wrap(string tag, string hex) => tag + Len(hex) + hex;
    }

    [Theory]
    [InlineData("08")]                         // varint cut off
    [InlineData("08ffffffffffffffffffff01")]   // varint of eleven bytes
    [InlineData("2205aa")]                     // bytes longer than the message
    [InlineData("79010203")]                   // fixed64 cut off
    [InlineData("7d0102")]                     // fixed32 cut off
    [InlineData("7b")]                         // group start, which proto3 never sends
    public void Malformed_input_is_refused_rather_than_half_read(string hex)
    {
        Assert.Throws<InvalidDataException>(() => MuseTransportFrame.Decode(Bin(hex)));
    }

    [Fact]
    public void A_negative_status_survives_the_round_trip()
    {
        var frame = new MuseServiceFrame(1) { Response = new MuseAppResponse(-1, [], [], false) };
        Assert.Equal(-1, MuseServiceFrame.Decode(frame.Encode()).Response!.Status);

        var reset = new MuseServiceFrame(1) { Reset = new MuseReset(-3, "x") };
        Assert.Equal(-3, MuseServiceFrame.Decode(reset.Encode()).Reset!.Code);
    }

    [Fact]
    public void A_response_with_status_zero_and_a_reset_with_code_zero_round_trip_without_those_fields()
    {
        var response = new MuseServiceFrame(7) { Response = new MuseAppResponse(0, [], [1, 2], true) };
        var back = MuseServiceFrame.Decode(response.Encode());
        Assert.Equal(0, back.Response!.Status);
        Assert.Equal(new byte[] { 1, 2 }, back.Response.Body);

        var reset = new MuseServiceFrame(8) { Reset = new MuseReset(0, "bye") };
        var resetBack = MuseServiceFrame.Decode(reset.Encode());
        Assert.Equal((0, "bye"), (resetBack.Reset!.Code, resetBack.Reset.Reason));
    }
}
