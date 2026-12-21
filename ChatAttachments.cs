using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Orbweaver
{
    // Where a picture pasted into the chat panel is written before its path
    // is typed into a terminal — the outgoing counterpart of OpenClawMedia,
    // which writes a picture *out of* a conversation so something can open
    // it. This writes one *into* one, as a plain file on disk, because that
    // is the one thing every local CLI already knows how to read out of a
    // dropped path.
    internal static class ChatAttachments
    {
        // Alongside OpenClawMedia's own directory but not inside it: that one
        // is swept as pictures the *gateway* sent, and mixing a picture on
        // its way out with the ones already opened would let one sweep
        // delete a file a CLI hasn't read yet.
        private static string Directory_ =>
            Path.Combine(Path.GetTempPath(), $"{Brand.StatusFolderName}_pasted_images");

        // Saves a pasted bitmap and returns its path. PNG regardless of
        // whatever the pasteboard's own format was — Bitmap.Save always
        // writes PNG, and a second lossless encode costs nothing a paste
        // needs to be fast against.
        public static string Save(Bitmap bitmap)
        {
            System.IO.Directory.CreateDirectory(Directory_);
            Sweep(Directory_);

            var path = Path.Combine(Directory_, $"paste-{Guid.NewGuid():N}.png");
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            return path;
        }

        // CB-583: a picture that arrived over the peer link, decoded and written again as a new PNG,
        // the way Save(Bitmap) writes a local paste, so trailing bytes, metadata (EXIF and the like)
        // and anything else riding on the original never reach the file a CLI opens. Null when the
        // bytes don't decode: PictureSendHandler reports that picture as unsaved and sends the rest.
        // Always a new file under a name made here: the sent name is never used, so nothing a peer
        // says can choose where bytes land or overwrite one. The file is .png whatever kind arrived
        // (the kind PeerPictures.KindOf read off the bytes only says which decoder to expect).
        public static string? SaveBytes(byte[] bytes, string kind) => SaveBytes(Directory_, bytes, kind);

        internal static string? SaveBytes(string directory, byte[] bytes, string kind)
        {
            var png = ReencodeAsPng(bytes);
            if (png is null) return null;

            System.IO.Directory.CreateDirectory(directory);
            Sweep(directory);

            var path = Path.Combine(directory, $"paste-{Guid.NewGuid():N}.png");
            File.WriteAllBytes(path, png);
            return path;
        }

        // Pure: the bytes of a fresh PNG of the same pixels, or null when they are not a picture.
        internal static byte[]? ReencodeAsPng(byte[] bytes)
        {
            try
            {
                using var bitmap = SKBitmap.Decode(bytes);
                if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return null;
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                return data?.ToArray();
            }
            catch
            {
                return null;
            }
        }

        // Anything from a previous sitting. Swept on the way in rather than
        // the way out, the same reasoning as OpenClawMedia: there is no
        // reliable "on the way out" once the app can simply be killed.
        //
        // Takes the directory rather than reading Directory_ so a test can point
        // it somewhere it owns. The alternative was a test that backdates files
        // in the one shared temp directory every *other* paste in the process
        // also writes to — which is a test that deletes another test's fixture
        // the moment the two run in either order.
        internal static void Sweep(string directory)
        {
            try
            {
                var cutoff = DateTime.UtcNow - TimeSpan.FromHours(6);

                foreach (var file in System.IO.Directory.EnumerateFiles(directory))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
            }
            catch
            {
                // A file we can't delete is one still being read.
            }
        }
    }
}
