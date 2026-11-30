using System.Text;

namespace Orbweaver
{
    // The protobuf envelopes Muse's gateway wraps every request and reply in
    // (CB-521): noise_transport.proto and noise_envelope.proto, rebuilt from
    // the two FileDescriptorProto blobs muse-cli (MIT, nikships/muse-cli)
    // extracted from the web app's own bundle. The schema is reproduced in
    // docs/muse-findings.md.
    //
    // Hand-written rather than generated. The whole schema is nine small
    // messages, and the alternative was Google.Protobuf plus Grpc.Tools — a
    // runtime package and a native protoc in the build on both runners — to
    // produce about this many lines. MuseProtoTests pins every encoder
    // against bytes the reference protobuf library produced from those same
    // descriptors, so "matches the wire" is a measurement and not a reading
    // of the spec.
    //
    // Pure, and tolerant on the way in: unknown fields are skipped, since the
    // schema is the server's and can grow, while a truncated or malformed
    // message throws InvalidDataException rather than yielding half a frame.
    internal enum MuseService
    {
        Daemon = 0,
        Sentinel = 1,
        Vault = 2,
        Authd = 3,
        SshAccess = 4,
        Yolk = 5,
    }

    // ingress_rev_proxy.NoiseTransportFrame: what one Noise transport message
    // decrypts to. A reply too big for one message arrives as several of
    // these sharing a ChunkId.
    internal sealed record MuseTransportFrame(long ChunkId, uint ChunkIndex, uint TotalChunks, byte[] Payload)
    {
        // All four fields are `optional` in the schema, so presence is
        // explicit and a zero is still written — which is what the reference
        // client sends for chunk_index.
        public byte[] Encode()
        {
            var w = new MuseProtoWriter();
            w.Tag(1, 0); w.Varint(unchecked((ulong)ChunkId));
            w.Tag(2, 0); w.Varint(ChunkIndex);
            w.Tag(3, 0); w.Varint(TotalChunks);
            w.Tag(4, 2); w.Bytes(Payload);
            return w.ToArray();
        }

        public static MuseTransportFrame Decode(ReadOnlySpan<byte> data)
        {
            long id = 0;
            uint index = 0, total = 0;
            var payload = Array.Empty<byte>();

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 0): id = unchecked((long)r.Varint()); break;
                    case (2, 0): index = checked((uint)r.Varint()); break;
                    case (3, 0): total = checked((uint)r.Varint()); break;
                    case (4, 2): payload = r.Bytes().ToArray(); break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseTransportFrame(id, index, total, payload);
        }
    }

    internal sealed record MuseHeader(string Key, string Value);

    internal sealed record MuseAppRequest(
        string Verb, string Path, IReadOnlyList<MuseHeader> Headers, byte[] Body, bool EndBody);

    internal sealed record MuseAppResponse(
        int Status, IReadOnlyList<MuseHeader> Headers, byte[] Body, bool EndBody);

    internal sealed record MuseBodyChunk(byte[] Data, bool EndBody);

    internal sealed record MuseReset(int Code, string Reason);

    // hatch.noise.ServiceFrame: one stream's worth of traffic. Exactly one of
    // the four kinds is set on a well-formed frame; all null means the server
    // sent a kind this client does not know, which callers treat as "not for
    // me" rather than as an error.
    internal sealed record MuseServiceFrame(long StreamId)
    {
        public MuseAppRequest? Request { get; init; }
        public MuseAppResponse? Response { get; init; }
        public MuseBodyChunk? BodyChunk { get; init; }
        public MuseReset? Reset { get; init; }

        public byte[] Encode()
        {
            var w = new MuseProtoWriter();
            if (StreamId != 0) { w.Tag(1, 0); w.Varint(unchecked((ulong)StreamId)); }

            if (Request is { } q)
            {
                var m = new MuseProtoWriter();
                m.String(1, q.Verb);
                m.String(2, q.Path);
                Headers(m, 3, q.Headers);
                m.NonEmptyBytes(4, q.Body);
                m.Bool(5, q.EndBody);
                w.Message(2, m);
            }
            else if (Response is { } p)
            {
                var m = new MuseProtoWriter();
                if (p.Status != 0) { m.Tag(1, 0); m.Varint(unchecked((ulong)(long)p.Status)); }
                Headers(m, 2, p.Headers);
                m.NonEmptyBytes(3, p.Body);
                m.Bool(4, p.EndBody);
                w.Message(3, m);
            }
            else if (BodyChunk is { } c)
            {
                var m = new MuseProtoWriter();
                m.NonEmptyBytes(1, c.Data);
                m.Bool(2, c.EndBody);
                w.Message(4, m);
            }
            else if (Reset is { } x)
            {
                var m = new MuseProtoWriter();
                if (x.Code != 0) { m.Tag(1, 0); m.Varint(unchecked((ulong)(long)x.Code)); }
                m.String(2, x.Reason);
                w.Message(5, m);
            }

            return w.ToArray();
        }

        public static MuseServiceFrame Decode(ReadOnlySpan<byte> data)
        {
            long stream = 0;
            MuseAppRequest? request = null;
            MuseAppResponse? response = null;
            MuseBodyChunk? chunk = null;
            MuseReset? reset = null;

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 0): stream = unchecked((long)r.Varint()); break;
                    case (2, 2): request = DecodeRequest(r.Bytes()); break;
                    case (3, 2): response = DecodeResponse(r.Bytes()); break;
                    case (4, 2): chunk = DecodeChunk(r.Bytes()); break;
                    case (5, 2): reset = DecodeReset(r.Bytes()); break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseServiceFrame(stream)
            {
                Request = request, Response = response, BodyChunk = chunk, Reset = reset,
            };
        }

        private static void Headers(MuseProtoWriter into, int field, IReadOnlyList<MuseHeader> headers)
        {
            foreach (var header in headers)
            {
                var m = new MuseProtoWriter();
                m.String(1, header.Key);
                m.String(2, header.Value);
                into.Message(field, m);
            }
        }

        private static MuseHeader DecodeHeader(ReadOnlySpan<byte> data)
        {
            string key = "", value = "";

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 2): key = r.Text(); break;
                    case (2, 2): value = r.Text(); break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseHeader(key, value);
        }

        private static MuseAppRequest DecodeRequest(ReadOnlySpan<byte> data)
        {
            string verb = "", path = "";
            var headers = new List<MuseHeader>();
            var body = Array.Empty<byte>();
            var end = false;

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 2): verb = r.Text(); break;
                    case (2, 2): path = r.Text(); break;
                    case (3, 2): headers.Add(DecodeHeader(r.Bytes())); break;
                    case (4, 2): body = r.Bytes().ToArray(); break;
                    case (5, 0): end = r.Varint() != 0; break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseAppRequest(verb, path, headers, body, end);
        }

        private static MuseAppResponse DecodeResponse(ReadOnlySpan<byte> data)
        {
            var status = 0;
            var headers = new List<MuseHeader>();
            var body = Array.Empty<byte>();
            var end = false;

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 0): status = unchecked((int)r.Varint()); break;
                    case (2, 2): headers.Add(DecodeHeader(r.Bytes())); break;
                    case (3, 2): body = r.Bytes().ToArray(); break;
                    case (4, 0): end = r.Varint() != 0; break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseAppResponse(status, headers, body, end);
        }

        private static MuseBodyChunk DecodeChunk(ReadOnlySpan<byte> data)
        {
            var bytes = Array.Empty<byte>();
            var end = false;

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 2): bytes = r.Bytes().ToArray(); break;
                    case (2, 0): end = r.Varint() != 0; break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseBodyChunk(bytes, end);
        }

        private static MuseReset DecodeReset(ReadOnlySpan<byte> data)
        {
            var code = 0;
            var reason = "";

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 0): code = unchecked((int)r.Varint()); break;
                    case (2, 2): reason = r.Text(); break;
                    default: r.Skip(wire); break;
                }
            }

            return new MuseReset(code, reason);
        }
    }

    // The two outermost wrappers. Asymmetric on purpose, because the schema
    // is: a request names its service, a response does not.
    internal static class MuseEnvelope
    {
        // hatch.noise.ServiceRequest{service, payload = ServiceFrame}.
        public static byte[] EncodeRequest(MuseService service, byte[] frame)
        {
            var w = new MuseProtoWriter();
            if (service != MuseService.Daemon) { w.Tag(1, 0); w.Varint((ulong)service); }
            w.NonEmptyBytes(2, frame);
            return w.ToArray();
        }

        public static (MuseService Service, byte[] Frame) DecodeRequest(ReadOnlySpan<byte> data)
        {
            var service = MuseService.Daemon;
            var frame = Array.Empty<byte>();

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (1, 0): service = (MuseService)(int)r.Varint(); break;
                    case (2, 2): frame = r.Bytes().ToArray(); break;
                    default: r.Skip(wire); break;
                }
            }

            return (service, frame);
        }

        // hatch.noise.ServiceResponse{payload = ServiceFrame}.
        public static byte[] EncodeResponse(byte[] frame)
        {
            var w = new MuseProtoWriter();
            w.NonEmptyBytes(1, frame);
            return w.ToArray();
        }

        public static byte[] DecodeResponse(ReadOnlySpan<byte> data)
        {
            var frame = Array.Empty<byte>();

            var r = new MuseProtoReader(data);
            while (r.Next(out var field, out var wire))
            {
                if (field == 1 && wire == 2) frame = r.Bytes().ToArray();
                else r.Skip(wire);
            }

            return frame;
        }
    }

    // Proto3 encoding, defaults omitted the way the reference library omits
    // them: an empty string, empty bytes, false and zero are not written.
    internal sealed class MuseProtoWriter
    {
        private readonly MemoryStream _out = new();

        public byte[] ToArray() => _out.ToArray();

        public void Tag(int field, int wire) => Varint((ulong)((field << 3) | wire));

        public void Varint(ulong value)
        {
            while (value >= 0x80)
            {
                _out.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }

            _out.WriteByte((byte)value);
        }

        public void Bytes(ReadOnlySpan<byte> value)
        {
            Varint((ulong)value.Length);
            _out.Write(value);
        }

        public void NonEmptyBytes(int field, ReadOnlySpan<byte> value)
        {
            if (value.IsEmpty) return;
            Tag(field, 2);
            Bytes(value);
        }

        public void String(int field, string value)
        {
            if (value.Length == 0) return;
            Tag(field, 2);
            Bytes(Encoding.UTF8.GetBytes(value));
        }

        public void Bool(int field, bool value)
        {
            if (!value) return;
            Tag(field, 0);
            Varint(1);
        }

        // A nested message is always written, even when empty: for a oneof
        // member, presence is the information.
        public void Message(int field, MuseProtoWriter message)
        {
            Tag(field, 2);
            Bytes(message.ToArray());
        }
    }

    internal ref struct MuseProtoReader
    {
        private ReadOnlySpan<byte> _rest;

        public MuseProtoReader(ReadOnlySpan<byte> data) => _rest = data;

        public bool Next(out int field, out int wire)
        {
            if (_rest.IsEmpty)
            {
                field = wire = 0;
                return false;
            }

            var key = Varint();
            field = checked((int)(key >> 3));
            wire = (int)(key & 7);
            return true;
        }

        public ulong Varint()
        {
            ulong value = 0;

            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_rest.IsEmpty) throw new InvalidDataException("protobuf varint is truncated");

                var b = _rest[0];
                _rest = _rest[1..];
                value |= (ulong)(b & 0x7f) << shift;

                if ((b & 0x80) == 0) return value;
            }

            throw new InvalidDataException("protobuf varint is longer than ten bytes");
        }

        public ReadOnlySpan<byte> Bytes()
        {
            var length = Varint();
            if (length > (ulong)_rest.Length) throw new InvalidDataException("protobuf field runs past its message");

            var value = _rest[..(int)length];
            _rest = _rest[(int)length..];
            return value;
        }

        public string Text() => Encoding.UTF8.GetString(Bytes());

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: Fixed(8); break;
                case 2: Bytes(); break;
                case 5: Fixed(4); break;
                default: throw new InvalidDataException($"protobuf wire type {wire} is not supported");
            }
        }

        private void Fixed(int count)
        {
            if (_rest.Length < count) throw new InvalidDataException("protobuf fixed field is truncated");
            _rest = _rest[count..];
        }
    }
}
