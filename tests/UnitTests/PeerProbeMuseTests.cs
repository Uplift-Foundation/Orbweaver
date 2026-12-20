using Xunit;

namespace Orbweaver.Tests;

// The probe's argument rules (CB-521). A send is a real message on a real account, so the refusals matter as
// much as the happy path.
public class PeerProbeMuseTests
{
    private static string? NoEnv(string _) => null;
    private static string? Allowed(string name) => name == PeerProbeMuse.AllowSendEnv ? "1" : null;

    [Fact]
    public void NoRouteMeansTheMainChatAndMainSaysTheSame()
    {
        Assert.Equal(("muse:main", (string?)null), Shape(PeerProbeMuse.Parse([], NoEnv)));
        Assert.Equal(("muse:main", (string?)null), Shape(PeerProbeMuse.Parse(["main"], NoEnv)));
        Assert.Equal(("muse:task:9", (string?)null), Shape(PeerProbeMuse.Parse(["muse:task:9"], NoEnv)));
    }

    [Fact]
    public void ASendNeedsItsTextAndTheEnvironmentSwitch()
    {
        var (_, noText) = PeerProbeMuse.Parse(["main", "--send"], Allowed);
        Assert.Equal("--send needs the text to send", noText);

        var (_, refused) = PeerProbeMuse.Parse(["main", "--send", "hi"], NoEnv);
        Assert.Contains("--send is refused", refused);
        Assert.Contains(PeerProbeMuse.AllowSendEnv, refused);

        Assert.Equal(("muse:main", (string?)"hi"), Shape(PeerProbeMuse.Parse(["--send", "hi"], Allowed)));
    }

    [Fact]
    public void MoreThanOneRouteOrANonMuseRouteIsAUsageError()
    {
        Assert.Equal("muse-chat takes at most one route", PeerProbeMuse.Parse(["main", "muse:x"], NoEnv).Error);
        var (request, error) = PeerProbeMuse.Parse(["sid:abc"], NoEnv);
        Assert.Null(request);
        Assert.Contains("'sid:abc' is not a Muse route", error);
    }

    private static (string Route, string? Send) Shape((PeerProbeMuse.Request? Request, string? Error) parsed)
    {
        Assert.Null(parsed.Error);
        return (parsed.Request!.Value.Route, parsed.Request.Value.SendText);
    }
}
