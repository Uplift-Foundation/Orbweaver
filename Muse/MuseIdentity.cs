using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Styling;

namespace Orbweaver
{
    // Who the user's Muse agent is, as the poll loop publishes it (CB-521 addendum):
    // a name, the colour of its chat theme and the cached files of its still avatar.
    // Video avatars are not read at all (a follow-up).
    internal sealed record MuseIdentity(string Name, string? ThemeColor, string? ImageFile, string? DarkImageFile, MuseClips? Clips = null);

    // The looping video clips Muse keeps for the agent, by the state they show, as the VM's own
    // paths: nothing is fetched until an orb or panel first asks for that state. The revision
    // and update stamp name the cached files, so a changed avatar is a new file.
    internal sealed record MuseClips(
        string Revision, double? UpdatedMs,
        IReadOnlyDictionary<string, string> Light, IReadOnlyDictionary<string, string> Dark);

    // What GET /identity said, before any file is fetched. Every field is optional
    // because the shape was measured once, on one account, and a field that is
    // missing or of another type must leave a plain orb rather than an error.
    internal sealed record MuseIdentityInfo(
        string Name, string? ThemeColor, string? ImagePath, string? DarkImagePath, string Revision, double? UpdatedMs,
        IReadOnlyDictionary<string, string>? Videos = null, IReadOnlyDictionary<string, string>? DarkVideos = null);

    internal static partial class MuseIdentityParse
    {
        [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
        private static partial Regex HexColor();

        // The `result` of /identity. The name counts only when name_set is true and it
        // is not blank. The picture paths count only when image_exists says there is
        // one. Null for anything that is not an object.
        internal static MuseIdentityInfo? Parse(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object) return null;

            var name = Str(result, "name");
            if (!Bool(result, "name_set") || string.IsNullOrWhiteSpace(name)) name = "";

            string? color = null, image = null, dark = null;
            var revision = "";
            IReadOnlyDictionary<string, string>? videos = null, darkVideos = null;
            if (result.TryGetProperty("avatar", out var avatar) && avatar.ValueKind == JsonValueKind.Object)
            {
                var c = Str(avatar, "chat_theme_color");
                color = HexColor().IsMatch(c) ? c : null;
                revision = Str(avatar, "assets_revision");
                if (Bool(avatar, "image_exists"))
                {
                    image = Str(avatar, "image_path") is { Length: > 0 } i ? i : null;
                    dark = Str(avatar, "darkmode_image_path") is { Length: > 0 } d ? d : null;
                }
                if (Bool(avatar, "video_exists"))
                {
                    videos = Variants(avatar, "video_variants");
                    darkVideos = Variants(avatar, "darkmode_video_variants");
                }
            }

            double? updated = result.TryGetProperty("updated_ms", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : null;
            return new MuseIdentityInfo(name.Trim(), color, image, dark, revision, updated, videos, darkVideos);
        }

        // The square looping clips for the states an orb has: video_variants and its dark twin
        // map a state to a path. The 9:16 dance clips and the 7x12 call videos are other
        // objects and are never read, since neither fits an orb or a header.
        internal static readonly string[] ClipStates = ["idle", "working", "waking", "waiting_for_subagents"];

        private static IReadOnlyDictionary<string, string>? Variants(JsonElement avatar, string name)
        {
            if (!avatar.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object) return null;
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var state in ClipStates)
                if (Str(map, state) is { Length: > 0 } path) found[state] = path;
            return found.Count == 0 ? null : found;
        }

        private static string Str(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static bool Bool(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    }

    // The avatar's still images, fetched once each and kept as files: the orb and the
    // chat header draw through OpenClawAvatars.ForFile, which takes a path. The file
    // name is a hash of the VM's path and the avatar's revision, never the path itself,
    // so nothing the VM names picks where this writes, and a changed picture (a new
    // revision) is a new file while an unchanged one is never fetched twice.
    internal sealed class MuseAvatarCache
    {
        // Measured on the real account: the still is a 1600 px webp of 281 KiB, the 720 px
        // idle videos 468 and 718 KiB. 1 MiB bounds a still with room; a video gets 4 MiB.
        internal const int CapBytes = 1024 * 1024;
        internal const int VideoCapBytes = 4 * 1024 * 1024;

        private readonly string _dir;

        internal MuseAvatarCache(string dir) { _dir = dir; }

        internal static string FileNameFor(string path, string revision, double? updatedMs)
        {
            var key = path + "\n" + revision + "\n" + (updatedMs?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
            var ext = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => ".png",
                ".jpg" or ".jpeg" => ".jpg",
                ".gif" => ".gif",
                ".webp" => ".webp",
                ".mp4" => ".mp4",
                _ => ".bin",
            };
            return hash + ext;
        }

        // The cached file for a path, fetching it when it is not held. Null for any
        // failure: a refused path, an error reply, an over-cap or empty body, a full
        // disk. A cancel is the one thing that propagates.
        internal Task<string?> FetchAsync(IMuseGateway gw, string path, string revision, double? updatedMs, CancellationToken ct) =>
            FetchAsync(gw, path, revision, updatedMs, CapBytes, ct);

        internal async Task<string?> FetchAsync(IMuseGateway gw, string path, string revision, double? updatedMs, int cap, CancellationToken ct)
        {
            try
            {
                var file = Path.Combine(_dir, FileNameFor(path, revision, updatedMs));
                if (File.Exists(file)) return file;
                var reply = await gw.RequestAsync(MuseRoutes.MediaRaw(path) with { MaxBodyBytes = cap }, ct).ConfigureAwait(false);
                if (!reply.Ok || reply.Body.Length == 0 || reply.Body.LongLength > cap) return null;
                Directory.CreateDirectory(_dir);
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, reply.Body, ct).ConfigureAwait(false);
                    File.Move(temp, file, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return file;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }

        // Deletes every file but the ones named: a changed revision leaves the old
        // picture behind otherwise, and this folder holds nothing else.
        internal void Prune(params string?[] keep)
        {
            try
            {
                if (!Directory.Exists(_dir)) return;
                var held = keep.Where(k => k != null).Select(k => Path.GetFullPath(k!)).ToHashSet(StringComparer.Ordinal);
                foreach (var f in Directory.GetFiles(_dir))
                    if (!held.Contains(Path.GetFullPath(f))) File.Delete(f);
            }
            catch (Exception) { /* a locked file is pruned next time */ }
        }
    }

    // The video clips, fetched and decoded on first use and kept (CB-521 addendum). Asking is
    // always cheap and never blocks: a clip that is not ready answers null and starts loading
    // on a worker, and when it finishes the scan is nudged so the orb and header pick it up.
    // One clip loads at a time, so the cache folder is never pruned under a write.
    internal sealed class MuseClipCache
    {
        internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

        private sealed class Entry { public OpenClawAvatars.Avatar? Avatar; public bool Loading; public DateTime? FailedAt; public string File = ""; }

        private readonly MuseAvatarCache _files;
        private readonly Func<IMuseGateway?> _gateway;
        private readonly Func<IVideoFrameDecoder?> _decoder;
        private readonly Action<Action> _run;
        private readonly Action _notify;
        private readonly Func<DateTime> _now;
        private readonly object _gate = new();
        private readonly object _load = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private string _revision = "";

        internal MuseClipCache(string dir, Func<IMuseGateway?> gateway, Func<IVideoFrameDecoder?> decoder,
            Action<Action> run, Action notify, Func<DateTime>? now = null)
        {
            _files = new MuseAvatarCache(dir);
            (_gateway, _decoder, _run, _notify) = (gateway, decoder, run, notify);
            _now = now ?? (() => DateTime.UtcNow);
        }

        internal static MuseClipCache Shared { get; } = new(
            Path.Combine(OrbweaverSettings.Directory, "muse-clips"),
            () => MuseSessions.CurrentGateway, () => VideoFrameDecoders.Current,
            a => Task.Run(a), MuseSessions.NotifyChanged);

        // Which VM path stands for this state in this theme: the dark clip in dark mode where
        // there is one, the light one otherwise, and idle for a state the agent has no clip for.
        internal static string? PathFor(MuseClips clips, string state, bool dark)
        {
            foreach (var s in new[] { state, "idle" })
            {
                if (dark && clips.Dark.TryGetValue(s, out var d)) return d;
                if (clips.Light.TryGetValue(s, out var l)) return l;
            }
            return null;
        }

        internal OpenClawAvatars.Avatar? Get(MuseClips clips, string state, bool dark)
        {
            var path = PathFor(clips, state, dark);
            if (path == null) return null;
            var name = MuseAvatarCache.FileNameFor(path, clips.Revision, clips.UpdatedMs);
            Entry entry;
            lock (_gate)
            {
                var stamp = clips.Revision + "|" + clips.UpdatedMs;
                if (_revision != stamp) { _revision = stamp; _entries.Clear(); }
                if (!_entries.TryGetValue(name, out entry!)) _entries[name] = entry = new Entry();
                if (entry.Avatar != null) return entry.Avatar;
                if (entry.Loading || (entry.FailedAt is { } at && _now() - at < RetryAfter)) return null;
                entry.Loading = true;
            }
            _run(() => Load(entry, path, clips));
            return null;
        }

        private void Load(Entry entry, string path, MuseClips clips)
        {
            lock (_load)
            {
                OpenClawAvatars.Avatar? avatar = null;
                string? file = null;
                try
                {
                    if (_gateway() is { } gw && _decoder() is { } decoder)
                    {
                        file = _files.FetchAsync(gw, path, clips.Revision, clips.UpdatedMs, MuseAvatarCache.VideoCapBytes, default).GetAwaiter().GetResult();
                        if (file != null && decoder.Decode(file, VideoFrameDecoders.MaxFrames, 144, VideoFrameDecoders.FramesPerSecond) is { } frames)
                            avatar = OpenClawAvatars.FromVideo(frames);
                    }
                }
                catch (Exception e) { VideoFrameDecoders.Failed(e, "load"); }
                lock (_gate)
                {
                    entry.Loading = false;
                    entry.Avatar = avatar;
                    entry.File = file ?? "";
                    if (avatar == null) entry.FailedAt = _now();
                    _files.Prune(_entries.Values.Where(e => e.File.Length > 0).Select(e => e.File).ToArray());
                }
                if (avatar != null) _notify();
            }
        }
    }

    // Which of the two pictures to draw, and the decoded avatar for it.
    internal static class MuseAvatars
    {
        // Whether the app is in dark mode, a seam for the tests and screenshots.
        internal static Func<bool> IsDark { get; set; } =
            () => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

        internal static string Key(string file) => "muse:" + file;

        // Whether the app was in dark mode the last time the UI thread looked. IsDark reads an Avalonia
        // property, which only the UI thread may touch, and the peer link builds its roster on another one
        // (CB-521): that read threw "the calling thread cannot access this object" and the roster was never
        // sent. The UI thread keeps this current (every ForState call, and every theme change) and other
        // threads read it.
        internal static volatile bool DarkSnapshot;

        private static bool _hooked;

        // The clip for a state when there is one decoded and motion is allowed, else the still,
        // else null (initials). A clip that is not ready yet is the still for now. Switching theme
        // nudges the scan so the open orbs and header redraw in the other variant.
        internal static OpenClawAvatars.Avatar? ForState(MuseIdentity? identity, string state)
        {
            Hook();
            DarkSnapshot = IsDark();
            if (identity == null) return null;
            if (identity.Clips is { } clips && !MotionPolicy.ReduceMotion
                && Clips.Get(clips, state, IsDark()) is { } clip)
                return clip;
            return For(identity.ImageFile, identity.DarkImageFile);
        }

        internal static MuseClipCache Clips { get; set; } = MuseClipCache.Shared;

        private static void Hook()
        {
            if (_hooked || Application.Current is not { } app) return;
            _hooked = true;
            DarkSnapshot = app.ActualThemeVariant == ThemeVariant.Dark;
            app.ActualThemeVariantChanged += (_, _) =>
            {
                DarkSnapshot = IsDark();
                MuseSessions.NotifyChanged();
            };
        }

        internal static string? Pick(string? light, string? dark, bool isDark) =>
            isDark && !string.IsNullOrEmpty(dark) ? dark : string.IsNullOrEmpty(light) ? null : light;

        // A failed decode is forgotten, not kept, for the reason PaperclipAvatars gives:
        // OpenClawAvatars remembers a null for its key for good. The dark picture
        // falling back to the light one is the one deliberate extra.
        internal static OpenClawAvatars.Avatar? For(string? light, string? dark) => For(light, dark, IsDark());

        internal static OpenClawAvatars.Avatar? For(string? light, string? dark, bool isDark)
        {
            var picked = Pick(light, dark, isDark);
            if (picked == null) return null;
            var avatar = Decode(picked);
            if (avatar == null && picked != light && !string.IsNullOrEmpty(light)) avatar = Decode(light);
            return avatar;
        }

        private static OpenClawAvatars.Avatar? Decode(string file)
        {
            var avatar = OpenClawAvatars.ForFile(Key(file), file);
            if (avatar == null) OpenClawAvatars.Forget(Key(file));
            return avatar;
        }
    }
}

namespace Orbweaver
{
    // The Muse agent's chat theme colour as the panel's accent (CB-521 addendum). The panel is
    // a dark window in every app theme, so one rule gives readable text: the colour is lightened
    // until its luminance clears a floor, which a pastel like the measured #DBC6F1 already does.
    internal static class MuseTint
    {
        internal const double MinLuminance = 0.45;

        internal static bool IsMuseChat(string? sessionId) =>
            sessionId != null && sessionId.StartsWith(MuseScan.KeyPrefix, System.StringComparison.Ordinal)
            && !sessionId.StartsWith(MuseScan.TaskKeyPrefix, System.StringComparison.Ordinal);

        internal static Avalonia.Media.Color? For(string? sessionId) =>
            IsMuseChat(sessionId) ? Readable(MuseSessions.Snapshot().Identity?.ThemeColor) : null;

        internal static Avalonia.Media.Color? Readable(string? hex)
        {
            if (hex == null || !Avalonia.Media.Color.TryParse(hex, out var c)) return null;
            for (var i = 0; i < 10 && Luminance(c) < MinLuminance; i++)
                c = Avalonia.Media.Color.FromRgb((byte)(c.R + (255 - c.R) / 4), (byte)(c.G + (255 - c.G) / 4), (byte)(c.B + (255 - c.B) / 4));
            return c;
        }

        internal static double Luminance(Avalonia.Media.Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
    }
}
