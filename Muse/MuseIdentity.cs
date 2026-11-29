using System;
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
    internal sealed record MuseIdentity(string Name, string? ThemeColor, string? ImageFile, string? DarkImageFile);

    // What GET /identity said, before any file is fetched. Every field is optional
    // because the shape was measured once, on one account, and a field that is
    // missing or of another type must leave a plain orb rather than an error.
    internal sealed record MuseIdentityInfo(
        string Name, string? ThemeColor, string? ImagePath, string? DarkImagePath, string Revision, double? UpdatedMs);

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
            }

            double? updated = result.TryGetProperty("updated_ms", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : null;
            return new MuseIdentityInfo(name.Trim(), color, image, dark, revision, updated);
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
                _ => ".bin",
            };
            return hash + ext;
        }

        // The cached file for a path, fetching it when it is not held. Null for any
        // failure: a refused path, an error reply, an over-cap or empty body, a full
        // disk. A cancel is the one thing that propagates.
        internal async Task<string?> FetchAsync(IMuseGateway gw, string path, string revision, double? updatedMs, CancellationToken ct)
        {
            try
            {
                var file = Path.Combine(_dir, FileNameFor(path, revision, updatedMs));
                if (File.Exists(file)) return file;
                var reply = await gw.RequestAsync(MuseRoutes.MediaRaw(path) with { MaxBodyBytes = CapBytes }, ct).ConfigureAwait(false);
                if (!reply.Ok || reply.Body.Length == 0 || reply.Body.LongLength > CapBytes) return null;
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

    // Which of the two pictures to draw, and the decoded avatar for it.
    internal static class MuseAvatars
    {
        // Whether the app is in dark mode, a seam for the tests and screenshots.
        internal static Func<bool> IsDark { get; set; } =
            () => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

        internal static string Key(string file) => "muse:" + file;

        internal static string? Pick(string? light, string? dark, bool isDark) =>
            isDark && !string.IsNullOrEmpty(dark) ? dark : string.IsNullOrEmpty(light) ? null : light;

        // A failed decode is forgotten, not kept, for the reason PaperclipAvatars gives:
        // OpenClawAvatars remembers a null for its key for good. The dark picture
        // falling back to the light one is the one deliberate extra.
        internal static OpenClawAvatars.Avatar? For(string? light, string? dark)
        {
            var picked = Pick(light, dark, IsDark());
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
