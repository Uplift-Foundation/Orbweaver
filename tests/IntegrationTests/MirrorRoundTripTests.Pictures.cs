using System.Text.Json;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 surface B: a Claude Code reply that names an image, end to end over the peer mirror. The far side's
// transcript is a real file, the images are real PNGs on a real disk, the scope rule is the FILE request's own
// (a real BrowseFileSystem rooted in FileTree), the rendition is the real encoder, and the near side fetches by
// id through the real RemoteMirrorClient's MEDIA. Only the two SendFrame delegates stand in for PeerLink.
//
// What crosses is the rendition, never the path as something to read: the near side is handed an id, and the
// bytes it gets back are the far side's JPEG, not the PNG on disk.
public partial class MirrorRoundTripTests
{
    private static byte[] PicturePng(int w, int h, SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(colour);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    // An assistant row whose text is escaped properly, so a Windows path's backslashes stay a path.
    private static string Reply(string uuid, string text) =>
        $"{{\"type\":\"assistant\",\"uuid\":\"{uuid}\",\"timestamp\":\"{RowAt}\",\"message\":{{\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":{JsonSerializer.Serialize(text)}}}]}}}}";

    private static PeerChatPictures RealPictures(FileTree tree) => new(
        PeerMuseMedia.Pictures,
        tree.Env,
        path => new ChatPictureSource().Resolve(path)?.Bytes,
        bytes => ChatPictureSource.FromBytes(bytes)?.Bytes);

    private async Task<(Harness Harness, FileTree Tree, string Transcript)> PictureHarnessAsync(
        Func<FileTree, string[]> rows, bool offerPictures = true)
    {
        var tree = new FileTree();
        var transcript = WriteTranscript("pictures-" + Guid.NewGuid().ToString("N") + ".jsonl", rows(tree));
        var harness = new Harness(_dir, files: tree.Env, chatPictures: offerPictures ? RealPictures(tree) : null);
        harness.AddSession("job-hunter", transcript, s => s.Cwd = tree.Project);
        Assert.True(await harness.HandshakeAsync("job-hunter"));
        return (harness, tree, transcript);
    }

    [Fact]
    public async Task APictureAReplyNamesCrossesAsItsRenditionByIdAndOneOutsideTheScopeDoesNot()
    {
        string inScope = "", outside = "";
        var (harness, tree, _) = await PictureHarnessAsync(t =>
        {
            inScope = t.Write("shot.png", PicturePng(1600, 900, SKColors.CadetBlue));
            outside = Path.Combine(t.Outside, "secret.png");
            File.WriteAllBytes(outside, PicturePng(40, 40, SKColors.Red));
            return [Row("user", "u1", "show me"), Reply("a1", "Here they are:\n" + inScope + "\n" + outside)];
        });
        using var _ = tree;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        var turns = Assert.Single(harness.Windows).Turns.ToList();

        // The reply's own text still names both paths, so both are still links; one picture turn follows it.
        var text = turns.Single(t => t.Text.StartsWith("Here they are", StringComparison.Ordinal));
        Assert.Null(text.Picture);
        Assert.Contains(outside, text.Text);
        var picture = Assert.Single(turns, t => t.Picture is not null);
        Assert.Equal("shot.png", picture.Text);                        // captioned with its file name
        Assert.DoesNotContain(turns, t => t.Text == "secret.png");     // the refused one is not even a caption
        Assert.Equal(turns.IndexOf(text) + 1, turns.IndexOf(picture));

        // Exactly the rendition, fetched by id over MEDIA.
        var expected = ChatPictureSource.FromBytes(File.ReadAllBytes(inScope))!.Bytes;
        var got = await harness.Client.FetchMuseMediaAsync("job-hunter", picture.Picture!);
        Assert.Equal(expected, got);
        Assert.NotEqual(File.ReadAllBytes(inScope), got);   // the JPEG, not the PNG on disk
        using (var decoded = SKBitmap.Decode(got)) Assert.Equal(1280, decoded.Width);

        // And the out-of-scope file is not reachable by any id the frame named: it was never offered.
        var outsideRendition = ChatPictureSource.FromBytes(File.ReadAllBytes(outside))!.Bytes;
        Assert.Null(await harness.Client.FetchMuseMediaAsync("job-hunter", MirrorProtocol.AvatarIdOf(outsideRendition)));
    }

    [Fact]
    public async Task APictureNamedAfterThePanelOpenedArrivesOnTheUpdateWithItsId()
    {
        var (harness, tree, transcript) = await PictureHarnessAsync(_ => [Row("user", "u1", "hello"), Row("assistant", "a1", "hi")]);
        using var _ = tree;
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var path = tree.Write("later.png", PicturePng(64, 64, SKColors.Gold));
        File.AppendAllText(transcript, Reply("a2", "Done: " + path) + "\n");
        await harness.Server.TickAsync();

        var delta = Assert.Single(harness.Deltas);
        var picture = Assert.Single(delta.Turns, t => t.Picture is not null);
        Assert.Equal(ChatPictureSource.FromBytes(File.ReadAllBytes(path))!.Bytes,
            await harness.Client.FetchMuseMediaAsync("job-hunter", picture.Picture!));
    }

    [Fact]
    public async Task AMissingFileOrOneThatIsNotAPictureSendsNoPictureTurnAndTheLinkStays()
    {
        string gone = "", text = "";
        var (harness, tree, _) = await PictureHarnessAsync(t =>
        {
            gone = Path.Combine(t.Project, "gone.png");
            text = t.Write("notes.png", "not a picture"u8.ToArray());
            return [Reply("a1", "See " + gone + " and " + text)];
        });
        using var _ = tree;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        var turns = Assert.Single(harness.Windows).Turns.ToList();

        Assert.All(turns, t => Assert.Null(t.Picture));
        Assert.DoesNotContain(turns, t => t.Text is "" or "gone.png" or "notes.png");   // no bubble, no caption-only row
        Assert.Contains(turns, t => t.Text.Contains(gone));
    }

    [Fact]
    public async Task AServerThatOffersNoPicturesSendsTheReplyAsTextAndNoEmptyTurn()
    {
        string inScope = "";
        var (harness, tree, _) = await PictureHarnessAsync(t =>
        {
            inScope = t.Write("shot.png", PicturePng(32, 32, SKColors.Green));
            return [Reply("a1", "Here: " + inScope)];
        }, offerPictures: false);
        using var _ = tree;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        var turn = Assert.Single(Assert.Single(harness.Windows).Turns);
        Assert.Null(turn.Picture);
        Assert.Contains(inScope, turn.Text);
    }

    // The tail search reads the same rows several times while it grows and shrinks the window. Only the
    // pictures of the window actually sent may go into the store, or a discarded attempt would push pictures
    // the near side can see out of it.
    [Fact]
    public async Task OnlyThePicturesOfTheWindowSentAreOffered()
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var tree = new FileTree();
        using var _ = tree;
        var early = tree.Write("early.png", PicturePng(48, 48, SKColors.Purple));
        var rows = new List<string> { Reply("a0", "First: " + early) };
        rows.AddRange(Conversation(400));   // enough that the tail window starts after the first reply
        var transcript = WriteTranscript("long-pictures.jsonl", rows);

        var pictures = new PeerChatPictures(store, tree.Env, p => new ChatPictureSource().Resolve(p)?.Bytes,
            b => ChatPictureSource.FromBytes(b)?.Bytes);
        var harness = new Harness(_dir, files: tree.Env, chatPictures: pictures);
        harness.AddSession("job-hunter", transcript, s => s.Cwd = tree.Project);
        Assert.True(await harness.HandshakeAsync("job-hunter"));
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var window = Assert.Single(harness.Windows);
        Assert.True(window.From > 0, "the fixture must be long enough that the first reply is outside the tail");
        Assert.DoesNotContain(window.Turns, t => t.Picture is not null);
        Assert.Null(store.ById(MirrorProtocol.AvatarIdOf(ChatPictureSource.FromBytes(File.ReadAllBytes(early))!.Bytes)));
    }

    // qa-mini's finding on 07d905770: pictures counted towards the forty turns a first paint aims for, so a
    // picture-heavy session opened remotely on about two replies. Here the newest 128 KB (MirrorProtocol.InitialBytes) holds two replies naming
    // 24 pictures each (a reply's cap) and part of a 140 KB snapshot that pushes the conversation out of it; counted whole that is 50 turns and the
    // window stopped there. Counting conversation, it grows until the sixty turns before the snapshot are in it too.
    [Fact]
    public async Task PictureTurnsDoNotCountTowardsTheConversationAFirstPaintAimsFor()
    {
        var (harness, tree, _) = await PictureHarnessAsync(t =>
        {
            var paths = Enumerable.Range(1, 48)
                .Select(i => t.Write($"p{i:00}.png", PicturePng(8 + i, 8, SKColors.Teal))).ToList();
            var rows = new List<string>(Conversation(60))
            {
                "{\"type\":\"file-history-snapshot\",\"uuid\":\"h1\",\"blob\":\"" + new string('x', 140_000) + "\"}",
                Reply("a8", "The first lot:\n" + string.Join("\n", paths.Take(24))),
                Reply("a9", "And the rest:\n" + string.Join("\n", paths.Skip(24))),
            };
            return rows.ToArray();
        });
        using var _ = tree;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        var window = Assert.Single(harness.Windows);

        Assert.Equal(48, window.Turns.Count(t => t.Picture is not null));
        // Every picture turn in a sent window carries an id, so the rest is the conversation.
        var conversation = window.Turns.Count(t => t.Picture is null);
        Assert.True(conversation >= RemoteMirrorServer.EnoughTurnsToOpenOn, $"opened on {conversation} turns of conversation");
    }

    // The lead's bound, measured: a window naming a hundred pictures offers only as many as the store holds (the
    // newest), and every id it offered still answers MEDIA after another session's pictures went into the same
    // store and the first session was opened again. With a first-in-first-out store the reopen re-adds the
    // pictures the other session pushed out by evicting the window's own, and this fails.
    [Fact]
    public async Task AHundredPictureWindowOffersWhatTheStoreHoldsAndEveryIdStillAnswersAfterAReopen()
    {
        var tree = new FileTree();
        using var _ = tree;
        var paths = Enumerable.Range(0, 100)
            .Select(i => tree.Write($"h{i:000}.png", PicturePng(8 + i, 9, new SKColor((byte)i, 40, 160)))).ToList();
        var rows = new List<string>();
        for (var reply = 0; reply < 5; reply++)
            rows.Add(Reply("a" + reply, $"Batch {reply}:\n" + string.Join("\n", paths.Skip(reply * 20).Take(20))));
        var busy = WriteTranscript("hundred.jsonl", rows);

        var others = Enumerable.Range(0, 10)
            .Select(i => tree.Write($"o{i}.png", PicturePng(200 + i, 9, SKColors.Orange))).ToList();
        var other = WriteTranscript("other.jsonl", [Reply("b0", "Mine:\n" + string.Join("\n", others))]);

        var harness = new Harness(_dir, files: tree.Env, chatPictures: RealPictures(tree));
        harness.AddSession("job-hunter", busy, s => s.Cwd = tree.Project);
        harness.AddSession("other", other, s => s.Cwd = tree.Project);
        Assert.True(await harness.HandshakeAsync("job-hunter"));

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        var first = harness.Windows[^1].Turns;
        var ids = first.Where(t => t.Picture is not null).Select(t => t.Picture!).ToList();

        Assert.Equal(PeerMuseMedia.PictureCapacity, ids.Count);
        Assert.Equal(paths.Skip(100 - PeerMuseMedia.PictureCapacity).Select(Path.GetFileName),
            first.Where(t => t.Picture is not null).Select(t => t.Text));           // the newest, in order
        Assert.Equal(5, first.Count(t => t.Text.StartsWith("Batch ", StringComparison.Ordinal)));
        foreach (var id in ids) Assert.NotNull(await harness.Client.FetchMuseMediaAsync("job-hunter", id));

        Assert.True(await harness.HandshakeAsync("other"));
        Assert.True(await harness.Client.OpenAsync("other"));
        Assert.Equal(10, harness.Windows[^1].Turns.Count(t => t.Picture is not null));

        Assert.True(await harness.Client.OpenAsync("job-hunter"));
        Assert.Equal(ids, harness.Windows[^1].Turns.Where(t => t.Picture is not null).Select(t => t.Picture!));

        // The server's own store, which is what MEDIA answers from; the client keeps a cache of its own that would
        // hide an eviction.
        Assert.All(ids, id => Assert.NotNull(PeerMuseMedia.Pictures.ById(id)));
    }
}
