using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;

namespace Orbweaver
{
    // Persona pictures the mirror has offered, by path and by id (CB-216).
    //
    // Two jobs, both about the same measured cost. A roster is built for every
    // peer's ask every ten seconds, and the pictures in it were animated GIFs of
    // 11-15 MB: reading and hashing each of them on every build was most of the
    // work in answering. So a picture is kept against the file's length and
    // modification time, and read again only when either changes, which is also
    // what makes a changed picture reach the peer promptly: the next roster names
    // a new id.
    //
    // The second job is answering AVATAR, which names a picture by id: only an id
    // this machine has offered is answered, from the bytes it offered under it.
    //
    // Bounded, because pictures are large and sessions come and go all day. The
    // oldest entry goes first; forgetting one costs a single re-read the next
    // time it is offered, never a wrong answer.
    internal sealed class PeerAvatarStore
    {
        internal readonly record struct Picture(byte[] Bytes, string Id);

        private readonly record struct Kept(long Length, DateTime Written, Picture Picture);

        internal const int Capacity = 16;

        private readonly Func<string, (long Length, DateTime Written)?> _stat;
        private readonly Func<string, byte[]?> _read;
        private readonly object _gate = new();
        private readonly Dictionary<string, Kept> _byPath = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _age = new();

        // CB-553: id -> path for every picture offered, outside the capacity above (a string pair per picture), so an
        // id whose bytes were let go is still fetchable: the file is read again and served if it still hashes to
        // that id. A changed file replaces its path's old id, which could never be answered again anyway.
        private readonly Dictionary<string, string> _pathById = new(StringComparer.Ordinal);

        internal PeerAvatarStore(
            Func<string, (long Length, DateTime Written)?> stat, Func<string, byte[]?> read)
        {
            _stat = stat;
            _read = read;
        }

        // The one every server shares. Process-wide, since the pictures are this
        // machine's files whichever account's server offers them.
        internal static PeerAvatarStore Shared { get; } = new(StatFile, PersonaFiles.ReadAvatarFile);

        // The picture at a path, read only if the file changed since it was last
        // kept. Null when it cannot be read, which PersonaFiles has already
        // reported the reason for.
        internal Picture? At(string path)
        {
            var stat = _stat(path);
            if (stat is null) return null;

            lock (_gate)
            {
                if (_byPath.TryGetValue(path, out var kept)
                    && kept.Length == stat.Value.Length && kept.Written == stat.Value.Written)
                {
                    return kept.Picture;
                }
            }

            var bytes = _read(path);
            // CB-553: a file that exists but cannot be read this time keeps the picture already held for it,
            // rather than blanking an avatar the peer is showing.
            if (bytes is null) { lock (_gate) return _byPath.TryGetValue(path, out var held) ? held.Picture : null; }

            var picture = new Picture(bytes, MirrorProtocol.AvatarIdOf(bytes));

            lock (_gate)
            {
                if (_byPath.TryGetValue(path, out var old))
                {
                    _age.Remove(path);
                    if (old.Picture.Id != picture.Id) _pathById.Remove(old.Picture.Id);
                }
                _pathById[picture.Id] = path;
                _byPath[path] = new Kept(stat.Value.Length, stat.Value.Written, picture);
                _age.AddLast(path);

                while (_byPath.Count > Capacity)
                {
                    _byPath.Remove(_age.First!.Value);
                    _age.RemoveFirst();
                }
            }

            return picture;
        }

        // The bytes offered under an id, or null for an id this machine has not
        // offered or has since forgotten.
        internal byte[]? ById(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;

            string? path;
            lock (_gate)
            {
                var held = _byPath.Values
                    .Select(kept => kept.Picture)
                    .Where(picture => string.Equals(picture.Id, id, StringComparison.Ordinal))
                    .Select(picture => picture.Bytes)
                    .FirstOrDefault();
                if (held is not null || !_pathById.TryGetValue(id, out path)) return held;
            }
            // Let go by the capacity: read it again, and serve it only if it is still the picture offered under id.
            return At(path) is { } again && again.Id == id ? again.Bytes : null;
        }

        // Excluded from coverage: a FileInfo, and nothing decided.
        [ExcludeFromCodeCoverage]
        internal static (long, DateTime)? StatFile(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }
}
