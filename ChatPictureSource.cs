using System;
using System.Collections.Generic;
using System.IO;

namespace Orbweaver
{
    // CB-552: the bounded picture every surface shows for a CLI chat picture. The same encoder Muse's pictures go
    // through (CB-521): JPEG, longest side at most 1280 px, at most 600,000 bytes, the first frame of an animation.
    // A neutral name for it, not a copy, so the peer and relay hosts and the local panel all bound memory and wire
    // size the same way.
    internal static class ChatPictureRendition
    {
        internal static MusePictureOffer.Offered? Encode(byte[] source, MusePictureOffer.Encoder? encode = null) =>
            MusePictureOffer.Encode(source, encode);
    }

    // The disk, as ChatPictureSource needs it. A seam so the rules (regular file, size cap, cache key) are tested
    // without a file system, and the real one is a handful of lines.
    internal interface IChatPictureFiles
    {
        string Home { get; }
        bool IsWindows { get; }
        // A regular file's size and last write, or false for anything else (missing, a directory, unreadable).
        bool TryStat(string path, out long size, out long mtimeMs);
        byte[]? ReadAll(string path);
    }

    internal sealed class RealChatPictureFiles : IChatPictureFiles
    {
        internal static RealChatPictureFiles Instance { get; } = new();

        public string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public bool IsWindows => OperatingSystem.IsWindows();

        public bool TryStat(string path, out long size, out long mtimeMs)
        {
            size = 0; mtimeMs = 0;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) return false;
                size = info.Length;
                mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                return true;
            }
            catch (Exception) { return false; }
        }

        public byte[]? ReadAll(string path)
        {
            try { return File.ReadAllBytes(path); }
            catch (Exception) { return null; }
        }
    }

    // A PicturePath, on the machine that owns it, to the rendition (or null: nothing is drawn and the path stays a
    // link). Used by the local CLI session, the peer mirror server and the relay watcher alike.
    //
    // Cached by (path, mtime, size), so a transcript re-parsed on every append does not re-encode ten portraits, and
    // a file replaced under the same name is read again: a transcript names a path, not a snapshot. A refusal is
    // cached too, under the same key, so a `.png` that is really text is not decoded on every re-parse.
    internal sealed class ChatPictureSource
    {
        internal const int Capacity = 48;

        internal static ChatPictureSource Shared { get; } = new();

        private readonly IChatPictureFiles _files;
        private readonly int _capacity;
        private readonly MusePictureOffer.Encoder? _encode;
        private readonly object _gate = new();
        private readonly Dictionary<(string Path, long Mtime, long Size), LinkedListNode<Entry>> _byKey = new();
        private readonly LinkedList<Entry> _age = new();

        private sealed record Entry((string Path, long Mtime, long Size) Key, MusePictureOffer.Offered? Offered);

        internal ChatPictureSource(IChatPictureFiles? files = null, int capacity = Capacity, MusePictureOffer.Encoder? encode = null)
        {
            _files = files ?? RealChatPictureFiles.Instance;
            _capacity = capacity;
            _encode = encode;
        }

        internal int Count { get { lock (_gate) return _byKey.Count; } }

        // How many times a file was actually read and encoded: what the cache tests count.
        internal int Reads { get; private set; }

        // `~/` against this machine's home. A Windows drive path off Windows is not a path here at all: on a Mac
        // `C:\a\b.png` would otherwise be a relative file name looked up in the current directory.
        internal static string? Expand(string picturePath, string home, bool isWindows)
        {
            if (picturePath.StartsWith("~/", StringComparison.Ordinal))
                return Path.Combine(home, picturePath[2..]);
            // HasDrive, not IsWindowsImagePath: a path delimited in the text may hold spaces (`C:\My Pictures\a.png`).
            if (ChatPicturePaths.HasDrive(picturePath))
                return isWindows ? picturePath : null;
            if (picturePath.StartsWith('/') && !picturePath.StartsWith("//", StringComparison.Ordinal))
                return picturePath;
            return null;
        }

        internal MusePictureOffer.Offered? Resolve(string? picturePath)
        {
            if (string.IsNullOrEmpty(picturePath)) return null;
            if (Expand(picturePath, _files.Home, _files.IsWindows) is not { } full) return null;
            if (!_files.TryStat(full, out var size, out var mtime)) return null;
            if (size <= 0 || size > MusePictureOffer.MaxSourceBytes) return null;

            var key = (full, mtime, size);
            lock (_gate)
            {
                if (_byKey.TryGetValue(key, out var hit))
                {
                    _age.Remove(hit);
                    _age.AddLast(hit);
                    return hit.Value.Offered;
                }
            }

            var bytes = _files.ReadAll(full);
            var offered = bytes is null ? null : ChatPictureRendition.Encode(bytes, _encode);

            lock (_gate)
            {
                Reads++;
                if (!_byKey.ContainsKey(key))
                {
                    var node = _age.AddLast(new Entry(key, offered));
                    _byKey[key] = node;
                    while (_byKey.Count > _capacity && _age.First is { } oldest)
                    {
                        _age.RemoveFirst();
                        _byKey.Remove(oldest.Value.Key);
                    }
                }
            }
            return offered;
        }

        // Inline bytes (a Read result in the transcript) are immutable, so need no cache; they go through the same
        // encoder so a picture costs the same however it arrived.
        internal static MusePictureOffer.Offered? FromBytes(byte[]? bytes, MusePictureOffer.Encoder? encode = null) =>
            bytes is { Length: > 0 } ? ChatPictureRendition.Encode(bytes, encode) : null;
    }
}
