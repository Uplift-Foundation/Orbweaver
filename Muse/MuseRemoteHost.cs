using System;
using System.Linq;

namespace Orbweaver
{
    // CB-521 round 2: what the relay (a phone) and the peer link (a remote Buddy) serve a Muse chat from.
    // One headless thread per chat, shared by every holder and counted; see MuseRemoteThread. This file is the
    // interface only, pushed first so the peer side can build against it with a fake.
    internal interface IMuseRemoteHost
    {
        // This desk can serve a Muse chat right now: Muse is enabled and signed in, and a gateway is open.
        bool Available { get; }

        // The desk's one send gate, asked now: ReplyEnabled for Muse (Settings "Replying from Orbweaver").
        // `muse_send` on the relay and `muse.send` on the peer link are this value, not a second read.
        bool SendEnabled { get; }

        // The thread for a chat or task key (muse:main, muse:<id>, muse:task:<id>), held until the caller calls
        // Release() on it. Null when unavailable or when the key is not a Muse row.
        MuseRemoteThread? Acquire(string key);

        // The one served form of a chat picture, by the hash a row's img named: MusePictureOffer's JPEG (longest
        // side at most 1280 px, at most 600,000 bytes), hashed once, so a phone and a near Buddy are sent the same
        // bytes from one store. Null for a hash never offered on a row or since forgotten. A default so a host
        // that predates it offers nothing.
        byte[]? Picture(string hash) => null;
    }
}

namespace Orbweaver
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    // The live host: one MuseRemoteThread per chat, created on the first Acquire and dropped at the last Release.
    internal sealed class MuseRemoteThreads : IMuseRemoteHost
    {
        private readonly Func<bool> _available;
        private readonly Func<bool> _sendEnabled;
        private readonly Func<string, MuseRemoteThread.Seams> _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, MuseRemoteThread> _threads = new(StringComparer.Ordinal);

        private readonly Func<string, MusePictureOffer.Offered?> _picture;

        internal MuseRemoteThreads(Func<bool> available, Func<bool> sendEnabled, Func<string, MuseRemoteThread.Seams> seams,
            Func<string, MusePictureOffer.Offered?>? picture = null)
        {
            _available = available;
            _sendEnabled = sendEnabled;
            _seams = seams;
            _picture = picture ?? (_ => null);
        }

        public byte[]? Picture(string hash) => _picture(hash)?.Bytes;

        // The desk's own: the live gateway, snapshot and settings. Excluded from coverage: one line into each of
        // the statics the constructor's seams stand for.
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        internal static MuseRemoteThreads Live { get; } = new(
            () => OrbweaverSettings.MuseEnabled && SessionManager.MuseGatewayProvider() is not null
                  && MuseSessions.Snapshot().Link is not (MuseLinkState.Off or MuseLinkState.SignInExpired),
            () => OrbweaverSettings.MuseReplyEnabled,
            key => new MuseRemoteThread.Seams(
                () => SessionManager.MuseGatewayProvider(),
                () => OrbweaverSettings.MuseReplyEnabled,
                MuseChatSession.EnsureNodeId,
                () => SignalOf(key),
                on => { Action h = on; MuseSessions.Changed += h; return new Unsubscribe(() => MuseSessions.Changed -= h); },
                () => DateTime.UtcNow,
                (t, ct) => Task.Delay(t, ct),
                LivePictureAsync,
                MuseChatSession.SendConfirmWithin,
                MusePictureOffer.Shared.Pin, MusePictureOffer.Shared.Unpin),
            MusePictureOffer.Shared.ByHash);

        // The hash of the picture a message carries, once it has been fetched into the media cache and re-encoded
        // for the wire (MusePictureOffer). Null when there is no gateway, the fetch failed or it cannot be offered.
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        private static async Task<string?> LivePictureAsync(MuseMessage m, CancellationToken ct)
        {
            if (SessionManager.MuseGatewayProvider() is not { } gw || m.Resources.FirstOrDefault(MuseHistory.IsImage) is not { } r) return null;
            if (await MuseMedia.DownloadAsync(gw, r, SessionManager.MuseMediaDir, ct).ConfigureAwait(false) is not { } file) return null;
            byte[] bytes;
            try { bytes = await System.IO.File.ReadAllBytesAsync(file, ct).ConfigureAwait(false); }
            catch (System.IO.IOException) { return null; }
            return MusePictureOffer.Shared.Add(bytes)?.Hash;
        }

        private sealed class Unsubscribe(Action end) : IDisposable { public void Dispose() => end(); }

        // This chat's entry in the published snapshot, as text that changes when the entry does. The poll's
        // Changed event does not name a chat, so a thread asks this.
        internal static string? SignalOf(string key)
        {
            var snap = MuseSessions.Snapshot();
            if (key.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal))
            {
                var id = key[MuseScan.TaskKeyPrefix.Length..];
                var t = snap.Tasks.FirstOrDefault(x => x.Id == id);
                return t is null ? null : $"{t.LastRunStatus}|{t.LastRunUtc?.Ticks}|{t.LastRunSummary}";
            }
            var muse = key == MuseScan.MainKey ? null : key.StartsWith(MuseScan.KeyPrefix, StringComparison.Ordinal) ? key[MuseScan.KeyPrefix.Length..] : key;
            var c = snap.Chats.FirstOrDefault(x => muse is null ? x.IsPrimary : x.SessionId == muse);
            return c is null ? null : $"{c.State}|{c.Snippet}|{c.Unread}|{c.LastActivityUtc.Ticks}";
        }

        public bool Available => _available();
        public bool SendEnabled => _sendEnabled();

        internal int Count { get { lock (_gate) return _threads.Count; } }

        public MuseRemoteThread? Acquire(string key)
        {
            if (!_available() || !(key == MuseScan.MainKey || key.StartsWith(MuseScan.KeyPrefix, StringComparison.Ordinal)
                                   || key.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal))) return null;
            MuseRemoteThread thread;
            lock (_gate)
            {
                if (!_threads.TryGetValue(key, out var existing))
                    _threads[key] = existing = new MuseRemoteThread(key, _seams(key), Forget);
                thread = existing;
                // Held under the table's lock, so a Release that empties the thread cannot drop it between this
                // lookup and the hold.
                thread.Hold();
            }
            return thread;
        }

        private void Forget(MuseRemoteThread thread)
        {
            lock (_gate)
                if (_threads.TryGetValue(thread.Key, out var held) && ReferenceEquals(held, thread) && thread.Holders == 0)
                    _threads.Remove(thread.Key);
        }
    }
}
