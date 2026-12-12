using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-437: the asking side of `end`. A reply is believed only from the machine
// asked, every failure is a value, nothing is sent unsigned, and what the
// client signs is exactly what the far desk's gate accepts.
public class PeerLaunchClientEndTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly X509Certificate2 Cert = MakeCert();
    private static readonly string Receiver = new('a', 64);
    private static readonly string Nonce = RelayCrypto.Base64Url(new byte[16]);

    private static X509Certificate2 MakeCert()
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest("CN=mbp", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private sealed class Rig
    {
        public readonly List<(string Machine, PeerProtocol.PeerMessage Message)> Sent = [];
        public readonly List<PeerEndContract.Fields> Signed = [];
        public bool SendResult = true;
        public Func<PeerEndContract.Fields, Task<(string, string)?>>? Sign =
            _ => Task.FromResult<(string, string)?>(("SIG", "CERT"));
        public Action<string, PeerProtocol.PeerMessage>? OnSend;
        public readonly PeerLaunchClient Client;

        public Rig(TimeSpan? wait = null, bool signer = true)
        {
            Client = new PeerLaunchClient(new PeerLaunchClient.Seams(
                (m, msg) => { Sent.Add((m, msg)); OnSend?.Invoke(m, msg); return Task.FromResult(SendResult); },
                () => [new PeerMachine("mini", true)],
                (_, _) => Task.FromResult<(string, string)?>(null),
                () => Now)
            {
                EndWait = wait ?? TimeSpan.FromSeconds(10),
                NewNonce = () => Nonce,
                EndSign = signer ? (_, f) => { Signed.Add(f); return Sign!(f); } : null,
            });
        }

        public void Reply(string from, string type, JsonElement body) =>
            Client.OnReply(from, PeerProtocol.Message(type, Sent[^1].Message.Id, body: body));
    }

    [Fact]
    public async Task An_end_is_signed_sent_to_the_machine_and_answered_by_it()
    {
        var rig = new Rig();
        rig.OnSend = (_, _) => rig.Reply("mini", PeerProtocol.EndResult,
            PeerEndWire.EncodeResult(new PeerEndResult(true, PeerEndCodes.Ended, null, 2)));

        var r = await rig.Client.EndAsync("mini", "sid:s-1", CancellationToken.None);

        Assert.Equal(new PeerEndResult(true, PeerEndCodes.Ended, null, 2), r);
        var (machine, message) = Assert.Single(rig.Sent);
        Assert.Equal("mini", machine);
        Assert.Equal(PeerProtocol.End, message.Type);
        var sent = PeerEndWire.ParseRequest(message.Body!.Value)!;
        Assert.Equal(new PeerEndWire.EndRequest(1, "sid:s-1", Nonce, Now.ToUnixTimeSeconds() + 120, "SIG", "CERT"), sent);
        Assert.Equal(sent.Fields, Assert.Single(rig.Signed));
    }

    [Fact]
    public async Task A_far_refusal_comes_back_with_its_sentence()
    {
        var rig = new Rig();
        rig.OnSend = (_, _) => rig.Reply("mini", PeerProtocol.EndResult,
            PeerEndWire.EncodeResult(PeerEndResult.Fail(PeerEndCodes.HostingDaemon, "busy")));

        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.HostingDaemon, "busy"),
            await rig.Client.EndAsync("mini", "sid:s-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_reply_from_another_machine_is_not_believed()
    {
        var rig = new Rig(wait: TimeSpan.FromMilliseconds(100));
        rig.OnSend = (_, _) => rig.Reply("pc", PeerProtocol.EndResult,
            PeerEndWire.EncodeResult(new PeerEndResult(true, PeerEndCodes.Ended)));

        Assert.Equal(PeerEndCodes.NoAnswer, (await rig.Client.EndAsync("mini", "sid:s-1", CancellationToken.None)).Code);
    }

    [Fact]
    public async Task Silence_from_an_older_far_desk_is_no_answer()
    {
        var rig = new Rig(wait: TimeSpan.FromMilliseconds(50));

        var r = await rig.Client.EndAsync("mini", "sid:s-1", CancellationToken.None);

        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.NoAnswer), r);
    }

    [Fact]
    public async Task A_reply_of_the_wrong_type_or_an_unbelievable_body_is_no_answer()
    {
        var wrongType = new Rig(wait: TimeSpan.FromMilliseconds(100));
        wrongType.OnSend = (_, _) => wrongType.Reply("mini", PeerProtocol.LaunchResult,
            PeerEndWire.EncodeResult(new PeerEndResult(true, PeerEndCodes.Ended)));
        Assert.Equal(PeerEndCodes.NoAnswer, (await wrongType.Client.EndAsync("mini", "sid:s", CancellationToken.None)).Code);

        var junk = new Rig();
        junk.OnSend = (_, _) => junk.Reply("mini", PeerProtocol.EndResult,
            JsonDocument.Parse("""{"ok":false,"code":"made_up"}""").RootElement.Clone());
        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.NoAnswer, "unreadable reply"),
            await junk.Client.EndAsync("mini", "sid:s", CancellationToken.None));

        var bodiless = new Rig();
        bodiless.OnSend = (_, _) => bodiless.Client.OnReply("mini",
            PeerProtocol.Message(PeerProtocol.EndResult, bodiless.Sent[^1].Message.Id));
        Assert.Equal(PeerEndCodes.NoAnswer, (await bodiless.Client.EndAsync("mini", "sid:s", CancellationToken.None)).Code);
    }

    [Fact]
    public async Task A_link_that_drops_under_the_request_is_link_lost_and_so_is_one_that_cannot_send()
    {
        var dropped = new Rig();
        dropped.OnSend = (m, _) => dropped.Client.OnDisconnected(m);
        Assert.Equal(PeerEndCodes.LinkLost, (await dropped.Client.EndAsync("mini", "sid:s", CancellationToken.None)).Code);

        var unsent = new Rig { SendResult = false };
        Assert.Equal(PeerEndCodes.LinkLost, (await unsent.Client.EndAsync("mini", "sid:s", CancellationToken.None)).Code);
    }

    [Fact]
    public async Task A_desk_that_cannot_sign_sends_nothing()
    {
        var noSigner = new Rig(signer: false);
        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.CannotSign, "no pairing for that machine"),
            await noSigner.Client.EndAsync("mini", "sid:s", CancellationToken.None));
        Assert.Empty(noSigner.Sent);

        var noPairing = new Rig { Sign = _ => Task.FromResult<(string, string)?>(null) };
        Assert.Equal(PeerEndCodes.CannotSign, (await noPairing.Client.EndAsync("mini", "sid:s", CancellationToken.None)).Code);
        Assert.Empty(noPairing.Sent);

        var throwing = new Rig { Sign = _ => throw new TimeoutException() };
        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.CannotSign, nameof(TimeoutException)),
            await throwing.Client.EndAsync("mini", "sid:s", CancellationToken.None));
        Assert.Empty(throwing.Sent);
    }

    [Fact]
    public async Task A_cancellation_while_signing_propagates_rather_than_reading_as_a_refusal()
    {
        using var cts = new CancellationTokenSource();
        var rig = new Rig { Sign = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Client.EndAsync("mini", "sid:s", cts.Token));
    }

    // ---- the real signer ---------------------------------------------------------------

    private static Task<PeerIdentity.Signature> Sign(byte[] m) => Task.FromResult(PeerIdentity.Sign(Cert, m));

    [Fact]
    public async Task The_far_desks_gate_accepts_what_the_signer_signed_and_nothing_else()
    {
        var signer = PeerLaunchClient.EndSignerFor(m => m == "mini" ? Receiver : null, Sign);
        var f = new PeerEndContract.Fields(1, "sid:s-1", Nonce, 1_800_000_120);

        var (sig, cert) = (await signer("mini", f))!.Value;
        var der = Convert.FromBase64String(cert);
        var pin = PeerIdentity.PinOf(Cert);

        Assert.True(PeerEndGate.Verify(pin, Receiver, der, f, sig));
        Assert.False(PeerEndGate.Verify(pin, new string('b', 64), der, f, sig));         // another desk
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f with { Route = "sid:s-2" }, sig));
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f with { V = 2 }, sig));
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f with { ExpiresAt = 1 }, sig));
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f with { Nonce = RelayCrypto.Base64Url(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }) }, sig));
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f, ""));

        // Domain separation: the same bytes signed as a trust answer or a launch never verify as an end.
        var asTrust = PeerIdentity.Sign(Cert, [.. System.Text.Encoding.UTF8.GetBytes(PeerTrustAnswer.Domain),
            .. System.Text.Encoding.UTF8.GetBytes(Receiver), .. System.Text.Encoding.UTF8.GetBytes(PeerEndContract.Body(f))]);
        Assert.False(PeerEndGate.Verify(pin, Receiver, der, f, RelayCrypto.Base64Url(asTrust.Sig)));
    }

    [Fact]
    public async Task A_machine_with_no_pairing_cannot_be_signed_for()
    {
        var f = new PeerEndContract.Fields(1, "sid:s", Nonce, 5);
        Assert.Null(await PeerLaunchClient.EndSignerFor(_ => null, Sign)("x", f));
        Assert.Null(await PeerLaunchClient.EndSignerFor(_ => "", Sign)("x", f));
    }
}
