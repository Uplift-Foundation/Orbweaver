using System.Security.Cryptography;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552: a picture path to the bounded rendition, on the machine that owns it. The disk is a fake here; the
// integration suite runs the same class over real files.
public class ChatPictureSourceTests
{
    internal static byte[] Png(int w, int h)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(30, 120, 200));
            using var paint = new SKPaint { Color = SKColors.Orange };
            canvas.DrawCircle(w / 2f, h / 2f, Math.Min(w, h) / 3f, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeFiles : IChatPictureFiles
    {
        public string Home { get; init; } = "/home/w";
        public bool IsWindows { get; init; }
        public readonly Dictionary<string, (byte[] Bytes, long Mtime, long? StatSize)> Files = new();
        public readonly HashSet<string> Directories = new();
        public int ReadCount;

        public bool TryStat(string path, out long size, out long mtimeMs)
        {
            size = 0; mtimeMs = 0;
            if (Directories.Contains(path) || !Files.TryGetValue(path, out var f)) return false;
            size = f.StatSize ?? f.Bytes.Length;
            mtimeMs = f.Mtime;
            return true;
        }

        public byte[]? ReadAll(string path)
        {
            ReadCount++;
            return Files.TryGetValue(path, out var f) ? f.Bytes : null;
        }
    }

    [Fact]
    public void An_existing_picture_resolves_to_a_bounded_jpeg()
    {
        var files = new FakeFiles();
        files.Files["/p/a.png"] = (Png(200, 100), 1, null);
        var offered = new ChatPictureSource(files).Resolve("/p/a.png")!;
        Assert.Equal("image/jpeg", offered.Mime);
        Assert.True(offered.Bytes.Length <= MusePictureOffer.MaxBytes);
        using var back = SKBitmap.Decode(offered.Bytes);
        Assert.Equal((200, 100), (back.Width, back.Height));
    }

    [Fact]
    public void Missing_directory_oversized_empty_and_not_a_picture_all_resolve_to_nothing()
    {
        var files = new FakeFiles();
        files.Directories.Add("/p/dir.png");
        files.Files["/p/big.png"] = (Png(10, 10), 1, MusePictureOffer.MaxSourceBytes + 1);
        files.Files["/p/empty.png"] = ([], 1, null);
        files.Files["/p/text.png"] = ("not a picture"u8.ToArray(), 1, null);
        var source = new ChatPictureSource(files);

        Assert.Null(source.Resolve("/p/missing.png"));
        Assert.Null(source.Resolve("/p/dir.png"));
        Assert.Null(source.Resolve("/p/big.png"));
        Assert.Null(source.Resolve("/p/empty.png"));
        Assert.Null(source.Resolve("/p/text.png"));
        Assert.Null(source.Resolve(null));
        Assert.Null(source.Resolve(""));
        // The over-cap file is refused on its stat, before a byte is read; only the text one was read.
        Assert.Equal(1, files.ReadCount);
    }

    [Fact]
    public void A_file_that_cannot_be_read_after_its_stat_resolves_to_nothing()
    {
        var files = new FakeFiles();
        files.Files["/p/a.png"] = (Png(10, 10), 1, null);
        var source = new ChatPictureSource(new VanishingFiles(files));
        Assert.Null(source.Resolve("/p/a.png"));
    }

    private sealed class VanishingFiles(FakeFiles inner) : IChatPictureFiles
    {
        public string Home => inner.Home;
        public bool IsWindows => inner.IsWindows;
        public bool TryStat(string path, out long size, out long mtimeMs) => inner.TryStat(path, out size, out mtimeMs);
        public byte[]? ReadAll(string path) => null;
    }

    [Fact]
    public void Home_relative_paths_expand_against_this_machines_home()
    {
        var files = new FakeFiles { Home = "/home/w" };
        files.Files[Path.Combine("/home/w", "pics/a.png")] = (Png(20, 20), 1, null);
        Assert.NotNull(new ChatPictureSource(files).Resolve("~/pics/a.png"));
    }

    [Theory]
    [InlineData("~/a.png", "/h", false, "/h/a.png")]
    [InlineData("/a/b.png", "/h", false, "/a/b.png")]
    [InlineData(@"C:\a\b.png", "/h", false, null)]      // a drive path is nothing off Windows
    [InlineData(@"C:\a\b.png", "/h", true, @"C:\a\b.png")]
    [InlineData(@"C:\My Pictures\b c.png", "/h", true, @"C:\My Pictures\b c.png")]   // spaced, delimited in the text
    [InlineData(@"C:\My Pictures\b c.png", "/h", false, null)]
    [InlineData("//host/a.png", "/h", false, null)]
    [InlineData("a.png", "/h", false, null)]
    public void Expand_reads_each_form(string path, string home, bool windows, string? expected)
    {
        var got = ChatPictureSource.Expand(path, home, windows);
        // `~/` goes through Path.Combine, whose separator is the platform's own.
        Assert.Equal(path.StartsWith("~/") ? Path.Combine(home, path[2..]) : expected, got);
    }

    [Fact]
    public void The_cache_answers_a_repeat_without_reading_and_a_changed_file_is_read_again()
    {
        var files = new FakeFiles();
        files.Files["/p/a.png"] = (Png(40, 40), 1, null);
        var source = new ChatPictureSource(files);

        var first = source.Resolve("/p/a.png");
        var again = source.Resolve("/p/a.png");
        Assert.Same(first, again);
        Assert.Equal(1, files.ReadCount);

        // Replaced under the same name: a new mtime and size is a new key.
        files.Files["/p/a.png"] = (Png(80, 40), 2, null);
        var changed = source.Resolve("/p/a.png")!;
        Assert.Equal(2, files.ReadCount);
        Assert.NotEqual(first!.Hash, changed.Hash);
    }

    [Fact]
    public void A_refusal_is_cached_too()
    {
        var files = new FakeFiles();
        files.Files["/p/text.png"] = ("nope"u8.ToArray(), 1, null);
        var source = new ChatPictureSource(files);
        Assert.Null(source.Resolve("/p/text.png"));
        Assert.Null(source.Resolve("/p/text.png"));
        Assert.Equal(1, files.ReadCount);
        Assert.Equal(1, source.Count);
    }

    [Fact]
    public void The_cache_is_bounded_and_lets_the_least_recently_used_go()
    {
        var files = new FakeFiles();
        var png = Png(8, 8);
        for (var i = 0; i <= ChatPictureSource.Capacity; i++) files.Files[$"/p/{i}.png"] = (png, 1, null);
        var source = new ChatPictureSource(files);

        for (var i = 0; i < ChatPictureSource.Capacity; i++) source.Resolve($"/p/{i}.png");
        source.Resolve("/p/0.png");                       // touch 0: now 1 is the oldest
        source.Resolve($"/p/{ChatPictureSource.Capacity}.png");   // the 49th
        Assert.Equal(ChatPictureSource.Capacity, source.Count);

        var reads = files.ReadCount;
        source.Resolve("/p/0.png");
        Assert.Equal(reads, files.ReadCount);             // still held
        source.Resolve("/p/1.png");
        Assert.Equal(reads + 1, files.ReadCount);         // was let go, read again
    }

    [Fact]
    public void A_large_picture_comes_back_under_the_budget_and_encodes_the_same_twice()
    {
        var big = Png(3000, 2000);
        var a = ChatPictureSource.FromBytes(big)!;
        var b = ChatPictureSource.FromBytes(big)!;
        Assert.True(a.Bytes.Length <= MusePictureOffer.MaxBytes);
        using var back = SKBitmap.Decode(a.Bytes);
        Assert.Equal(1280, Math.Max(back.Width, back.Height));
        // Deterministic: a relay line's img is stable across re-parses only if this holds.
        Assert.Equal(a.Hash, b.Hash);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(a.Bytes)).ToLowerInvariant(), a.Hash);
    }

    [Fact]
    public void Inline_bytes_that_are_empty_or_not_a_picture_give_nothing()
    {
        Assert.Null(ChatPictureSource.FromBytes(null));
        Assert.Null(ChatPictureSource.FromBytes([]));
        Assert.Null(ChatPictureSource.FromBytes("text"u8.ToArray()));
    }

    [Fact]
    public void The_real_file_seam_refuses_a_directory_and_a_missing_file_and_reads_a_real_one()
    {
        var dir = Directory.CreateTempSubdirectory("cb552-").FullName;
        try
        {
            var real = RealChatPictureFiles.Instance;
            Assert.False(real.TryStat(dir, out _, out _));
            Assert.False(real.TryStat(Path.Combine(dir, "missing.png"), out _, out _));
            Assert.Null(real.ReadAll(Path.Combine(dir, "missing.png")));
            var file = Path.Combine(dir, "a.png");
            File.WriteAllBytes(file, Png(12, 12));
            Assert.True(real.TryStat(file, out var size, out var mtime));
            Assert.Equal(new FileInfo(file).Length, size);
            Assert.True(mtime > 0);
            Assert.NotNull(real.ReadAll(file));
            Assert.Equal(OperatingSystem.IsWindows(), real.IsWindows);
            Assert.False(string.IsNullOrEmpty(real.Home));
            Assert.NotNull(ChatPictureSource.Shared);
        }
        finally { Directory.Delete(dir, true); }
    }
}
