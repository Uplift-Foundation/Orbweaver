using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Orbweaver.UnitTests.Muse;

// An in-memory IMuseSocket whose far end is the VM: it runs MuseNoiseHandshake as
// the responder, so every test built on it crosses a real handshake and real
// encryption, and then speaks the tunnel's framing from the server's side.
//
// The object is both ends at once. As an IMuseSocket it is what the gateway under
// test holds; the members under "the VM's end" are what a test calls to play the
// server. Extracted from MuseGatewayTests' private pair (CB-521 QA) so that
// MuseLink, MuseChatSession and every later slice share one fake rather than each
// growing a slightly different one.
internal sealed class FakeMuseSocket : IMuseSocket
{
    // Longer than any step of a healthy test and short enough that a hung one
    // fails here instead of at the runner's own timeout.
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // Frames above this go out as several transport chunks, as the real server's do.
    private const int ChunkThreshold = 60_000;

    private readonly Channel<byte[]> _toGateway = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _fromGateway = Channel.CreateUnbounded<byte[]>();
    private MuseNoiseCipher? _send, _receive;
    private long _chunkIds = 100;

    // Set to make the next and every later SendAsync throw, as a socket that died would.
    public Exception? FailSends;

    // How many times the gateway disposed the socket.
    public int Disposals;

    // ---- IMuseSocket: the gateway's end ----

    public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (FailSends is { } e) throw e;
        _fromGateway.Writer.TryWrite(message.ToArray());
        return Task.CompletedTask;
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            return await _toGateway.Reader.ReadAsync(ct);
        }
        catch (ChannelClosedException e)
        {
            throw new MuseSocketClosedException("closed", e);
        }
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;
        _fromGateway.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    // ---- the VM's end ----

    // Runs the responder side of the XX handshake. `payload` is message 2's payload
    // (today a 36-byte protobuf; any length is accepted, empty included). `tamper`
    // flips the last byte of message 2 and stops, so the initiator must refuse it.
    public async Task HandshakeAsync(byte[]? payload = null, bool tamper = false)
    {
        var noise = new MuseNoiseHandshake(false, RandomNumberGenerator.GetBytes(32));
        noise.ReadMessage(await _fromGateway.Reader.ReadAsync());
        var second = noise.WriteMessage(payload ?? new byte[36]);
        if (tamper) second[^1] ^= 1;
        _toGateway.Writer.TryWrite(second);
        if (tamper) return;
        noise.ReadMessage(await _fromGateway.Reader.ReadAsync());
        (_send, _receive) = noise.Split();
    }

    // The next request the gateway wrote, decrypted and decoded.
    public async Task<(MuseServiceFrame Frame, MuseService Service)> ReadRequestAsync()
    {
        using var cts = new CancellationTokenSource(Wait);
        var transport = MuseTransportFrame.Decode(_receive!.Decrypt(await _fromGateway.Reader.ReadAsync(cts.Token)));
        var (service, frame) = MuseEnvelope.DecodeRequest(transport.Payload);
        return (MuseServiceFrame.Decode(frame), service);
    }

    // Writes one response frame, split across `parts` transport chunks (at least
    // enough that none exceeds one noise message).
    public void Send(MuseServiceFrame frame, int parts = 1)
    {
        var payload = MuseEnvelope.EncodeResponse(frame.Encode());
        parts = Math.Max(parts, payload.Length / ChunkThreshold + 1);
        foreach (var chunk in Chunks(payload, parts)) SendTransport(chunk);
    }

    // Splits a payload into `parts` chunks under one fresh chunk id, so a test can
    // interleave the chunks of two replies by sending them itself.
    public List<MuseTransportFrame> Chunks(byte[] payload, int parts)
    {
        var id = ++_chunkIds;
        var size = (payload.Length + parts - 1) / parts;
        return Enumerable.Range(0, parts)
            .Select(i => new MuseTransportFrame(id, (uint)i, (uint)parts,
                payload.AsSpan(Math.Min(i * size, payload.Length), Math.Min(size, Math.Max(0, payload.Length - i * size))).ToArray()))
            .ToList();
    }

    public void SendTransport(MuseTransportFrame t) => _toGateway.Writer.TryWrite(_send!.Encrypt(t.Encode()));

    // A message that is not a valid ciphertext at all, for the tamper cases.
    public void SendRaw(byte[] message) => _toGateway.Writer.TryWrite(message);

    // The far end hangs up: the gateway's next ReceiveAsync throws MuseSocketClosedException.
    public void Close() => _toGateway.Writer.TryComplete();

    public static MuseServiceFrame Response(long id, int status, string body, bool end) =>
        new(id) { Response = new MuseAppResponse(status, [new MuseHeader("content-type", "application/json")], Encoding.UTF8.GetBytes(body), end) };

    public static MuseServiceFrame Chunk(long id, string data, bool end) =>
        new(id) { BodyChunk = new MuseBodyChunk(Encoding.UTF8.GetBytes(data), end) };

    public static MuseServiceFrame Chunk(long id, byte[] data, bool end) =>
        new(id) { BodyChunk = new MuseBodyChunk(data, end) };

    // A gateway opened over a fresh fake, handshake done: the three lines every test began with.
    public static async Task<(MuseGateway Gateway, FakeMuseSocket Far, List<string> Log)> OpenGatewayAsync(
        int maxBodyBytes = MuseGateway.DefaultMaxBodyBytes)
    {
        var far = new FakeMuseSocket();
        var log = new List<string>();
        var opening = MuseGateway.OpenAsync(far, CancellationToken.None, s => { lock (log) log.Add(s); }, maxBodyBytes: maxBodyBytes);
        await far.HandshakeAsync();
        return (await opening.WaitAsync(Wait), far, log);
    }
}
