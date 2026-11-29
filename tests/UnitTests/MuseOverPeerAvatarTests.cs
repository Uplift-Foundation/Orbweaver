using System.Text;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-521 round 2: the parts of the avatar over the peer link that need no bitmap.
public class MuseOverPeerAvatarTests
{
    [Fact]
    public void TheFarStoreAnswersOnlyForWhatItOfferedAndForgetsTheOldestPastItsCapacity()
    {
        var store = new PeerMuseMedia();
        var first = store.Offer(Encoding.UTF8.GetBytes("first"));
        Assert.Equal(Encoding.UTF8.GetBytes("first"), store.ById(first));
        Assert.Equal(first, store.Offer(Encoding.UTF8.GetBytes("first")));   // the same bytes, the same id, one entry
        Assert.Null(store.ById("never:offered"));
        Assert.Null(store.ById(null));
        Assert.Null(store.ById(""));

        for (var i = 0; i < PeerMuseMedia.Capacity; i++) store.Offer(Encoding.UTF8.GetBytes("more " + i));

        Assert.Null(store.ById(first));   // forgotten: asking for it is answered no-avatar
        Assert.NotNull(store.ById(MirrorProtocol.AvatarIdOf(Encoding.UTF8.GetBytes("more " + (PeerMuseMedia.Capacity - 1)))));
    }

    [Theory]
    [InlineData(null, "generating", new[] { "working", "idle" })]
    [InlineData(null, "idle", new[] { "idle" })]
    [InlineData("waking", "idle", new[] { "waking", "idle" })]
    [InlineData("waiting_for_subagents", "idle", new[] { "working", "idle" })]
    [InlineData("waking", "generating", new[] { "waking", "idle" })]
    public void TheClipPlayedIsTheOneTheFarDesktopNamesElseWorkingWhileGeneratingElseIdle(string? clip, string state, string[] expected) =>
        Assert.Equal(expected, PeerMuseClips.Wanted(new MirrorProtocol.PeerMuse("chat", Clip: clip), state));

    [Fact]
    public void NoClipsMeansNoAnimation()
    {
        Assert.Null(PeerMuseClips.For(null, "idle"));
        Assert.Null(PeerMuseClips.For(new MirrorProtocol.PeerMuse("chat"), "idle"));
        Assert.Null(PeerMuseClips.For(new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string>()), "idle"));
        Assert.Null(PeerMuseClips.For(new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string> { ["idle"] = "x:1" }), "idle"));   // named, not fetched yet
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"w\":8,\"h\":8,\"frames\":[{\"ms\":50,\"data\":\"AAAA\"}]}")]                      // sides below 16
    [InlineData("{\"w\":72,\"h\":72,\"frames\":[]}")]                                                  // no frames
    [InlineData("{\"w\":72,\"h\":72,\"frames\":[{\"ms\":50,\"data\":\"!!!not base64\"}]}")]
    [InlineData("{\"w\":72,\"h\":72,\"frames\":[{\"ms\":50,\"data\":\"\"}]}")]                         // an empty frame
    public void ABundleThatIsNotOneIsRefused(string json) => Assert.Null(MusePeerArt.Decode(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void ABundleWithTooManyFramesIsRefused()
    {
        var frames = string.Join(",", Enumerable.Repeat("{\"ms\":50,\"data\":\"AAAA\"}", PersonaFrames.MaxFrames + 1));
        Assert.Null(MusePeerArt.Decode(Encoding.UTF8.GetBytes("{\"w\":72,\"h\":72,\"frames\":[" + frames + "]}")));
    }

    [Fact]
    public void AFrameOverTheContractsSizeIsRefused()
    {
        var big = Convert.ToBase64String(new byte[PersonaFrames.MaxFrameBytes + 1]);
        Assert.Null(MusePeerArt.Decode(Encoding.UTF8.GetBytes("{\"w\":72,\"h\":72,\"frames\":[{\"ms\":50,\"data\":\"" + big + "\"}]}")));
    }

    [Fact]
    public void NoIdentityOffersNothing()
    {
        var (persona, clips) = MusePeerArt.Offer(null, "Aria", new PeerMuseMedia());
        Assert.Null(persona);
        Assert.Null(clips);
    }

    [Fact]
    public void AnIdentityWithNoPictureYetOffersItsNameAndNoPictureOrClips()
    {
        var before = MusePeerArt.Source;
        try
        {
            MusePeerArt.Source = (_, _) => null;
            var (persona, clips) = MusePeerArt.Offer(new MuseIdentity("Aria", null, null, null), "Aria", new PeerMuseMedia());
            Assert.Equal("Aria", persona!.Name);
            Assert.Null(persona.AvatarId);
            Assert.Null(clips);

            Assert.Null(MusePeerArt.Offer(new MuseIdentity("", null, null, null), "  ", new PeerMuseMedia()).Persona);
        }
        finally { MusePeerArt.Source = before; }
    }

    // The phone's clip store is a store of its own, and also offers an ordinary picture file the way the
    // persona store does (its build step is the same bundle builder).
    [Fact]
    public async Task TheMuseClipStoreBuildsAPictureFileIntoABundleByItsHash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb521-muse-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "a.png");
            using (var bitmap = new SkiaSharp.SKBitmap(48, 48))
            {
                bitmap.Erase(new SkiaSharp.SKColor(30, 120, 200));
                using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(path, png.ToArray());
            }

            string? hash = null;
            await Orbweaver.Tests.MuseRemoteThreadTests.World.WaitAsync(() => (hash = PersonaImageStore.Muse.Offer(path)) is not null);   // built off this thread

            Assert.NotNull(PersonaImageStore.Muse.ById(hash!));
            Assert.Null(PersonaImageStore.Shared.ById(hash!));   // and only in its own store
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void AClipThatCannotBeBuiltIsNotOfferedAndDoesNotThrow()
    {
        Assert.Null(MusePeerArt.BundleOf(null!));
    }
}
