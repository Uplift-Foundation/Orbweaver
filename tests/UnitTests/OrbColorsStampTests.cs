using Xunit;

namespace Orbweaver.Tests;

// CB-577 (frames-v30): OrbColors.Set is the only writer of the three state colours, and a real change also stamps
// OrbColorsChangedAt, which phones read as orb_colors.changed_at to follow the desktop that changed last.
[Collection("Settings")]
public class OrbColorsStampTests : IDisposable
{
    private readonly Func<DateTimeOffset> _clock = OrbColors.Now;
    private long _now = 1_794_100_000;

    public OrbColorsStampTests()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb577-stamp-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();
        OrbColors.Now = () => DateTimeOffset.FromUnixTimeSeconds(_now);
    }

    public void Dispose() => OrbColors.Now = _clock;

    [Fact]
    public void A_colour_never_changed_is_stamp_zero_and_wire_null()
    {
        Assert.Equal(0, OrbweaverSettings.OrbColorsChangedAt);
        Assert.Null(OrbColors.Wire("idle"));
        Assert.Equal("""{"t":"orb_colors","changed_at":0}""", RelayOrbColors.Frame());
    }

    [Fact]
    public void Set_stamps_on_a_real_change_and_the_frame_follows()
    {
        OrbColors.Set("generating", "#AF5FD7");

        Assert.Equal(1_794_100_000, OrbweaverSettings.OrbColorsChangedAt);
        Assert.Equal("#AF5FD7", OrbColors.Wire("generating"));
        Assert.Equal("""{"t":"orb_colors","changed_at":1794100000,"generating":"#AF5FD7"}""", RelayOrbColors.Frame());
    }

    [Fact]
    public void Set_writing_what_is_already_stored_stamps_nothing()
    {
        OrbColors.Set("idle", "#5F87D7");
        _now += 50;

        OrbColors.Set("idle", "#5F87D7");
        Assert.Equal(1_794_100_000, OrbweaverSettings.OrbColorsChangedAt);

        OrbColors.Set("waiting", null);   // null over null is no change either
        Assert.Equal(1_794_100_000, OrbweaverSettings.OrbColorsChangedAt);

        OrbColors.Set("idle", "#5F87D8");
        Assert.Equal(1_794_100_050, OrbweaverSettings.OrbColorsChangedAt);
    }

    [Fact]
    public void Reset_to_the_built_in_is_a_change_and_stamps()
    {
        OrbColors.Set("waiting", "#D7875F");
        _now += 10;

        OrbColors.Set("waiting", null);

        Assert.Equal(1_794_100_010, OrbweaverSettings.OrbColorsChangedAt);
        Assert.Null(OrbColors.Wire("waiting"));
    }

    [Fact]
    public void Wire_drops_a_hand_edited_bad_value_and_writes_capitals_without_alpha()
    {
        OrbweaverSettings.IdleColor = "not a colour";
        OrbweaverSettings.GeneratingColor = "  ";
        OrbweaverSettings.WaitingColor = "#80d7875f";   // alpha is dropped, as the orb itself drops it

        Assert.Null(OrbColors.Wire("idle"));
        Assert.Null(OrbColors.Wire("generating"));
        Assert.Equal("#D7875F", OrbColors.Wire("waiting"));
        Assert.Null(OrbColors.Wire("ended"));   // an unrecognised state reads as idle, as For does
    }

    [Fact]
    public void An_unknown_state_writes_the_idle_colour_as_For_reads_it()
    {
        OrbColors.Set("ended", "#111111");
        Assert.Equal("#111111", OrbColors.Wire("idle"));
    }
}
