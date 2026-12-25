using Avalonia.Media;

namespace Orbweaver
{
    // Builds the per-profile taskbar icon: Claude's own package artwork, tinted
    // in the profile's colour with the same pixel maths as the macOS Dock icon
    // (ClaudeDesktopBundles.WriteTinted), wrapped in a multi-size .ico.
    //
    // A cache, like the macOS bundles: everything here regenerates from the
    // package and the profile's colour, and the colour is in the file name, so
    // changing a profile's colour writes a new file rather than serving a stale
    // one.
    internal sealed class TaskbarIconStore(string root, Action<string, string, Color> tint) : ITaskbarIconStore
    {
        // The package ships these as Square44x44Logo.targetsize-<n>.png, plated
        // (the orange tile), which is what the taskbar shows today.
        internal static readonly int[] Sizes = [16, 24, 32, 48, 256];

        internal static string FileNameFor(string profileFolder, Color colour)
        {
            var safe = new string(profileFolder.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray());
            return $"{safe}-{colour.R:x2}{colour.G:x2}{colour.B:x2}.ico";
        }

        public string? Ensure(string profileFolder, Color colour, string? claudeExecutablePath)
        {
            var path = Path.Combine(root, FileNameFor(profileFolder, colour));
            if (File.Exists(path)) return path;

            var assets = TaskbarIdentityRules.AssetsDirectory(claudeExecutablePath);
            if (assets is null) return null;

            Directory.CreateDirectory(root);
            var scratch = Path.Combine(root, "scratch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);

            try
            {
                var frames = new List<byte[]>();
                foreach (var size in Sizes)
                {
                    var source = Path.Combine(assets, $"Square44x44Logo.targetsize-{size}.png");
                    if (!File.Exists(source)) continue;

                    var tinted = Path.Combine(scratch, $"{size}.png");
                    tint(source, tinted, colour);
                    frames.Add(File.ReadAllBytes(tinted));
                }

                if (frames.Count == 0) return null;

                // Write beside, then move: the watcher must never hand the shell
                // a half-written file.
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, IcoWriter.Build(frames));
                File.Move(temp, path, overwrite: true);
                return path;
            }
            finally
            {
                try { Directory.Delete(scratch, recursive: true); } catch { }
            }
        }
    }

    // An .ico container whose frames are PNG files, which Windows has read
    // since Vista. Sizes come from each PNG's own header, never from a name.
    internal static class IcoWriter
    {
        internal static byte[] Build(IReadOnlyList<byte[]> pngs)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)pngs.Count);

            var offset = 6 + 16 * pngs.Count;
            foreach (var png in pngs)
            {
                var (width, height) = PngSize(png);
                writer.Write((byte)(width >= 256 ? 0 : width));
                writer.Write((byte)(height >= 256 ? 0 : height));
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(png.Length);
                writer.Write(offset);
                offset += png.Length;
            }

            foreach (var png in pngs) writer.Write(png);
            writer.Flush();
            return stream.ToArray();
        }

        // IHDR is always the first chunk: signature (8), length (4), "IHDR" (4),
        // then width and height as big-endian 32-bit integers.
        internal static (int Width, int Height) PngSize(byte[] png)
        {
            if (png.Length < 24 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
            {
                throw new ArgumentException("not a PNG", nameof(png));
            }

            int Be(int at) => (png[at] << 24) | (png[at + 1] << 16) | (png[at + 2] << 8) | png[at + 3];
            return (Be(16), Be(20));
        }
    }
}
