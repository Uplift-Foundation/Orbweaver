using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-397: the far desk's trust question and the signed answer to it, in the
/// order PeerLaunchServer documents. The pane is a fake: no terminal starts.
/// </summary>
public class PeerLaunchServerTrustTests
{
    private const string Folder = TrustScreens.Folder;
    private static readonly X509Certificate2 Sender = Cert("mbp");
    private static readonly X509Certificate2 Other = Cert("other");
    private static readonly string OwnPin = new('b', 64);

    private static X509Certificate2 Cert(string name)
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private static readonly string OnNo = TrustScreens.OnNo;
    private static readonly string OnYes = TrustScreens.OnYes;
    private const string Idle = "$ ";

    private sealed class World
    {
        public readonly LaunchRunnerTests.Desk Desk = new() { TrustOn = true };
        public string Screen = OnNo;
        public bool Enabled = true;
        public Action? OnNow;
        public readonly List<string> Log = [];
        // Raised from the log sink once the expiry line is out, the last thing the server does.
        public readonly TaskCompletionSource Expired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Dictionary<string, PeerIdentity.Peer> Paired = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mbp"] = new(PeerIdentity.PinOf(Sender), "mbp"),
            ["other"] = new(PeerIdentity.PinOf(Other), "other"),
        };
        public TaskCompletionSource Expiry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly PeerLaunchServer Server;
        private int _nonce;

        public World()
        {
            Desk.Screen = _ => Screen;
            Desk.OnPress = key => { if (key == "Down") Screen = OnYes; };
            Server = new PeerLaunchServer(new PeerLaunchServer.Seams(
                () => Enabled,
                m => Paired.GetValueOrDefault(m),
                () => OwnPin,
                () => Desk.Sessions,
                Desk.Launch(),
                Desk.Accounts(),
                () => { var hook = OnNow; OnNow = null; hook?.Invoke(); return Desk.Now; },
                Desk.Delay,
                line =>
                {
                    Log.Add(line);
                    if (line.Contains("trust_expired")) Expired.TrySetResult();
                })
            { TrustDelay = _ => Expiry.Task });
        }

        public string NextNonce() => RelayCrypto.Base64Url(SHA256.HashData(BitConverter.GetBytes(++_nonce)).AsSpan(0, 16).ToArray());

        public JsonElement Launch(bool canTrust = true, string? nonce = null, X509Certificate2? by = null)
        {
            var f = new LaunchFields(Folder, "claude", "", "", "", "", nonce ?? NextNonce(), Desk.Now.ToUnixTimeSeconds() + 120, "default");
            var signed = PeerTestIdentity.Sign(by ?? Sender, LaunchGate.PeerMessage(OwnPin, LaunchGate.Body(f)));
            return PeerLaunchWire.EncodeLaunch(new PeerLaunchWire.LaunchRequest(
                f.Cwd, f.Cli, f.Persona, f.Model, f.Account, f.ParentSessionId, f.FirstMessage, f.Nonce, f.ExpiresAt,
                RelayCrypto.Base64Url(signed.Sig), Convert.ToBase64String(signed.CertificateDer), canTrust));
        }

        public async Task<(PeerLaunchResult Result, string LaunchNonce)> Ask(string machine = "mbp")
        {
            var nonce = NextNonce();
            return (await Server.HandleAsync(machine, Launch(nonce: nonce)), nonce);
        }

        public JsonElement Answer(PeerLaunchTrust trust, string launchNonce, string answer = "trust", X509Certificate2? by = null,
            string? sentAnswer = null, long? expires = null, string? nonce = null, string? cert = null, string? token = null)
        {
            nonce ??= NextNonce();
            var exp = expires ?? Desk.Now.ToUnixTimeSeconds() + 120;
            var fields = new PeerTrustAnswer.Fields(trust.Token, answer, Folder, "claude", "default", launchNonce, nonce, exp);
            var signed = PeerTestIdentity.Sign(by ?? Sender, PeerTrustAnswer.Message(OwnPin, PeerTrustAnswer.Body(fields)));
            return PeerLaunchWire.EncodeTrust(new PeerLaunchWire.TrustRequest(
                token ?? trust.Token, sentAnswer ?? answer, nonce, exp,
                RelayCrypto.Base64Url(signed.Sig), cert ?? Convert.ToBase64String(signed.CertificateDer)));
        }
    }

    private static void Refused(PeerLaunchResult r, string code)
    {
        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
        Assert.Null(r.SessionId);
    }

    [Fact]
    public async Task A_launch_that_can_show_the_question_gets_trust_needed_with_a_token_and_holds_one_record()
    {
        var w = new World();
        var (r, _) = await w.Ask();

        Refused(r, PeerLaunchCodes.TrustNeeded);
        Assert.Equal("claude", r.Trust!.Cli);
        Assert.Equal(Folder, r.Trust.Cwd);
        Assert.Equal(w.Desk.Now.ToUnixTimeSeconds() + 120, r.Trust.ExpiresAt);
        Assert.Equal(22, r.Trust.Token.Length);
        Assert.False(r.Trust.Hooks);
        Assert.Equal(1, w.Server.PendingCount);
        Assert.Contains($"peer-launch mbp trust_needed pane=%1", w.Log);
        Assert.Contains("peer-launch mbp request cli=claude account=default resume=no", w.Log);
        Assert.DoesNotContain(w.Log, l => l.Contains("proj"));
        Assert.Empty(w.Desk.Presses);
    }

    [Fact]
    public async Task A_launch_that_cannot_show_it_is_told_to_update_and_the_pane_is_closed_at_once()
    {
        var w = new World();
        var r = await w.Server.HandleAsync("mbp", w.Launch(canTrust: false));

        Refused(r, RelayReplies.LaunchFailed);
        Assert.Equal("Claude Code is asking whether to trust that folder. Update this machine to answer from here.", r.Why);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Equal(0, w.Server.PendingCount);
    }

    [Fact]
    public async Task Trust_presses_down_then_enter_and_names_the_session_that_checks_in()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        var polls = 0;
        w.Desk.OnDelay = () => { if (++polls == 1) w.Desk.Sessions = [("new", LaunchRunnerTests.Status(cwd: Folder))]; };

        var r = await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce));

        Assert.Equal(new PeerLaunchResult(true, PeerLaunchCodes.Launched, "new", null), r);
        Assert.Equal(["Down", "Enter"], w.Desk.Presses);
        Assert.Equal(0, w.Server.PendingCount);
        Assert.Empty(w.Desk.Closed);
    }

    [Fact]
    public async Task Cancel_closes_the_pane_only_while_it_still_shows_the_prompt()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, "cancel")), PeerLaunchCodes.TrustCancelled);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Empty(w.Desk.Presses);

        // Somebody answered it at that desk: the screen is theirs now.
        var (again, nonce2) = await w.Ask();
        w.Screen = Idle;
        w.Desk.Closed.Clear();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(again.Trust!, nonce2, "cancel")), PeerLaunchCodes.TrustCancelled);
        Assert.Empty(w.Desk.Closed);
    }

    [Fact]
    public async Task A_trust_answer_that_cannot_be_applied_arrives_as_launch_failed_with_why()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        w.Screen = Idle;
        var r = await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce));
        Refused(r, RelayReplies.LaunchFailed);
        Assert.Equal("The trust question was no longer on screen.", r.Why);
        Assert.Empty(w.Desk.Presses);
        // CB-525: the why is in the log with the code, and the folder is not.
        Assert.Contains("peer-launch mbp launch_failed why=\"The trust question was no longer on screen.\"", w.Log);
        Assert.DoesNotContain(w.Log, l => l.Contains(Folder));
    }

    [Fact]
    public async Task Every_check_has_its_own_code_in_order()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        var trust = asked.Trust!;

        // Whole frame.
        Refused(await w.Server.HandleTrustAsync("mbp", JsonDocument.Parse("42").RootElement), RelayReplies.BadFrame);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, sentAnswer: "maybe")), RelayReplies.BadFrame);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, cert: "not base64!")), RelayReplies.BadFrame);

        // A token this machine does not own: a second paired machine with a valid signature of its own.
        Refused(await w.Server.HandleTrustAsync("other", w.Answer(trust, nonce, by: Other)), PeerLaunchCodes.TrustGone);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, token: "nope")), PeerLaunchCodes.TrustGone);

        // The signature binds the answer: flipping it, signing as somebody else, or a stranger's certificate.
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, "cancel", sentAnswer: "trust")), RelayReplies.BadSignature);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, by: Other)), RelayReplies.BadSignature);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, "wrong-launch-nonce")), RelayReplies.BadSignature);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, nonce: "short")), RelayReplies.BadSignature);

        // Expiry, with the gate's own rule.
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, expires: w.Desk.Now.ToUnixTimeSeconds() - 1)), RelayReplies.Expired);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce, expires: w.Desk.Now.ToUnixTimeSeconds() + 100000)), RelayReplies.Expired);

        // None of those took the record.
        Assert.Equal(1, w.Server.PendingCount);
        Assert.Empty(w.Desk.Presses);

        w.Enabled = false;
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(trust, nonce)), PeerLaunchCodes.PeerLaunchOff);
    }

    [Fact]
    public async Task A_spent_nonce_is_replayed_and_a_taken_record_is_gone()
    {
        var w = new World();
        var (first, n1) = await w.Ask();
        var spent = w.NextNonce();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(first.Trust!, n1, "cancel", nonce: spent)), PeerLaunchCodes.TrustCancelled);

        // Single use: the same answer again finds no question.
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(first.Trust!, n1, "cancel", nonce: spent)), PeerLaunchCodes.TrustGone);

        // A new question, answered with the nonce that was already spent.
        var (second, n2) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(second.Trust!, n2, "cancel", nonce: spent)), RelayReplies.Replayed);
        Assert.Equal(1, w.Server.PendingCount);
    }

    [Fact]
    public async Task A_second_launch_from_the_same_machine_closes_the_older_question()
    {
        var w = new World();
        var (first, _) = await w.Ask();
        var (second, _) = await w.Ask();

        Assert.NotEqual(first.Trust!.Token, second.Trust!.Token);
        Assert.Equal(1, w.Server.PendingCount);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Contains("peer-launch mbp trust_replaced pane=%1", w.Log);
    }

    [Fact]
    public async Task Expiry_closes_the_pane_under_the_guard_and_the_answer_is_then_gone()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();

        w.Expiry.SetResult();
        // The record leaves _pending before the pane is closed and the line logged,
        // so wait for the line itself, not for the count.
        await w.Expired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, w.Server.PendingCount);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Contains("peer-launch mbp trust_expired pane=%1", w.Log);
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce)), PeerLaunchCodes.TrustGone);
    }

    // The timer firing after an answer took the record leaves the pane alone.
    [Fact]
    public async Task An_expiry_after_an_answer_does_nothing()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, "cancel"));
        w.Desk.Closed.Clear();

        w.Expiry.SetResult();
        await Task.Delay(50);
        Assert.Empty(w.Desk.Closed);
    }

    [Fact]
    public async Task A_dropped_link_closes_that_machines_question_and_nobody_elses()
    {
        var w = new World();
        await w.Ask();

        await w.Server.OnDisconnectedAsync("other");
        Assert.Equal(1, w.Server.PendingCount);
        Assert.Empty(w.Desk.Closed);

        await w.Server.OnDisconnectedAsync("mbp");
        Assert.Equal(0, w.Server.PendingCount);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Contains("peer-launch mbp trust_dropped pane=%1", w.Log);
    }

    [Fact]
    public async Task Without_a_trust_delay_the_runners_own_delay_times_the_question()
    {
        var w = new World();
        var server = new PeerLaunchServer(new PeerLaunchServer.Seams(
            () => true, m => w.Paired.GetValueOrDefault(m), () => OwnPin, () => w.Desk.Sessions,
            w.Desk.Launch(), w.Desk.Accounts(), () => w.Desk.Now, w.Desk.Delay, w.Log.Add));
        var r = await server.HandleAsync("mbp", w.Launch());
        Assert.Equal(PeerLaunchCodes.TrustNeeded, r.Code);
        // The default delay completes at once, so the question was expired and closed straight away.
        SpinWait.SpinUntil(() => server.PendingCount == 0, TimeSpan.FromSeconds(5));
        Assert.Equal(0, server.PendingCount);
    }

    // Display only: the hooks warning on the far screen rides in the question and is not signed.
    [Fact]
    public async Task The_hooks_warning_rides_in_the_question_and_is_not_part_of_the_signature()
    {
        var w = new World { Screen = TrustScreens.HooksOnNo };
        var f = new LaunchFields(TrustScreens.HooksFolder, "claude", "", "", "", "", w.NextNonce(), w.Desk.Now.ToUnixTimeSeconds() + 120, "default");
        var signed = PeerTestIdentity.Sign(Sender, LaunchGate.PeerMessage(OwnPin, LaunchGate.Body(f)));
        var body = PeerLaunchWire.EncodeLaunch(new PeerLaunchWire.LaunchRequest(f.Cwd, f.Cli, "", "", f.Account, "", "", f.Nonce, f.ExpiresAt,
            RelayCrypto.Base64Url(signed.Sig), Convert.ToBase64String(signed.CertificateDer), true));

        var r = await w.Server.HandleAsync("mbp", body);

        Assert.Equal(PeerLaunchCodes.TrustNeeded, r.Code);
        Assert.True(r.Trust!.Hooks);
        Assert.True(PeerLaunchWire.ParseResult(PeerLaunchWire.EncodeResult(r))!.Trust!.Hooks);
        Assert.DoesNotContain("hooks", PeerTrustAnswer.Body(new PeerTrustAnswer.Fields("t", "trust", "/w", "claude", "default", "n", "m", 1)));
    }

    // The machine is no longer paired when its answer arrives: no pin to believe, so the signature
    // is refused. And an expiry further out than the gate's slack is refused as expired.
    [Fact]
    public async Task An_unpaired_machine_and_an_expiry_beyond_the_slack_are_refused()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();

        w.Paired.Remove("mbp");
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce)), RelayReplies.BadSignature);
        Assert.Equal(1, w.Server.PendingCount);

        w.Paired["mbp"] = new(PeerIdentity.PinOf(Sender), "mbp");
        var tooFar = w.Desk.Now.ToUnixTimeSeconds() + LaunchGate.TtlSlackSeconds + 1;
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, expires: tooFar)), RelayReplies.Expired);
        var atTheEdge = w.Desk.Now.ToUnixTimeSeconds() + LaunchGate.TtlSlackSeconds;
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, "cancel", expires: atTheEdge)), PeerLaunchCodes.TrustCancelled);
    }

    // ---- the signature, one failure per case --------------------------------------------
    // Each is refused as bad_signature and touches nothing: the question is still held, no key
    // was pressed and no pane was closed. The ordered test above keeps its own copy.

    private static void NothingTouched(World w)
    {
        Assert.Equal(1, w.Server.PendingCount);
        Assert.Empty(w.Desk.Presses);
        Assert.Empty(w.Desk.Closed);
    }

    [Theory]
    [InlineData("trust", "cancel")]
    [InlineData("cancel", "trust")]
    public async Task A_flipped_answer_is_bad_signature_and_touches_nothing(string signed, string sent)
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, signed, sentAnswer: sent)), RelayReplies.BadSignature);
        NothingTouched(w);
    }

    [Fact]
    public async Task Another_paired_peers_signature_is_bad_signature_and_touches_nothing()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, by: Other)), RelayReplies.BadSignature);
        NothingTouched(w);
    }

    [Fact]
    public async Task The_wrong_launch_nonce_is_bad_signature_and_touches_nothing()
    {
        var w = new World();
        var (asked, _) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, "not-the-launch-nonce")), RelayReplies.BadSignature);
        NothingTouched(w);
    }

    [Fact]
    public async Task A_short_nonce_is_bad_signature_and_touches_nothing()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, nonce: "short")), RelayReplies.BadSignature);
        NothingTouched(w);
    }

    [Fact]
    public async Task A_signature_for_a_different_token_is_bad_signature_and_touches_nothing()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        var other = asked.Trust! with { Token = "SOME-OTHER-TOKEN" };
        Refused(await w.Server.HandleTrustAsync("mbp", w.Answer(other, nonce, token: asked.Trust!.Token)), RelayReplies.BadSignature);
        NothingTouched(w);
    }

    // The record is taken by something else between the lookup and the take (a dropped link here):
    // the answer finds nothing, and nothing is pressed or closed a second time.
    [Fact]
    public async Task A_record_taken_between_the_lookup_and_the_take_is_gone_and_acted_on_once()
    {
        var w = new World();
        var (asked, nonce) = await w.Ask();
        var answer = w.Answer(asked.Trust!, nonce);
        w.OnNow = () => w.Server.OnDisconnectedAsync("mbp").GetAwaiter().GetResult();

        Refused(await w.Server.HandleTrustAsync("mbp", answer), PeerLaunchCodes.TrustGone);

        Assert.Equal(0, w.Server.PendingCount);
        Assert.Equal(["%1"], w.Desk.Closed);
        Assert.Empty(w.Desk.Presses);
    }

    // ---- CB-516: the imports question over the same exchange -----------------------------

    private static string ImportsNo => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ScreenReadFixtures", "tmux-claude-importdialog.txt"));
    private static string ImportsYes => ImportsNo
        .Replace("❯ No, disable external imports", "  No, disable external imports")
        .Replace("  Yes, allow external imports", "❯ Yes, allow external imports");

    private static World Importing()
    {
        var w = new World { Screen = ImportsNo };
        w.Desk.OnPress = key =>
        {
            if (key == "Down") w.Screen = ImportsYes;
            if (key == "Up") w.Screen = ImportsNo;
        };
        return w;
    }

    [Fact]
    public async Task The_imports_question_reaches_the_requester_and_yes_presses_the_keys_and_launches()
    {
        var w = Importing();
        var (asked, nonce) = await w.Ask();

        Refused(asked, PeerLaunchCodes.TrustNeeded);
        Assert.Equal(TrustPrompt.ImportsDialogName, asked.Trust!.Dialog);
        Assert.Empty(w.Desk.Presses);

        // The question survives the wire as the requester reads it.
        var wire = PeerLaunchWire.ParseResult(PeerLaunchWire.EncodeResult(asked))!;
        Assert.Equal(TrustPrompt.ImportsDialogName, wire.Trust!.Dialog);

        var polls = 0;
        w.Desk.OnDelay = () => { if (++polls == 1) w.Desk.Sessions = [("new", LaunchRunnerTests.Status(cwd: Folder))]; };
        var r = await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce));

        Assert.Equal(new PeerLaunchResult(true, PeerLaunchCodes.Launched, "new", null), r);
        Assert.Equal(["Down", "Enter"], w.Desk.Presses);
        Assert.Empty(w.Desk.Closed);
    }

    [Fact]
    public async Task Declining_the_imports_question_presses_no_and_the_session_starts_without_them()
    {
        var w = Importing();
        var (asked, nonce) = await w.Ask();
        var polls = 0;
        w.Desk.OnDelay = () => { if (++polls == 1) w.Desk.Sessions = [("new", LaunchRunnerTests.Status(cwd: Folder))]; };

        var r = await w.Server.HandleTrustAsync("mbp", w.Answer(asked.Trust!, nonce, "cancel"));

        Assert.Equal(new PeerLaunchResult(true, PeerLaunchCodes.Launched, "new", null), r);
        Assert.Equal(["Enter"], w.Desk.Presses);
        Assert.Empty(w.Desk.Closed);
    }

    // The negative control: no dialog on the pane, no question relayed.
    [Fact]
    public async Task With_no_dialog_on_the_pane_no_question_is_relayed()
    {
        var w = new World { Screen = Idle };
        var (r, _) = await w.Ask();
        Assert.Equal(RelayReplies.NoSession, r.Code);
        Assert.Null(r.Trust);
        Assert.Equal(0, w.Server.PendingCount);
    }
}
