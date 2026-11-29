using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-521: a picture the agent made, fetched once into the media cache. Moved out of MuseChatSession so the
    // desktop panel and the relay's chat_image offer read one cache the same way.
    internal static class MuseMedia
    {
        internal const long MediaCapBytes = 20L * 1024 * 1024;

        // The cached file for a resource, fetching it first when it is not there. Null on any failure.
        internal static async Task<string?> DownloadAsync(IMuseGateway gw, MuseResource r, string mediaDir, CancellationToken ct)
        {
            try
            {
                var file = Path.Combine(mediaDir, FileNameFor(r));
                if (File.Exists(file)) return file;
                // The cap goes on the request, so the gateway refuses an over-size reply while reading
                // it instead of buffering it whole; the length check below is a second guard.
                var reply = await gw.RequestAsync(MuseRoutes.MediaRaw(r.Uri) with { MaxBodyBytes = MediaCapBytes }, ct);
                if (!reply.Ok || reply.Body.LongLength > MediaCapBytes || reply.Body.Length == 0) return null;
                Directory.CreateDirectory(mediaDir);
                // Written under a temp name and moved into place, so a panel that finds the
                // file never reads half of one, and two panels fetching it cannot interleave.
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, reply.Body, ct);
                    File.Move(temp, file, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return file;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }   // a bad reference, a reset, a full disk: no picture
        }

        internal static string FileNameFor(MuseResource r)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(r.Uri)))[..32].ToLowerInvariant();
            var ext = r.Mime.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".bin",
            };
            return hash + ext;
        }
    }
}
