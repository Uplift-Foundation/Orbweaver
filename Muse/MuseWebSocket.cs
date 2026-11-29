using System.Net.WebSockets;

namespace Orbweaver
{
    // The only file that touches ClientWebSocket (CB-521).
    //
    // The upgrade URI carries the hatch token in its query, so nothing thrown or
    // logged from here may include the URI, the query, or an inner exception that
    // might quote either: connect failures are rethrown as fixed sentences with no
    // inner exception, and the log gets the exception's type name and nothing else.
    internal static class MuseWebSocket
    {
        // A message bigger than this ends the connection. A reply is chunked well
        // below it by the server, and Noise itself stops at 65535 bytes.
        internal const int MaxMessageBytes = 1024 * 1024;

        internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

        // Sent on the upgrade. Neither is required today (a bare upgrade is
        // answered); they match what the web client sends and cost nothing.
        internal const string Origin = "https://muse.ai";
        internal const string UserAgent =
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/153.0.0.0 Safari/537.36";

        internal static MuseSocketConnector Connector(Action<string>? log = null, TimeSpan? connectTimeout = null)
        {
            log ??= DiagnosticsLog.Write;
            var timeout = connectTimeout ?? ConnectTimeout;
            return (uri, ct) => ConnectAsync(uri, timeout, log, ct);
        }

        // The socket errors that mean no server was reached: no such host, no
        // route, a refused or unanswered connect. Anything else (a reset or an
        // abort mid-upgrade, a TLS failure) means something answered and then
        // refused, which is a refused upgrade.
        private static readonly IReadOnlySet<System.Net.Sockets.SocketError> NothingReached = new HashSet<System.Net.Sockets.SocketError>
        {
            System.Net.Sockets.SocketError.HostNotFound,
            System.Net.Sockets.SocketError.TryAgain,
            System.Net.Sockets.SocketError.NoData,
            System.Net.Sockets.SocketError.HostUnreachable,
            System.Net.Sockets.SocketError.HostDown,
            System.Net.Sockets.SocketError.NetworkUnreachable,
            System.Net.Sockets.SocketError.NetworkDown,
            System.Net.Sockets.SocketError.ConnectionRefused,
            System.Net.Sockets.SocketError.TimedOut,
            System.Net.Sockets.SocketError.AddressNotAvailable,
        };

        // True when one of those sits anywhere in the chain. On macOS a refused
        // connect arrives as a WebSocketException wrapping an HttpRequestException
        // wrapping the SocketException, so the first inner exception alone would
        // call a dead port a refused upgrade. Windows' refusal has no SocketException
        // in it at all (a Win32Exception from SChannel), which keeps it a refusal.
        internal static bool ReachedNothing(Exception e)
        {
            for (var x = e.InnerException; x != null; x = x.InnerException)
                if (x is System.Net.Sockets.SocketException s && NothingReached.Contains(s.SocketErrorCode)) return true;
            return false;
        }

        private static async Task<IMuseSocket> ConnectAsync(Uri uri, TimeSpan timeout, Action<string> log, CancellationToken ct)
        {
            var ws = new ClientWebSocket();
            try
            {
                // Without this .NET never fills in HttpStatusCode, and the refusal's
                // status (for the log only) would always read as absent.
                ws.Options.CollectHttpResponseDetails = true;
                ws.Options.SetRequestHeader("Origin", Origin);
                ws.Options.SetRequestHeader("User-Agent", UserAgent);

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(timeout);
                try
                {
                    await ws.ConnectAsync(uri, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("the Muse gateway did not answer the upgrade in time");
                }

                return new MuseClientSocket(ws);
            }
            catch (WebSocketException e) when (!ReachedNothing(e))
            {
                // The Windows shape, SChannel losing the refusal, and the macOS shape,
                // a status it could read: both are a refusal. The status, when the
                // platform supplies one, is for the log only.
                var code = (int)ws.HttpStatusCode;
                ws.Dispose();
                var refused = new MuseUpgradeRefusedException(code > 0 ? code : null);
                log($"muse: {refused.Message}");
                throw refused;
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException)
            {
                ws.Dispose();
                throw;
            }
            catch (Exception e)
            {
                ws.Dispose();
                log($"muse: could not open the gateway socket: {e.GetType().Name}");
                throw new HttpRequestException("could not reach the Muse gateway");
            }
        }
    }

    // One WebSocket binary message in, one out.
    internal sealed class MuseClientSocket : IMuseSocket
    {
        private readonly WebSocket _ws;
        private readonly int _maxMessage;
        private readonly byte[] _chunk = new byte[16 * 1024];

        internal MuseClientSocket(WebSocket ws, int maxMessageBytes = MuseWebSocket.MaxMessageBytes)
        {
            _ws = ws;
            _maxMessage = maxMessageBytes;
        }

        public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct) =>
            _ws.SendAsync(message, WebSocketMessageType.Binary, true, ct).AsTask();

        // Joins fragments until the end of the message. Only the gateway's one
        // pump calls this, so the shared buffer is never used concurrently.
        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            using var message = new MemoryStream();
            while (true)
            {
                ValueWebSocketReceiveResult r;
                try
                {
                    r = await _ws.ReceiveAsync(_chunk.AsMemory(), ct).ConfigureAwait(false);
                }
                catch (WebSocketException e)
                {
                    throw new MuseSocketClosedException("the Muse socket failed", e);
                }

                if (r.MessageType == WebSocketMessageType.Close)
                    throw new MuseSocketClosedException("the Muse gateway closed the connection");
                if (r.MessageType != WebSocketMessageType.Binary)
                    throw new MuseSocketClosedException("the Muse gateway sent a text message");

                if (message.Length + r.Count > _maxMessage)
                {
                    _ws.Abort();
                    throw new MuseSocketClosedException($"a Muse message exceeded the {_maxMessage}-byte limit");
                }

                message.Write(_chunk, 0, r.Count);
                if (r.EndOfMessage) return message.ToArray();
            }
        }

        public ValueTask DisposeAsync()
        {
            // Abort rather than a closing handshake: the pump may be mid-receive,
            // and a peer that has gone would make a graceful close wait.
            _ws.Abort();
            _ws.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
