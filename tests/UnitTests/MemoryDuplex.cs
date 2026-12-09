namespace Orbweaver.UnitTests;

// Two connected in-memory streams, a socket pair without a socket (CB-547).
//
// What PeerTls needs from a transport, and the reason for writing one rather
// than using a MemoryStream: a read blocks until the other end writes, an end
// the other side closed reads as end of stream (0), and closing an end fails a
// read blocked on it at once, the way disposing a socket does. That last one is
// how PeerTls.RunAsync cancels a handshake and how Duplex.Dispose releases a
// reader, so a transport without it cannot test either. Given a capacity, a
// write blocks while the other end has that much unread, the way a socket's
// send blocks on a full buffer, so a blocked writer can be tested too.
internal sealed class MemoryDuplex : Stream
{
    private sealed class Pipe
    {
        public readonly Queue<byte> Bytes = new();
        public int Capacity = int.MaxValue;
        public bool WriterClosed;
        public bool ReaderClosed;
    }

    private readonly Pipe _in;
    private readonly Pipe _out;

    private MemoryDuplex(Pipe @in, Pipe @out)
    {
        _in = @in;
        _out = @out;
    }

    internal static (MemoryDuplex A, MemoryDuplex B) Pair(int capacity = int.MaxValue)
    {
        var ab = new Pipe { Capacity = capacity };
        var ba = new Pipe { Capacity = capacity };
        return (new MemoryDuplex(ba, ab), new MemoryDuplex(ab, ba));
    }

    // Bytes this end has written, so a test can tell a handshake started.
    public int Written;

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_in)
        {
            while (true)
            {
                if (_in.ReaderClosed) throw new IOException("this end was closed");

                if (_in.Bytes.Count > 0)
                {
                    var n = Math.Min(count, _in.Bytes.Count);
                    for (var i = 0; i < n; i++) buffer[offset + i] = _in.Bytes.Dequeue();
                    Monitor.PulseAll(_in); // room for a writer waiting on capacity
                    return n;
                }

                if (_in.WriterClosed) return 0;
                Monitor.Wait(_in);
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_out)
        {
            if (_out.WriterClosed) throw new IOException("this end was closed");

            // Like TCP's first write after the other end closed: accepted and
            // lost. BouncyCastle sends its close_notify there on a hangup.
            if (_out.ReaderClosed) return;

            for (var i = 0; i < count; i++)
            {
                while (_out.Bytes.Count >= _out.Capacity)
                {
                    Monitor.PulseAll(_out);
                    Monitor.Wait(_out);
                    if (_out.WriterClosed) throw new IOException("this end was closed");
                    if (_out.ReaderClosed) return;
                }

                _out.Bytes.Enqueue(buffer[offset + i]);
                Interlocked.Increment(ref Written);
            }

            Monitor.PulseAll(_out);
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (_in) { _in.ReaderClosed = true; Monitor.PulseAll(_in); }
        lock (_out) { _out.WriterClosed = true; Monitor.PulseAll(_out); }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
