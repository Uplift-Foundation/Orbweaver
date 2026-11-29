using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Xunit;

namespace Orbweaver.Tests.Muse;

// CB-521 addendum: the picture a Muse main orb and its panel header wear. Decoding needs
// Avalonia's bitmap, so these run headless here rather than in UnitTests.
[Collection("Settings")]
public class MuseAvatarTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb521-av-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP438DwHx9mGBkKAFPWn4ETg8N3AAAAAElFTkSuQmCC");
    private static readonly byte[] Png2 = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    public void Dispose()
    {
        MuseAvatars.IsDark = () => false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    private string File2(string name, byte[]? bytes = null)
    {
        Directory.CreateDirectory(_dir);
        var f = Path.Combine(_dir, name);
        File.WriteAllBytes(f, bytes ?? Png);
        return f;
    }

    private static SessionStatus Status(string? light, string? dark, string title = "Juno") => new()
    {
        Source = SessionSource.Muse, State = "idle", Title = title, Cwd = "", Presence = OrbPresence.Present,
        MuseAvatarFile = light, MuseAvatarDarkFile = dark,
    };

    private static OrbWindow Orb(SessionStatus s, string key = "muse:main")
    {
        var orb = new OrbWindow(key);
        orb.UpdateFrom(s);
        return orb;
    }

    [AvaloniaFact]
    public void A_picture_decodes_from_its_file_and_none_or_an_unreadable_one_is_null()
    {
        MuseAvatars.IsDark = () => false;
        Assert.NotNull(MuseAvatars.For(File2("l.png"), null));
        Assert.Null(MuseAvatars.For(null, null));
        Assert.Null(MuseAvatars.For(File2("junk.png", [1, 2, 3]), null));
        Assert.Null(MuseAvatars.For(Path.Combine(_dir, "absent.png"), null));
        Assert.StartsWith("muse:", MuseAvatars.Key("/x"));
    }

    [AvaloniaFact]
    public void Dark_mode_draws_the_dark_picture_and_falls_back_to_the_light_one_when_it_will_not_decode()
    {
        var light = File2("l2.png");
        var dark = File2("d2.png", Png2);
        MuseAvatars.IsDark = () => true;
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(dark), dark), MuseAvatars.For(light, dark));

        var bad = File2("bad.png", [9, 9, 9]);
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(light), light), MuseAvatars.For(light, bad));
        Assert.Null(MuseAvatars.For(null, bad));
    }

    [AvaloniaFact]
    public void The_main_chats_header_face_is_the_agents_and_every_other_muse_chat_keeps_its_letters()
    {
        MuseAvatars.IsDark = () => false;
        var light = File2("l3.png");
        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.Connected, "", [], [], new MuseIdentity("Juno", null, light, null)));

        var face = SessionIdentity.For(MuseScan.MainKey);
        Assert.Equal("Juno", face.Name);
        Assert.NotNull(face.Avatar);
        Assert.True(face.DrawsItsOwnCircle);
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.KeyFor("s1")));

        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.Connected, "", [], [], new MuseIdentity("Juno", null, null, null)));
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.MainKey));
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.MainKey));
    }

    [AvaloniaFact]
    public void An_orb_with_an_avatar_shows_the_picture_and_one_without_shows_initials()
    {
        MuseAvatars.IsDark = () => false;
        var withPicture = Orb(Status(File2("o.png"), null));
        Assert.False(withPicture.Glyph.IsVisible);
        Assert.True(withPicture.AvatarImage.IsVisible && withPicture.AvatarImage.Source is not null);

        var without = Orb(Status(null, null));
        Assert.True(without.Glyph.IsVisible);
        Assert.False(without.AvatarImage.IsVisible);

        var unreadable = Orb(Status(Path.Combine(_dir, "gone.png"), null));
        Assert.True(unreadable.Glyph.IsVisible);
    }

    [AvaloniaFact]
    public void The_orb_swaps_to_the_dark_picture_when_the_theme_goes_dark()
    {
        var light = File2("ol.png");
        var dark = File2("od.png", Png2);
        MuseAvatars.IsDark = () => false;
        var orb = Orb(Status(light, dark));
        var lightFrame = OpenClawAvatars.ForFile(MuseAvatars.Key(light), light)!.Frames[0];
        Assert.Same(lightFrame, orb.AvatarImage.Source);

        MuseAvatars.IsDark = () => true;
        orb.UpdateFrom(Status(light, dark));
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(dark), dark)!.Frames[0], orb.AvatarImage.Source);
    }

    [AvaloniaFact]
    public void A_side_chat_orb_keeps_its_initials()
    {
        var side = Orb(Status(null, null, "Side"), "muse:s1");
        Assert.True(side.Glyph.IsVisible);
    }
}
