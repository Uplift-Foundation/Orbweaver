using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Orbweaver.IntegrationTests;

// CB-551: a dial leaves behind how far it got, and the settings row reads it.
// Real loopback sockets and the real managed handshake, because the
// distinction is made on the wire: a port nobody holds refuses the TCP
// connect, and a port somebody holds accepts it and then the handshake is
// what fails. Nothing here touches a key store.
public class PeerDialOutcomeTests
{
    private static readonly Lazy<PeerIdentity.Own> Mine = new(() => PeerIdentity.OwnFrom(PeerIdentity.NewPkcs12("CN=outcome")));
    private static readonly Lazy<PeerIdentity.Own> Theirs = new(() => PeerIdentity.OwnFrom(PeerIdentity.NewPkcs12("CN=theirs")));

    // Dials as Mine, and trusts `trusted` for every machine (or nobody).
    private static PeerLink Link(string? trusted = null)
    {
        _ = Mine.Value; // keygen outside the dial's clock
        return new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask,
            KnownPeer: machine => trusted is null ? null : new PeerIdentity.Peer(trusted, machine),
            Own: () => Mine.Value))
        { DialTimeout = TimeSpan.FromSeconds(5) };
    }

    // Accepts TCP and hangs up at once: the handshake reads end of stream.
    private static (TcpListener Listener, int Port) HangsUp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            try { while (true) (await listener.AcceptTcpClientAsync()).Dispose(); }
            catch { }
        });
        return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Nothing listening: the TCP connect is refused, so nothing answered.
    [Fact]
    public async Task APortNobodyHoldsIsRecordedAsNoAnswer()
    {
        using var link = Link();

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", ClosedPort()));

        Assert.Equal(PeerLink.DialOutcome.NoAnswer, link.LastDial("mini"));
    }

    // TCP accepted, TLS failed. The machine is there, and the row must not
    // say otherwise.
    [Fact]
    public async Task AHandshakeThatFailsAfterTheSocketIsUpIsRecordedAsHandshakeFailed()
    {
        using var link = Link();
        var (listener, port) = HangsUp();
        try
        {
            Assert.False(await link.ConnectAsync("mini", "127.0.0.1", port));

            Assert.Equal(PeerLink.DialOutcome.HandshakeFailed, link.LastDial("mini"));
        }
        finally { listener.Stop(); }
    }

    // A real peer whose certificate is not the one we pinned: the handshake
    // completes and we refuse it. Pairing again is the only fix, and the row
    // says so.
    [Fact]
    public async Task AnUntrustedPinIsRecordedAsPinChanged()
    {
        _ = Theirs.Value;
        using var server = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask,
            KnownPeer: _ => null,
            Own: () => Theirs.Value));
        server.Listen(0);

        using var link = Link(trusted: "0000");

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", server.BoundPort));

        Assert.Equal(PeerLink.DialOutcome.PinChanged, link.LastDial("mini"));
    }

    // A successful dial clears whatever an earlier one left.
    [Fact]
    public async Task ASuccessfulDialClearsTheLastFailure()
    {
        _ = Theirs.Value;
        using var server = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask,
            KnownPeer: machine => new PeerIdentity.Peer(Mine.Value.Pin, machine),
            Own: () => Theirs.Value));
        server.Listen(0);

        using var link = Link(trusted: Theirs.Value.Pin);

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", ClosedPort()));
        Assert.Equal(PeerLink.DialOutcome.NoAnswer, link.LastDial("mini"));

        Assert.True(await link.ConnectAsync("mini", "127.0.0.1", server.BoundPort));
        Assert.Equal(PeerLink.DialOutcome.None, link.LastDial("mini"));
    }

    // The later outcome replaces the earlier: a machine that stopped failing
    // TLS and went away reads as unreachable, not as still failing TLS.
    [Fact]
    public async Task TheLatestDialWins()
    {
        using var link = Link();
        var (listener, port) = HangsUp();
        try
        {
            Assert.False(await link.ConnectAsync("mini", "127.0.0.1", port));
            Assert.Equal(PeerLink.DialOutcome.HandshakeFailed, link.LastDial("mini"));
        }
        finally { listener.Stop(); }

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", ClosedPort()));
        Assert.Equal(PeerLink.DialOutcome.NoAnswer, link.LastDial("mini"));
    }
}
