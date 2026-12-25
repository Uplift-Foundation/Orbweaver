using Xunit;

namespace Orbweaver.Tests;

// CB-592 (frames-v32): the account's colour on the relay's `usage` frame. One
// optional key, last in each account, uppercase "#RRGGBB", present only when
// the account has a colour that meets the grammar the phone checks; any other
// value costs itself and not the account, as every frames-v12 key does.
public class RelayUsageColorTests
{
    private static RelayUsage.Account Account(string? color, long? stamp = 1700000000) =>
        new("a@example.com", "claude", "pro", 10, 100, 20, 200, 50, true,
            DisplayName: "Acme", Initials: "AC", OverrideUpdatedAt: stamp, Color: color);

    [Fact]
    public void AColourIsTheLastKey()
    {
        var json = RelayUsage.AccountJson(Account("#875FD7"));

        Assert.EndsWith(""","override_updated_at":1700000000,"color":"#875FD7"}""", json);
    }

    // Last even when override_updated_at is absent, so "last" never depends on
    // which other keys an account happens to carry.
    [Fact]
    public void AColourIsLastWithoutAStampToo()
    {
        Assert.EndsWith(""","color":"#00AFAF"}""", RelayUsage.AccountJson(Account("#00AFAF", stamp: null)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#875fd7")]   // lowercase: the phone drops it
    [InlineData("#8F7")]      // three digits
    [InlineData("875FD7")]    // no hash
    [InlineData("#875FD7A")]  // too long
    [InlineData("#87 FD7")]
    [InlineData("#GGGGGG")]
    public void AnythingButUppercaseSixDigitHexIsLeftOff(string? color)
    {
        var json = RelayUsage.AccountJson(Account(color));

        Assert.DoesNotContain("\"color\"", json);
        Assert.Contains("\"initials\":\"AC\"", json); // the account is still whole
    }

    [Fact]
    public void AColourChangeIsAFrameChange()
    {
        Assert.NotEqual(Account("#875FD7").Shape, Account("#00AFAF").Shape);
        Assert.NotEqual(Account(null).Shape, Account("#00AFAF").Shape);
        Assert.Equal(Account("#00AFAF").Shape, Account("#00AFAF").Shape);
    }

    private static readonly AccountUsage Reading =
        new("/tmp/cb592-relay", "acme", true, "team", null, null, null, DateTimeOffset.UnixEpoch);

    [Fact]
    public void TheLookCarriesTheOverridesColourAsUppercaseHex()
    {
        var look = AccountOrbs.LookFor(Reading, new AccountOrbOverride(null, null, null, 5, Color: "purple"), "/nowhere", _ => null);

        Assert.Equal("#875FD7", look.Color);
        Assert.Equal("#875FD7", RelayUsage.From(Reading, look: look).Color);
    }

    [Fact]
    public void NoColourNoOverrideAndAnUnofferedColourAllCarryNone()
    {
        Assert.Null(AccountOrbs.LookFor(Reading, new AccountOrbOverride("AC", null, null), "/nowhere", _ => null).Color);
        Assert.Null(AccountOrbs.LookFor(Reading, null, "/nowhere", _ => null).Color);
        Assert.Null(AccountOrbs.LookFor(Reading, new AccountOrbOverride("AC", null, null, Color: "chartreuse"), "/nowhere", _ => null).Color);
    }
}
