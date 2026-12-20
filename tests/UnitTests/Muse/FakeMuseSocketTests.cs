using System.Text;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// The fake is test infrastructure, but every slice leans on it, so the behaviours
// they rely on are pinned here: a broken fake otherwise shows up as a dozen
// unrelated red tests in other slices.
public class FakeMuseSocketTests
{
    [Fact]
    public async Task A_gateway_opens_over_a_real_handshake_and_a_request_round_trips()
    {
        var (gw, far, _) = await FakeMuseSocket.OpenGatewayAsync();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("GET", "/tasks"), CancellationToken.None);
        var (req, service) = await far.ReadRequestAsync();
        far.Send(FakeMuseSocket.Response(req.StreamId, 200, "{\"ok\":true,\"result\":3}", end: true));

        Assert.Equal(MuseService.Daemon, service);
        Assert.Equal(3, (await call.WaitAsync(FakeMuseSocket.Wait)).Result().GetInt32());
    }

    [Fact]
    public async Task A_tampered_second_message_is_refused_by_the_initiator()
    {
        var far = new FakeMuseSocket();
        var opening = MuseGateway.OpenAsync(far, CancellationToken.None, _ => { });
        await far.HandshakeAsync(tamper: true);

        await Assert.ThrowsAnyAsync<Exception>(() => opening.WaitAsync(FakeMuseSocket.Wait));
    }

    [Fact]
    public async Task A_frame_over_one_message_goes_out_as_several_chunks_and_reassembles()
    {
        var (gw, far, _) = await FakeMuseSocket.OpenGatewayAsync();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("GET", "/big"), CancellationToken.None);
        await far.ReadRequestAsync();
        var big = new string('x', 150_000);
        far.Send(FakeMuseSocket.Response(1, 200, big, end: true));

        Assert.Equal(150_000, (await call.WaitAsync(FakeMuseSocket.Wait)).Body.Length);
    }

    [Fact]
    public async Task Chunks_of_two_replies_can_be_interleaved_by_hand()
    {
        var (gw, far, _) = await FakeMuseSocket.OpenGatewayAsync();
        await using var _gw = gw;

        var a = gw.RequestAsync(new MuseRequest("GET", "/a"), CancellationToken.None);
        var b = gw.RequestAsync(new MuseRequest("GET", "/b"), CancellationToken.None);
        await far.ReadRequestAsync();
        await far.ReadRequestAsync();
        var ca = far.Chunks(MuseEnvelope.EncodeResponse(FakeMuseSocket.Response(1, 200, "\"A\"", true).Encode()), 2);
        var cb = far.Chunks(MuseEnvelope.EncodeResponse(FakeMuseSocket.Response(2, 200, "\"B\"", true).Encode()), 2);
        foreach (var t in new[] { ca[0], cb[0], ca[1], cb[1] }) far.SendTransport(t);

        Assert.Equal("\"A\"", Encoding.UTF8.GetString((await a.WaitAsync(FakeMuseSocket.Wait)).Body));
        Assert.Equal("\"B\"", Encoding.UTF8.GetString((await b.WaitAsync(FakeMuseSocket.Wait)).Body));
    }

    [Fact]
    public async Task Body_chunk_helpers_carry_text_and_bytes()
    {
        var (gw, far, _) = await FakeMuseSocket.OpenGatewayAsync();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("GET", "/c"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FakeMuseSocket.Response(1, 200, "", end: false));
        far.Send(FakeMuseSocket.Chunk(1, "ab", end: false));
        far.Send(FakeMuseSocket.Chunk(1, "cd"u8.ToArray(), end: true));

        Assert.Equal("abcd", Encoding.UTF8.GetString((await call.WaitAsync(FakeMuseSocket.Wait)).Body));
    }

    [Fact]
    public async Task Closing_the_far_end_makes_the_next_receive_throw_closed()
    {
        var far = new FakeMuseSocket();
        far.Close();

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => far.ReceiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FailSends_throws_and_disposal_is_counted()
    {
        var far = new FakeMuseSocket { FailSends = new IOException("dead") };

        await Assert.ThrowsAsync<IOException>(() => far.SendAsync(new byte[1], CancellationToken.None));
        await far.DisposeAsync();
        Assert.Equal(1, far.Disposals);
    }

    [Fact]
    public async Task SendRaw_delivers_bytes_the_gateway_cannot_decrypt()
    {
        var far = new FakeMuseSocket();
        far.SendRaw([1, 2, 3]);

        Assert.Equal(new byte[] { 1, 2, 3 }, await far.ReceiveAsync(CancellationToken.None));
    }
}
