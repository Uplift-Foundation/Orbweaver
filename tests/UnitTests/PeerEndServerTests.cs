using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-437: the far desk's answer to `end`, in the order PeerEndServer documents,
// and the signature check under it. The ending itself is a fake: nothing is
// signalled.
public class PeerEndServerTests
{
    private static readonly X509Certificate2 Sender = Cert("mbp");
    private static readonly X509Certificate2 Other = Cert("other");
    private static readonly string OwnPin = new('b', 64);
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static X509Certificate2 Cert(string name)
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private sealed class World
    {
        public readonly List<string> Log = [];
        public readonly List<string> Ended = [];
        public Func<string, Task<SessionEnder.EndOutcome>>? Core;
        public readonly PeerEndServer Server;
        private int _nonce;

        public readonly Dictionary<string, PeerIdentity.Peer> Paired = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mbp"] = new(PeerIdentity.PinOf(Sender), "mbp"),
            ["other"] = new(PeerIdentity.PinOf(Other), "other"),
        };

        public World()
        {
            Server = new PeerEndServer(new PeerEndServer.Seams(
                m => Paired.GetValueOrDefault(m),
                () => OwnPin,
                () => Now,
                id =>
                {
                    Ended.Add(id);
                    return Core?.Invoke(id) ?? Task.FromResult(new SessionEnder.EndOutcome(PeerEndCodes.Ended, null, 2));
                },
                Log.Add));
        }

        public string NextNonce() => RelayCrypto.Base64Url(SHA256.HashData(BitConverter.GetBytes(++_nonce)).AsSpan(0, 16).ToArray());

        public JsonElement End(string route = "sid:s-1", X509Certificate2? by = null, int v = 1, int signedV = 1,
            long? expires = null, string? nonce = null, string? sentRoute = null, string? cert = null,
            string receiverPin = "", byte[]? message = null)
        {
            var f = new PeerEndContract.Fields(signedV, route, nonce ?? NextNonce(), expires ?? Now.ToUnixTimeSeconds() + 120);
            var signed = PeerIdentity.Sign(by ?? Sender, message ?? PeerEndContract.Message(receiverPin.Length > 0 ? receiverPin : OwnPin, f));
            return PeerEndWire.EncodeRequest(new PeerEndWire.EndRequest(
                v, sentRoute ?? route, f.Nonce, f.ExpiresAt,
                RelayCrypto.Base64Url(signed.Sig), cert ?? Convert.ToBase64String(signed.CertificateDer)));
        }
    }

    private static void Refused(PeerEndResult r, string code)
    {
        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
        Assert.Null(r.Stopped);
    }

    [Fact]
    public async Task A_good_end_from_a_paired_desk_ends_that_session_and_reports_its_teammates()
    {
        var w = new World();

        var r = await w.Server.HandleAsync("mbp", w.End("sid:s-1"));

        Assert.Equal(new PeerEndResult(true, PeerEndCodes.Ended, null, 2), r);
        Assert.Equal(["s-1"], w.Ended);
        Assert.Equal(["mbp ended stopped=2"], w.Log);
        Assert.Equal(1, w.Server.NoncesSeen);
    }

    [Fact]
    public async Task A_body_that_is_not_a_whole_request_is_a_bad_frame_and_spends_nothing()
    {
        var w = new World();

        Refused(await w.Server.HandleAsync("mbp", JsonDocument.Parse("{}").RootElement), PeerEndCodes.BadFrame);
        Refused(await w.Server.HandleAsync("mbp", w.End(cert: "not base64!")), PeerEndCodes.BadFrame);

        Assert.Empty(w.Ended);
        Assert.Equal(0, w.Server.NoncesSeen);
    }

    [Fact]
    public async Task A_version_this_desk_does_not_know_is_unsupported_before_its_signature_is_looked_at()
    {
        var w = new World();

        // Signed over v=1 but sent as v=2: were the signature checked first,
        // this would be bad_signature. The version decides.
        Refused(await w.Server.HandleAsync("mbp", w.End(v: 2)), PeerEndCodes.Unsupported);
        Assert.Empty(w.Ended);
    }

    public static TheoryData<string> Forgeries() =>
    [
        "wrong key for the machine",
        "unpaired machine",
        "another desk's pin",
        "launch-domain signature",
        "tampered route",
        "garbage signature",
        "short nonce",
    ];

    [Theory]
    [MemberData(nameof(Forgeries))]
    public async Task Every_forgery_is_a_bad_signature_and_ends_nothing(string forgery)
    {
        var w = new World();
        var f = new PeerEndContract.Fields(1, "sid:s-1", w.NextNonce(), Now.ToUnixTimeSeconds() + 120);

        var (machine, body) = forgery switch
        {
            "wrong key for the machine" => ("mbp", w.End(by: Other)),
            "unpaired machine" => ("stranger", w.End()),
            "another desk's pin" => ("mbp", w.End(receiverPin: new string('c', 64))),
            "launch-domain signature" => ("mbp", w.End(message: LaunchGate.PeerMessage(OwnPin, PeerEndContract.Body(f)))),
            "tampered route" => ("mbp", w.End(route: "sid:s-1", sentRoute: "sid:s-2")),
            "garbage signature" => ("mbp", Resigned(w.End(), "AAAA")),
            _ => ("mbp", w.End(nonce: "c2hvcnQ")),
        };

        Refused(await w.Server.HandleAsync(machine, body), PeerEndCodes.BadSignature);
        Assert.Empty(w.Ended);
        Assert.Equal(0, w.Server.NoncesSeen);
    }

    private static JsonElement Resigned(JsonElement body, string sig)
    {
        var r = PeerEndWire.ParseRequest(body)!;
        return PeerEndWire.EncodeRequest(r with { Sig = sig });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(LaunchGate.TtlSlackSeconds + 1)]
    public async Task An_expired_or_far_future_request_is_refused(long offset)
    {
        var w = new World();

        Refused(await w.Server.HandleAsync("mbp", w.End(expires: Now.ToUnixTimeSeconds() + offset)), PeerEndCodes.Expired);
        Assert.Empty(w.Ended);
    }

    [Fact]
    public async Task A_replayed_nonce_is_refused_even_when_the_first_was_answered()
    {
        var w = new World();
        var body = w.End();

        Assert.True((await w.Server.HandleAsync("mbp", body)).Ok);
        Refused(await w.Server.HandleAsync("mbp", body), PeerEndCodes.Replayed);
        Assert.Single(w.Ended);
    }

    [Theory]
    [InlineData("s-1")]
    [InlineData("sid")]
    [InlineData("sid:")]
    [InlineData("SID:s-1")]
    [InlineData("rc:s-1")]
    public async Task A_route_this_desk_did_not_hand_out_is_no_session_never_a_guess(string route)
    {
        var w = new World();

        Refused(await w.Server.HandleAsync("mbp", w.End(route)), PeerEndCodes.UnknownSession);
        Assert.Empty(w.Ended);
    }

    [Fact]
    public async Task A_muse_route_is_a_real_orb_with_no_process_and_says_so()
    {
        var w = new World();

        var r = await w.Server.HandleAsync("mbp", w.End("muse:main"));

        Refused(r, PeerEndCodes.NotEndable);
        Assert.Equal(SessionEnder.NotEndableWhy, r.Why);
        Assert.Empty(w.Ended);
    }

    [Theory]
    [InlineData(PeerEndCodes.UnknownSession, null)]
    [InlineData(PeerEndCodes.NotEndable, SessionEnder.NotEndableWhy)]
    [InlineData(PeerEndCodes.HostingDaemon, "It is hosting the background daemon and 3 background jobs, so ending it would stop them.")]
    [InlineData(PeerEndCodes.EndFailed, SessionEnder.StillRunningWhy)]
    public async Task The_cores_refusal_goes_back_with_its_sentence_and_the_log_carries_only_the_code(string code, string? why)
    {
        var w = new World { Core = _ => Task.FromResult(new SessionEnder.EndOutcome(code, why, 0)) };

        var r = await w.Server.HandleAsync("mbp", w.End("sid:secret-route"));

        Refused(r, code);
        Assert.Equal(why, r.Why);
        Assert.Equal([$"mbp {code}"], w.Log);
    }

    [Fact]
    public async Task A_core_that_throws_still_answers_end_failed()
    {
        var w = new World { Core = _ => throw new InvalidOperationException("no WMI") };

        var r = await w.Server.HandleAsync("mbp", w.End("sid:secret-route"));

        Refused(r, PeerEndCodes.EndFailed);
        Assert.Equal(PeerEndServer.EndFailedWhy, r.Why);
        Assert.Equal(["mbp end_failed threw=InvalidOperationException"], w.Log);
    }

    [Fact]
    public async Task No_log_line_ever_carries_a_route()
    {
        var w = new World();
        await w.Server.HandleAsync("mbp", w.End("sid:secret-route"));
        await w.Server.HandleAsync("mbp", w.End("rc:secret-route"));
        await w.Server.HandleAsync("mbp", w.End("sid:secret-route", by: Other));

        Assert.All(w.Log, line => Assert.DoesNotContain("secret-route", line));
    }

    // Proof 1 on real machines read "peer-end peer-end FAMILYGAMINGPC ended
    // stopped=0": the sink's tag and the server's own prefix both. Through
    // the real sink and MirrorLog's own line format, the tag appears once.
    [Fact]
    public async Task The_real_log_sink_writes_the_tag_once()
    {
        var w = new World();
        var heard = new List<(string What, string Detail)>();
        void Listen(string what, string detail) { lock (heard) heard.Add((what, detail)); }
        MirrorLog.Heard += Listen;
        try
        {
            var r = await w.Server.HandleAsync("mbp", w.End());
            foreach (var line in w.Log) PeerEndServer.Log(line);
            Assert.True(r.Ok);
        }
        finally
        {
            MirrorLog.Heard -= Listen;
        }

        var (what, detail) = Assert.Single(heard, h => h.What == PeerEndServer.Tag);
        Assert.Equal("mbp ended stopped=2", detail);
        var written = MirrorLog.Line(DateTime.UnixEpoch, what, detail);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(written, "peer-end"));
        Assert.EndsWith("peer-end mbp ended stopped=2", written);
    }

    [Fact]
    public void The_gate_refuses_a_certificate_it_cannot_load_and_an_empty_own_pin()
    {
        var f = new PeerEndContract.Fields(1, "sid:s", RelayCrypto.Base64Url(new byte[16]), 5);
        var signed = PeerIdentity.Sign(Sender, PeerEndContract.Message(OwnPin, f));
        var sig = RelayCrypto.Base64Url(signed.Sig);
        var pin = PeerIdentity.PinOf(Sender);

        Assert.True(PeerEndGate.Verify(pin, OwnPin, signed.CertificateDer, f, sig));
        Assert.False(PeerEndGate.Verify(pin, "", signed.CertificateDer, f, sig));
        Assert.False(PeerEndGate.Verify("", OwnPin, signed.CertificateDer, f, sig));

        // Bytes that hash to the paired pin but are no certificate.
        var junk = new byte[] { 1, 2, 3 };
        Assert.False(PeerEndGate.Verify(PeerIdentity.PinOfDer(junk), OwnPin, junk, f, sig));
    }

    [Theory]
    [InlineData("s-1", "s-1")]
    [InlineData("a:b", "a:b")]
    public void SessionIdOf_strips_exactly_the_route_prefix(string id, string expected) =>
        Assert.Equal(expected, PeerEndServer.SessionIdOf(RemoteMirrorServer.RouteFor(id)));
}
