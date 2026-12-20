namespace Orbweaver
{
    // Puts a chunked reply back together (CB-521). A reply bigger than one
    // Noise message — 65535 bytes — arrives as several transport frames
    // sharing a chunk_id, and only the joined payloads parse as a
    // ServiceResponse; frames of different ids can interleave, so parts are
    // held per id until the set is whole.
    //
    // Pure, and bounded. Everything this is handed came off the network, so a
    // frame claiming four billion chunks, or a stream of first chunks that
    // never complete, must cost a refused frame rather than the process's
    // memory. The limits are far above anything measured (the largest reply
    // muse-cli records is about 123 KB, two chunks) and exist to be a ceiling,
    // not a tuning knob.
    internal sealed class MuseChunkAssembler
    {
        internal const int DefaultMaxBytes = 64 * 1024 * 1024;
        internal const int DefaultMaxPending = 64;
        internal const uint MaxChunks = 4096;

        private sealed class Pending
        {
            public required byte[]?[] Parts;
            public int Have;
            public long Bytes;
        }

        private readonly Dictionary<long, Pending> _pending = new();
        private readonly int _maxBytes;
        private readonly int _maxPending;
        private long _held;

        public MuseChunkAssembler(int maxBytes = DefaultMaxBytes, int maxPending = DefaultMaxPending)
        {
            _maxBytes = maxBytes;
            _maxPending = maxPending;
        }

        // How many replies are part-way through arriving.
        public int PendingCount => _pending.Count;

        // The whole payload once its last chunk has arrived, otherwise null.
        // Throws InvalidDataException for a frame that cannot belong to a
        // well-formed reply; the connection is not worth keeping after one.
        public byte[]? Offer(MuseTransportFrame frame)
        {
            // An absent total_chunks decodes as 0 and means "one", which is
            // how the reference client reads it too.
            var total = frame.TotalChunks == 0 ? 1 : frame.TotalChunks;
            if (total == 1) return frame.Payload;

            if (frame.ChunkIndex >= total)
                throw new InvalidDataException(
                    $"chunk index {frame.ChunkIndex} is outside a reply of {total} chunks");

            // Refused before anything is allocated for it.
            if (total > MaxChunks)
                throw new InvalidDataException($"a reply of {total} chunks exceeds the {MaxChunks}-chunk limit");

            if (!_pending.TryGetValue(frame.ChunkId, out var pending))
            {
                if (_pending.Count >= _maxPending)
                    throw new InvalidDataException($"more than {_maxPending} chunked replies are incomplete at once");

                pending = new Pending { Parts = new byte[]?[total] };
                _pending[frame.ChunkId] = pending;
            }
            else if (pending.Parts.Length != total)
            {
                throw new InvalidDataException(
                    $"chunk claims {total} chunks for a reply that started as {pending.Parts.Length}");
            }

            // A repeated index replaces the earlier part, as the reference
            // client's dict does, without counting twice.
            if (pending.Parts[frame.ChunkIndex] is { } earlier)
            {
                pending.Bytes -= earlier.Length;
                _held -= earlier.Length;
            }
            else
            {
                pending.Have++;
            }

            pending.Parts[frame.ChunkIndex] = frame.Payload;
            pending.Bytes += frame.Payload.Length;
            _held += frame.Payload.Length;

            if (_held > _maxBytes)
                throw new InvalidDataException($"chunked replies exceed the {_maxBytes}-byte limit");

            if (pending.Have < total) return null;

            _pending.Remove(frame.ChunkId);
            _held -= pending.Bytes;

            var whole = new byte[pending.Bytes];
            var at = 0;

            foreach (var part in pending.Parts)
            {
                part!.CopyTo(whole, at);
                at += part.Length;
            }

            return whole;
        }
    }
}
