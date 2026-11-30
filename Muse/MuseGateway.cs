using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Orbweaver
{
    // One encrypted connection to the user's Muse VM, carrying any number of
    // concurrent requests and subscriptions (CB-521).
    //
    // The shape is fixed by two facts about the wire. The Noise cipher in each
    // direction is a counter, so only one party may encrypt and only one may
    // decrypt, each in order. And replies interleave: a unary reply arrives as
    // a response plus body chunks, a subscription's records keep coming
    // indefinitely, and a reply larger than one Noise message is split into
    // transport chunks that may interleave with another reply's. So:
    //
    //   * exactly one receive pump decrypts, reassembles and routes every
    //     frame by stream id to that stream's channel — nothing else ever
    //     reads the socket, which is muse-cli's "one frame consumer" rule
    //     made structural rather than a convention;
    //   * every send holds one lock across encrypt and socket write together,
    //     so ciphertexts reach the wire in nonce order;
    //   * stream ids are allocated under that same lock.
    //
    // Whether the server is happy to carry a subscription and unary requests
    // on one connection at once is a live measurement (docs/muse-findings.md);
    // this class makes no assumption either way, and a caller that needs two
    // connections simply opens two.
    internal sealed class MuseGateway : IMuseGateway
    {
        internal const int DefaultMaxBodyBytes = 64 * 1024 * 1024;
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

        private readonly IMuseSocket _socket;
        private readonly MuseNoiseCipher _send;
        private readonly MuseNoiseCipher _receive;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly ConcurrentDictionary<long, Channel<MuseServiceFrame>> _streams = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Action<string> _log;
        private readonly Task _pump;

        private long _lastStreamId;
        private int _finished;
        private Exception? _closeReason;
        private int _droppedFrames;
        private int _unparseableRecords;
        private int _disposed;

        // A handler attached after the connection has already finished is
        // called at once, with the reason: OpenAsync returns a gateway whose
        // pump is already running, so a close can land before the caller has
        // had a chance to subscribe, and an event that only fires "later"
        // would lose it.
        private readonly object _closedLock = new();
        private Action<Exception?>? _closedHandlers;
        private bool _closedDone;

        public event Action<Exception?>? Closed
        {
            add
            {
                bool already;
                lock (_closedLock)
                {
                    already = _closedDone;
                    if (!already) _closedHandlers += value;
                }
                if (already) Invoke(value!, Volatile.Read(ref _closeReason));
            }
            remove
            {
                lock (_closedLock) _closedHandlers -= value;
            }
        }

        // A ceiling on one reply's body or one subscription record, so a
        // server that never ends a body costs a refused request rather than
        // the process's memory.
        internal int MaxBodyBytes { get; }

        // Frames that arrived for a stream nobody is waiting on: a reply after
        // its request timed out, or a stream id the server invented.
        internal int DroppedFrames => Volatile.Read(ref _droppedFrames);

        // Subscription lines that were not JSON. Counted, never logged with
        // their content, since a record can carry chat text.
        internal int UnparseableRecords => Volatile.Read(ref _unparseableRecords);

        internal int OpenStreams => _streams.Count;

        private MuseGateway(IMuseSocket socket, MuseNoiseCipher send, MuseNoiseCipher receive, Action<string> log, int maxBodyBytes)
        {
            MaxBodyBytes = maxBodyBytes;
            _socket = socket;
            _send = send;
            _receive = receive;
            _log = log;
            _pump = Task.Run(PumpAsync);
        }

        // Runs the Noise XX handshake as initiator over a connected socket and
        // starts the pump. Message 2's payload is discarded unread: today it
        // is a protobuf repeating the server's static key, and nothing about
        // the session depends on it, so any length is accepted. A message 2
        // that does not authenticate throws CryptographicException, which the
        // caller treats as a protocol error rather than as something to retry.
        public static async Task<MuseGateway> OpenAsync(
            IMuseSocket socket, CancellationToken ct,
            Action<string>? log = null, byte[]? staticPrivate = null, int maxBodyBytes = DefaultMaxBodyBytes,
            TimeSpan? handshakeTimeout = null)
        {
            // A server that accepts the upgrade and then says nothing would
            // otherwise hold the connect forever: the socket's own timeout covers
            // only the upgrade.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(handshakeTimeout ?? HandshakeTimeout);
            try
            {
                var noise = new MuseNoiseHandshake(true, staticPrivate ?? RandomNumberGenerator.GetBytes(MuseNoiseHandshake.KeyLength));
                await socket.SendAsync(noise.WriteMessage(), limit.Token).ConfigureAwait(false);
                noise.ReadMessage(await socket.ReceiveAsync(limit.Token).ConfigureAwait(false));
                await socket.SendAsync(noise.WriteMessage(), limit.Token).ConfigureAwait(false);
                var (send, receive) = noise.Split();
                return new MuseGateway(socket, send, receive, log ?? DiagnosticsLog.Write, maxBodyBytes);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
            {
                throw new TimeoutException("the Muse gateway did not finish the handshake in time");
            }
        }

        public async Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(request.Timeout ?? DefaultTimeout);

            long id = 0;
            try
            {
                Channel<MuseServiceFrame> channel;
                (id, channel) = await OpenStreamAsync(request, timeout.Token).ConfigureAwait(false);

                var status = 0;
                IReadOnlyList<MuseHeader> headers = Array.Empty<MuseHeader>();
                var body = new MemoryStream();
                var limit = Math.Min(MaxBodyBytes, request.MaxBodyBytes ?? long.MaxValue);
                while (true)
                {
                    var frame = await ReadAsync(channel, timeout.Token).ConfigureAwait(false);
                    if (frame is null) throw ClosedException();
                    if (frame.Reset is { } reset) throw new MuseGatewayException(reset);

                    bool end;
                    if (frame.Response is { } response)
                    {
                        status = response.Status;
                        headers = response.Headers;
                        if (request.MaxBodyBytes is { } cap && DeclaredLength(headers) is { } declared && declared > cap)
                            throw new InvalidDataException($"a Muse reply declared {declared} bytes, over the {cap}-byte limit for this request");
                        Append(body, response.Body, limit);
                        end = response.EndBody;
                    }
                    else if (frame.BodyChunk is { } chunk)
                    {
                        Append(body, chunk.Data, limit);
                        end = chunk.EndBody;
                    }
                    else
                    {
                        // A kind this client does not know: not for it.
                        continue;
                    }

                    if (end) return new MuseReply(status, headers, body.ToArray());
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Muse did not answer {request.Verb} within {(request.Timeout ?? DefaultTimeout).TotalSeconds:0.#} s");
            }
            finally
            {
                if (id != 0) _streams.TryRemove(id, out _);
            }
        }

        // Records until the server ends the body, resets the stream, or ct
        // fires — all three simply end the sequence, since the caller's answer
        // to each is the same: subscribe again if it still wants to. A
        // connection that dies underneath throws MuseSocketClosedException,
        // because that answer is different: reconnect first. A non-2xx reply
        // throws MuseGatewayException, as MuseReply.Result() would.
        //
        // Cancelling removes the stream locally. Whether the server wants to
        // be told is unknown, so nothing is sent; a late frame for it is
        // dropped and counted.
        public async IAsyncEnumerable<JsonElement> SubscribeAsync(
            MuseRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            if (ct.IsCancellationRequested) yield break;

            var (id, channel) = await OpenStreamAsync(request, ct).ConfigureAwait(false);
            try
            {
                var pending = new MemoryStream();
                var status = 200;
                while (true)
                {
                    MuseServiceFrame? frame;
                    try
                    {
                        frame = await ReadAsync(channel, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        yield break;
                    }

                    if (frame is null) throw ClosedException();
                    if (frame.Reset is not null) yield break;

                    byte[] data;
                    bool end;
                    if (frame.Response is { } response)
                    {
                        status = response.Status;
                        (data, end) = (response.Body, response.EndBody);
                    }
                    else if (frame.BodyChunk is { } chunk)
                    {
                        (data, end) = (chunk.Data, chunk.EndBody);
                    }
                    else
                    {
                        continue;
                    }

                    Append(pending, data);

                    if (status is < 200 or >= 300)
                    {
                        // An error body is one JSON document, not ndjson:
                        // gather it whole and let Result() name the failure.
                        if (end) new MuseReply(status, Array.Empty<MuseHeader>(), pending.ToArray()).Result();
                        continue;
                    }

                    foreach (var record in TakeLines(pending, end)) yield return record;
                    if (end) yield break;
                }
            }
            finally
            {
                _streams.TryRemove(id, out _);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Cancel();
            await _socket.DisposeAsync().ConfigureAwait(false);
            await _pump.ConfigureAwait(false);
            _sendLock.Dispose();
            _stop.Dispose();
        }

        // Every complete line in `buffer`, parsed; the incomplete tail stays.
        // At the end of the body a tail with no newline is a last record.
        private List<JsonElement> TakeLines(MemoryStream buffer, bool end)
        {
            var records = new List<JsonElement>();
            var bytes = buffer.GetBuffer();
            var length = (int)buffer.Length;
            var start = 0;
            while (start < length)
            {
                var eol = Array.IndexOf(bytes, (byte)'\n', start, length - start);
                if (eol < 0 && !end) break;
                var stop = eol < 0 ? length : eol;
                Parse(bytes.AsSpan(start, stop - start), records);
                start = eol < 0 ? length : eol + 1;
            }

            var rest = bytes.AsSpan(start, length - start).ToArray();
            buffer.SetLength(0);
            buffer.Write(rest);
            return records;
        }

        private void Parse(ReadOnlySpan<byte> line, List<JsonElement> into)
        {
            if (line.Trim(" \t\r"u8).IsEmpty) return;
            try
            {
                using var doc = JsonDocument.Parse(line.ToArray());
                into.Add(doc.RootElement.Clone());
            }
            catch (JsonException)
            {
                var n = Interlocked.Increment(ref _unparseableRecords);
                _log($"muse: skipped a subscription line that was not JSON ({line.Length} bytes, {n} so far)");
            }
        }

        private void Append(MemoryStream body, byte[] data) => Append(body, data, MaxBodyBytes);

        private static void Append(MemoryStream body, byte[] data, long limit)
        {
            if (body.Length + data.Length > limit)
                throw new InvalidDataException($"a Muse reply exceeded the {limit}-byte limit");
            body.Write(data);
        }

        private static long? DeclaredLength(IReadOnlyList<MuseHeader> headers) =>
            headers.FirstOrDefault(h => h.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase)) is { } h
            && long.TryParse(h.Value, out var n) && n >= 0 ? n : null;

        private async Task<(long Id, Channel<MuseServiceFrame> Channel)> OpenStreamAsync(MuseRequest request, CancellationToken ct)
        {
            var headers = new List<MuseHeader> { new("x-request-id", Guid.NewGuid().ToString()) };
            var body = request.Body ?? Array.Empty<byte>();
            if (body.Length > 0) headers.Add(new MuseHeader("content-type", "application/json"));

            if (Volatile.Read(ref _disposed) != 0) throw ClosedException();

            try
            {
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                throw ClosedException();
            }

            Exception? sendFailure = null;
            try
            {
                if (Volatile.Read(ref _finished) != 0) throw ClosedException();

                var id = ++_lastStreamId;
                var frame = new MuseServiceFrame(id) { Request = new MuseAppRequest(request.Verb, request.Path, headers, body, true) };
                var outer = MuseEnvelope.EncodeRequest(request.Service, frame.Encode());
                var transport = new MuseTransportFrame(BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)), 0, 1, outer).Encode();

                // Splitting a request into transport chunks is not built:
                // nobody has seen the server accept one, and a chat message
                // never comes near the limit.
                if (transport.Length > MuseNoiseCipher.MaxPlaintextLength)
                    throw new ArgumentException(
                        $"the request is {transport.Length} bytes once framed, over the {MuseNoiseCipher.MaxPlaintextLength}-byte limit of one Noise message",
                        nameof(request));

                var channel = Channel.CreateUnbounded<MuseServiceFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
                _streams[id] = channel;

                try
                {
                    await _socket.SendAsync(_send.Encrypt(transport), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _streams.TryRemove(id, out _);
                    sendFailure = e;
                }

                if (sendFailure is null)
                {
                    // Raced against the pump finishing between the check above and
                    // the registration: Finish may have swept the table already.
                    if (Volatile.Read(ref _finished) != 0) channel.Writer.TryComplete();
                    return (id, channel);
                }
            }
            finally
            {
                try { _sendLock.Release(); } catch (ObjectDisposedException) { /* disposed while this send held it */ }
            }

            // A failed write leaves the cipher a nonce ahead of the wire, which no
            // later send can recover from, so the connection is finished rather
            // than the one stream. Done here, after the lock is released, so a
            // Closed handler that calls back into the gateway cannot deadlock on it.
            Finish(sendFailure);
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
            throw ClosedException();
        }

        // The next frame for a stream, or null once the connection is finished.
        private static async Task<MuseServiceFrame?> ReadAsync(Channel<MuseServiceFrame> channel, CancellationToken ct)
        {
            while (await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                if (channel.Reader.TryRead(out var frame)) return frame;
            return null;
        }

        private MuseSocketClosedException ClosedException() =>
            new("the Muse connection is closed", Volatile.Read(ref _closeReason));

        private async Task PumpAsync()
        {
            Exception? reason = null;
            try
            {
                var assembler = new MuseChunkAssembler(MaxBodyBytes);
                while (true)
                {
                    var cipher = await _socket.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                    var whole = assembler.Offer(MuseTransportFrame.Decode(_receive.Decrypt(cipher)));
                    if (whole is null) continue;

                    var frame = MuseServiceFrame.Decode(MuseEnvelope.DecodeResponse(whole));
                    if (_streams.TryGetValue(frame.StreamId, out var channel)) channel.Writer.TryWrite(frame);
                    else Interlocked.Increment(ref _droppedFrames);
                }
            }
            catch (Exception e) when (_stop.IsCancellationRequested)
            {
                // Disposed, or a failed send already finished the connection.
                reason = Volatile.Read(ref _closeReason) ?? (e is OperationCanceledException ? null : e);
            }
            catch (Exception e)
            {
                // Deliberately fatal for the whole connection: a message that does not
                // decrypt desynchronises the cipher, and a service frame that does not
                // decode means the two ends no longer agree on the protocol, so
                // carrying on would only misroute later frames. The type is logged, so
                // "connection ended: InvalidDataException" says which it was.
                reason = e;
                _log($"muse: connection ended: {e.GetType().Name}");
            }

            Finish(reason);
        }

        // Completes every waiting stream and fires Closed, exactly once.
        private void Finish(Exception? reason)
        {
            if (Interlocked.CompareExchange(ref _finished, 1, 0) != 0) return;
            Volatile.Write(ref _closeReason, reason);
            foreach (var channel in _streams.Values) channel.Writer.TryComplete();
            Action<Exception?>? handlers;
            lock (_closedLock)
            {
                _closedDone = true;
                handlers = _closedHandlers;
                _closedHandlers = null;
            }
            if (handlers != null) Invoke(handlers, reason);
        }

        private void Invoke(Action<Exception?> handler, Exception? reason)
        {
            try
            {
                handler(reason);
            }
            catch (Exception e)
            {
                _log($"muse: a Closed handler threw {e.GetType().Name}");
            }
        }
    }
}
