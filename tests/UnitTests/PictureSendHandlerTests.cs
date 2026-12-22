using Xunit;

namespace Orbweaver.Tests;

// CB-583: the far machine's handling of a message with pictures. No frame, no socket and no window:
// bytes and two fake delivery routes in, a result out. Each negative control is paired with the same
// call succeeding, so a refusal cannot be a broken setup, and the text arrives in every one of them.
public class PictureSendHandlerTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7];
    private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 7, 7];
    private static readonly byte[] Text = "this is text, called picture.png"u8.ToArray();

    private sealed class Rig
    {
        public readonly List<string> Typed = new();
        public readonly List<string> Handed = new();
        public readonly List<(byte[] Bytes, string Kind)> Saved = new();
        public bool SaveFails, SaveThrows, TypeFails, HandFails, TypeThrows;
        public string TypeCode = MirrorProtocol.ErrTypeFailed;
        public string? TypeWhy;
        public bool HasType = true, HasMessage = true;

        public string? Save(byte[] bytes, string kind)
        {
            if (SaveThrows) throw new IOException("disk full");
            if (SaveFails) return null;
            Saved.Add((bytes, kind));
            return $"/far/paste-{Saved.Count}.{kind}";
        }

        public PictureSendHandler.Routes Routes() => new(
            HasType ? line =>
            {
                Typed.Add(line);
                if (TypeThrows) throw new InvalidOperationException("tmux went away");
                return Task.FromResult(TypeFails
                    ? new PictureSendHandler.RouteResult(false, TypeCode, TypeWhy)
                    : new PictureSendHandler.RouteResult(true, Via: MirrorProtocol.ViaTyped));
            } : null,
            HasMessage ? line =>
            {
                Handed.Add(line);
                return Task.FromResult(HandFails
                    ? new PictureSendHandler.RouteResult(false, MirrorProtocol.ErrDeliverFailed)
                    : new PictureSendHandler.RouteResult(true, AgentStatus: "idle", Via: MirrorProtocol.ViaMessage));
            } : null);

        public Task<PictureSendHandler.Result> Run(string caption, IReadOnlyList<byte[]> pictures, bool takes = true) =>
            PictureSendHandler.HandleAsync(caption, pictures, takes, Save, Routes());
    }

    [Fact]
    public async Task ACaptionAndTwoPicturesAreTypedAsOneLineOfCaptionThenPaths()
    {
        var rig = new Rig();

        var result = await rig.Run("look at these", [Png, Jpg]);

        Assert.True(result.Delivered);
        Assert.Equal(MirrorProtocol.ViaTyped, result.Via);
        Assert.Equal("look at these /far/paste-1.png /far/paste-2.jpg", rig.Typed.Single());
        Assert.Empty(rig.Handed);
        Assert.Equal(["/far/paste-1.png", "/far/paste-2.jpg"], result.Paths);
        Assert.Empty(result.Rejected);
        Assert.Equal([("png"), ("jpg")], rig.Saved.Select(s => s.Kind));
        Assert.Equal(Png, rig.Saved[0].Bytes);
    }

    [Fact]
    public async Task APictureOnlyMessageTypesJustThePaths()
    {
        var rig = new Rig();
        var result = await rig.Run("", [Png]);
        Assert.Equal("/far/paste-1.png", rig.Typed.Single());
        Assert.True(result.Delivered);
    }

    [Fact]
    public async Task ANonPictureByteStreamSentAsAPngIsRefusedAndTheTextAndTheGoodPictureStillGo()
    {
        var rig = new Rig();

        var result = await rig.Run("two files", [Text, Png]);

        Assert.True(result.Delivered);
        Assert.Equal([(0, PeerPictures.NotPicture)], result.Rejected);
        Assert.Equal("two files /far/paste-1.png", rig.Typed.Single());
        // Only the real picture was ever written to disk.
        Assert.Single(rig.Saved);
        Assert.Equal(Png, rig.Saved[0].Bytes);
    }

    [Fact]
    public async Task AnOverLimitPictureIsNamedAndTheRestGo()
    {
        var rig = new Rig();
        var big = new byte[(int)PeerPictures.MaxPictureBytes + 1];
        Array.Copy(Png, big, Png.Length);

        var result = await rig.Run("big and small", [big, Png]);

        Assert.True(result.Delivered);
        Assert.Equal([(0, PeerPictures.TooLarge)], result.Rejected);
        Assert.Equal("big and small /far/paste-1.png", rig.Typed.Single());

        // Control: the same picture one byte smaller is kept.
        var control = new Rig();
        var fits = new byte[(int)PeerPictures.MaxPictureBytes];
        Array.Copy(Png, fits, Png.Length);
        var ok = await control.Run("big and small", [fits, Png]);
        Assert.Empty(ok.Rejected);
        Assert.Equal(2, ok.Paths.Count);
    }

    [Fact]
    public async Task APictureThatCannotBeSavedIsNamedWhetherTheSaveReturnsNullOrThrows()
    {
        foreach (var throws in new[] { false, true })
        {
            var rig = new Rig { SaveFails = !throws, SaveThrows = throws };
            var result = await rig.Run("words", [Png]);

            Assert.True(result.Delivered);
            Assert.Equal([(0, PeerPictures.Unsaved)], result.Rejected);
            Assert.Equal("words", rig.Typed.Single());
        }
    }

    [Fact]
    public async Task ASessionThatTakesNoPicturesGetsTheCaptionAloneAndEveryPictureIsRefused()
    {
        var rig = new Rig();

        var result = await rig.Run("hello desktop", [Png, Jpg], takes: false);

        Assert.True(result.Delivered);
        Assert.Equal("hello desktop", rig.Typed.Single());
        Assert.Equal([(0, PeerPictures.NoPictures), (1, PeerPictures.NoPictures)], result.Rejected);
        Assert.Empty(rig.Saved);
        Assert.Empty(result.Paths);
    }

    [Fact]
    public async Task NothingToTypeTypesNothingAndSaysSo()
    {
        var rig = new Rig();

        var result = await rig.Run("  ", [Text]);

        Assert.False(result.Delivered);
        Assert.Equal(MirrorProtocol.ErrBadPicture, result.Error);
        Assert.Equal([(0, PeerPictures.NotPicture)], result.Rejected);
        Assert.Empty(rig.Typed);
        Assert.Empty(rig.Handed);

        // Control: the same empty caption with a real picture types its path.
        Assert.True((await new Rig().Run("  ", [Png])).Delivered);
    }

    [Fact]
    public async Task ATerminalThatFailsHandsTheSameLineToTheMessagingSocket()
    {
        var rig = new Rig { TypeFails = true };

        var result = await rig.Run("still arrives", [Png]);

        Assert.True(result.Delivered);
        Assert.Equal(MirrorProtocol.ViaMessage, result.Via);
        Assert.Equal("idle", result.AgentStatus);
        Assert.Equal(rig.Typed.Single(), rig.Handed.Single());
        Assert.Equal("still arrives /far/paste-1.png", rig.Handed.Single());
    }

    [Fact]
    public async Task ATerminalThatThrowsHandsOverToo()
    {
        var rig = new Rig { TypeThrows = true };
        var result = await rig.Run("x", [Png]);
        Assert.True(result.Delivered);
        Assert.Equal(MirrorProtocol.ViaMessage, result.Via);
    }

    [Fact]
    public async Task AScreenNotAtItsPromptHandsOverAndOnlyBothFailingIsTold()
    {
        var rig = new Rig { TypeFails = true, TypeCode = MirrorProtocol.ErrNotAtPrompt, TypeWhy = "a dialog is open" };
        Assert.True((await rig.Run("x", [Png])).Delivered);

        var both = new Rig { TypeFails = true, HandFails = true, TypeCode = MirrorProtocol.ErrNotAtPrompt, TypeWhy = "a dialog is open" };
        var result = await both.Run("x", [Png]);

        Assert.False(result.Delivered);
        // The first refusal is the one the person is told, with its own reason.
        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, result.Error);
        Assert.Equal("a dialog is open", result.Why);
        Assert.Single(both.Handed);
        // The picture was kept all the same, so a retry does not have to send it again.
        Assert.Equal(["/far/paste-1.png"], result.Paths);
    }

    [Fact]
    public async Task ASessionWithOnlyTheMessagingSocketUsesIt()
    {
        var rig = new Rig { HasType = false };
        var result = await rig.Run("socket", [Png]);
        Assert.Equal(MirrorProtocol.ViaMessage, result.Via);
        Assert.Empty(rig.Typed);
    }

    [Fact]
    public async Task ASessionWithNoRouteAtAllSaysThereIsNoPane()
    {
        var rig = new Rig { HasType = false, HasMessage = false };
        var result = await rig.Run("nowhere", [Png]);
        Assert.False(result.Delivered);
        Assert.Equal(MirrorProtocol.ErrNoPane, result.Error);
    }

    [Fact]
    public async Task ARouteThatThrowsIsReadAsADeliveryFailureNotACrash()
    {
        var rig = new Rig { HasType = false };
        var handler = await PictureSendHandler.HandleAsync("x", [Png], true, rig.Save,
            new PictureSendHandler.Routes(null, _ => throw new InvalidOperationException("socket gone")));
        Assert.False(handler.Delivered);
        Assert.Equal(MirrorProtocol.ErrDeliverFailed, handler.Error);
    }
}
