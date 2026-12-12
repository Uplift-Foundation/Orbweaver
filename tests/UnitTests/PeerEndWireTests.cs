using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-437: the codec for `end` and `end-result`, the signed message both desks
// build, and the roster's `end` capability. Every parser is fed the shapes a
// confused or hostile peer could send, because each answers null rather than a
// half-read body.
public class PeerEndWireTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly PeerEndWire.EndRequest Good =
        new(1, "s:abc-123", "bm9uY2U", 1_900_000_000, "c2ln", "Y2VydA==");

    // --- end -----------------------------------------------------------------

    [Fact]
    public void ARequestRoundTripsExactly()
    {
        var back = PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good));

        Assert.Equal(Good, back);
        Assert.Equal(new PeerEndContract.Fields(1, "s:abc-123", "bm9uY2U", 1_900_000_000), back!.Fields);
    }

    [Fact]
    public void ARequestCarriesTheDocumentedNamesAndNothingElse()
    {
        var names = PeerEndWire.EncodeRequest(Good).EnumerateObject().Select(p => p.Name).Order().ToArray();

        Assert.Equal(["cert", "expires_at", "nonce", "route", "sig", "v"], names);
    }

    [Fact]
    public void AnUnknownVersionStillParsesSoTheServerCanSayUnsupported()
    {
        var back = PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { V = 7 }));

        Assert.Equal(7, back!.V);
    }

    public static TheoryData<string> BadRequests() => new()
    {
        "[]",
        "\"end\"",
        "{}",
        // each field missing in turn
        """{"route":"s:a","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","expires_at":5,"cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","expires_at":5,"sig":"s"}""",
        // present but wrong
        """{"v":0,"route":"s:a","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":-1,"route":"s:a","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":"1","route":"s:a","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a\n","nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"","expires_at":5,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","expires_at":0,"sig":"s","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","expires_at":5,"sig":"","cert":"c"}""",
        """{"v":1,"route":"s:a","nonce":"n","expires_at":5,"sig":"s","cert":""}""",
        """{"v":1,"route":7,"nonce":"n","expires_at":5,"sig":"s","cert":"c"}""",
    };

    [Theory]
    [MemberData(nameof(BadRequests))]
    public void AMalformedRequestIsNull(string json) => Assert.Null(PeerEndWire.ParseRequest(J(json)));

    [Fact]
    public void EachStringIsBounded()
    {
        Assert.Null(PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { Route = new string('r', PeerEndWire.MaxRoute + 1) })));
        Assert.Null(PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { Nonce = new string('n', PeerEndWire.MaxNonce + 1) })));
        Assert.Null(PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { Sig = new string('s', PeerEndWire.MaxSig + 1) })));
        Assert.Null(PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { Cert = new string('c', PeerEndWire.MaxCert + 1) })));

        // ...and the bound itself is accepted.
        Assert.NotNull(PeerEndWire.ParseRequest(PeerEndWire.EncodeRequest(Good with { Route = new string('r', PeerEndWire.MaxRoute) })));
    }

    // --- end-result ----------------------------------------------------------

    [Fact]
    public void AnEndedResultRoundTripsWithItsCount()
    {
        var back = PeerEndWire.ParseResult(PeerEndWire.EncodeResult(new PeerEndResult(true, PeerEndCodes.Ended, null, 2)));

        Assert.Equal(new PeerEndResult(true, PeerEndCodes.Ended, null, 2), back);
    }

    [Fact]
    public void ARefusalRoundTripsWithTheFarDesksSentence()
    {
        var sent = PeerEndResult.Fail(PeerEndCodes.HostingDaemon, "It is hosting 3 background jobs.");

        Assert.Equal(sent, PeerEndWire.ParseResult(PeerEndWire.EncodeResult(sent)));
    }

    [Fact]
    public void ARefusalNeverWritesACountAndAnEndedWithoutOneOmitsIt()
    {
        var refused = PeerEndWire.EncodeResult(new PeerEndResult(false, PeerEndCodes.EndFailed, "x", 4));
        var bare = PeerEndWire.EncodeResult(new PeerEndResult(true, PeerEndCodes.Ended));

        Assert.False(refused.TryGetProperty("stopped", out _));
        Assert.Equal(["code", "ok"], bare.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    [Theory]
    [InlineData(PeerEndCodes.Ended)]
    [InlineData(PeerEndCodes.BadFrame)]
    [InlineData(PeerEndCodes.Unsupported)]
    [InlineData(PeerEndCodes.BadSignature)]
    [InlineData(PeerEndCodes.Expired)]
    [InlineData(PeerEndCodes.Replayed)]
    [InlineData(PeerEndCodes.UnknownSession)]
    [InlineData(PeerEndCodes.NotEndable)]
    [InlineData(PeerEndCodes.HostingDaemon)]
    [InlineData(PeerEndCodes.EndFailed)]
    public void EveryFarCodeIsBelieved(string code)
    {
        var sent = new PeerEndResult(code == PeerEndCodes.Ended, code);

        Assert.Equal(sent, PeerEndWire.ParseResult(PeerEndWire.EncodeResult(sent)));
    }

    public static TheoryData<string> BadResults() => new()
    {
        "[]",
        "{}",
        """{"ok":true}""",
        // asker-only codes are never a far desk's to send
        """{"ok":false,"code":"no_answer"}""",
        """{"ok":false,"code":"link_lost"}""",
        """{"ok":false,"code":"cannot_sign"}""",
        """{"ok":false,"code":"made_up"}""",
        // ok disagreeing with the code
        """{"ok":false,"code":"ended"}""",
        """{"ok":true,"code":"end_failed"}""",
        // counts
        """{"ok":true,"code":"ended","stopped":-1}""",
        """{"ok":true,"code":"ended","stopped":1001}""",
        """{"ok":false,"code":"end_failed","stopped":1}""",
        """{"ok":true,"code":"ended","stopped":"2"}""",
        // a sentence with a control character in it
        """{"ok":false,"code":"end_failed","why":"a\u0007b"}""",
    };

    [Theory]
    [MemberData(nameof(BadResults))]
    public void AnUnbelievableResultIsNull(string json) => Assert.Null(PeerEndWire.ParseResult(J(json)));

    [Fact]
    public void AnOverlongSentenceIsNotBelieved()
    {
        var sent = PeerEndResult.Fail(PeerEndCodes.EndFailed, new string('w', PeerEndWire.MaxWhy + 1));

        Assert.Null(PeerEndWire.ParseResult(PeerEndWire.EncodeResult(sent)));
    }

    [Fact]
    public void TheAskerOnlyCodesAreTheLaunchClientsWords()
    {
        Assert.Equal(PeerLaunchCodes.NoAnswer, PeerEndCodes.NoAnswer);
        Assert.Equal(PeerLaunchCodes.LinkLost, PeerEndCodes.LinkLost);
        Assert.Equal(PeerLaunchCodes.CannotSign, PeerEndCodes.CannotSign);
        Assert.DoesNotContain(PeerEndCodes.NoAnswer, PeerEndCodes.FarCodes);
    }

    // --- the signed message --------------------------------------------------

    [Fact]
    public void TheBodyIsCanonicalAndInTheDocumentedOrder()
    {
        var body = PeerEndContract.Body(new PeerEndContract.Fields(1, "s:a\"b", "n", 42));

        Assert.Equal("{\"v\":1,\"route\":\"s:a\\\"b\",\"nonce\":\"n\",\"expires_at\":42}", body);
    }

    [Fact]
    public void TheMessageIsDomainThenReceiverPinThenBody()
    {
        var f = new PeerEndContract.Fields(1, "s:a", "n", 42);

        var message = Encoding.UTF8.GetString(PeerEndContract.Message("PIN", f));

        Assert.Equal("orbweaver-peer-end-v1PIN" + PeerEndContract.Body(f), message);
        Assert.NotEqual(PeerTrustAnswer.Domain, PeerEndContract.Domain);
    }

    // --- the roster capability -----------------------------------------------

    [Fact]
    public void ARosterEntryWithoutEndSerialisesExactlyAsBefore()
    {
        var entry = new MirrorProtocol.MirrorRosterEntry("x", "claude", true, true, Route: "s:a");

        Assert.DoesNotContain("\"end\"", Encoding.UTF8.GetString(MirrorProtocol.RosterBytes([entry])));
    }

    [Fact]
    public void ARosterEntryCarriesEndAndReadsItBack()
    {
        var entry = new MirrorProtocol.MirrorRosterEntry("x", "claude", true, true, Route: "s:a",
            End: PeerEndContract.RosterCapability);

        var back = MirrorProtocol.DecodeRoster(MirrorProtocol.EncodeRoster([entry]))!;

        Assert.Contains("\"end\":1", Encoding.UTF8.GetString(MirrorProtocol.RosterBytes([entry])));
        Assert.Equal(1, back.Single().End);
    }

    [Fact]
    public void AnOlderDesksRosterReadsEndAsAbsent()
    {
        var older = Encoding.UTF8.GetBytes("""[{"name":"x","cli":"claude","transcript":true,"pane":true,"route":"s:a"}]""");

        var back = MirrorProtocol.DecodeRoster(Gzip(older))!;

        Assert.Null(back.Single().End);
    }

    [Fact]
    public void TheFailHelperCarriesNoCount()
    {
        Assert.Equal(new PeerEndResult(false, PeerEndCodes.NotEndable, "w", null), PeerEndResult.Fail(PeerEndCodes.NotEndable, "w"));
    }

    private static byte[] Gzip(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest))
            gz.Write(raw);
        return output.ToArray();
    }
}
