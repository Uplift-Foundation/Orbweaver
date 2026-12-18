using System.IO.Compression;
using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: the roster's trailing `warn` member (PeerEndWireTests' pattern for
// `end`). An entry without one serialises as before, so an ordinary roster keeps
// its CB-216 hash; one with it round-trips; an older desk reads it as absent and
// a newer one's unknown member is ignored.
public class PeerWarnWireTests
{
    private static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) gz.Write(raw);
        return ms.ToArray();
    }

    private static MirrorProtocol.MirrorRosterEntry Plain() =>
        new("x", "claude", true, true, Route: "s:a");

    [Fact]
    public void AnEntryWithoutWarnSerialisesExactlyAsBeforeAndKeepsItsHash()
    {
        var bytes = MirrorProtocol.RosterBytes([Plain()]);

        Assert.DoesNotContain("\"warn\"", Encoding.UTF8.GetString(bytes));
        Assert.Equal("""[{"name":"x","cli":"claude","transcript":true,"pane":true,"route":"s:a"}]""",
            Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void AnEntryCarriesWarnAndReadsItBack_AndItChangesTheHash()
    {
        var warned = Plain() with { Warn = "tmux_unreachable" };

        var back = MirrorProtocol.DecodeRoster(MirrorProtocol.EncodeRoster([warned]))!;

        Assert.Contains("\"warn\":\"tmux_unreachable\"", Encoding.UTF8.GetString(MirrorProtocol.RosterBytes([warned])));
        Assert.Equal("tmux_unreachable", back.Single().Warn);
        Assert.NotEqual(
            MirrorProtocol.Hash(MirrorProtocol.RosterBytes([Plain()])),
            MirrorProtocol.Hash(MirrorProtocol.RosterBytes([warned])));
    }

    [Fact]
    public void AnOlderDesksRosterReadsWarnAsAbsent()
    {
        var older = Encoding.UTF8.GetBytes("""[{"name":"x","cli":"claude","transcript":true,"pane":true,"route":"s:a"}]""");

        Assert.Null(MirrorProtocol.DecodeRoster(Gzip(older))!.Single().Warn);
    }

    [Fact]
    public void ANewerDesksUnknownMemberIsIgnoredAndAnUnknownCodeIsKeptAsText()
    {
        var newer = Encoding.UTF8.GetBytes(
            """[{"name":"x","cli":"claude","transcript":true,"pane":true,"route":"s:a","warn":"disk_full","future":1}]""");

        var entry = MirrorProtocol.DecodeRoster(Gzip(newer))!.Single();

        // Carried as received; it is the surfaces that drop what they cannot word (TmuxReach.Known).
        Assert.Equal("disk_full", entry.Warn);
        Assert.Null(TmuxReach.Known(entry.Warn));
    }
}
