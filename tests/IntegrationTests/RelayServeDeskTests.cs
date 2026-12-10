using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-363: relay-probe's `--serve-desk`, the stand-in desk QA and the mobile engineer pair a simulator or an emulator
/// with, run here against RelayStub over a real socket. It writes its QR to the file it was given; a phone pairs with
/// that QR exactly as relay-probe's answer-phone does and is allowed; the desk names `open_file`, rosters the one
/// session from the status file, sends the real transcript to a watch, and serves a file under its root to the phone's
/// own checks. The controls for "show and serve only": typing is untypeable and a launch is refused. ServeDesk.cs is
/// compiled in from tools/relay-probe; the relay client, the handler and the file serve are the shipped code.
/// </summary>
public class RelayServeDeskTests : IAsyncLifetime
{
    // Under the profile on both systems. ServeDesk judges with the shipped system-folder list, not a test one, and the
    // temp dir is inside a denied tree on both: /private/var on a Mac, ~\AppData on Windows (BrowseRules.SystemFolders).
    // A Windows root under %TEMP% made the control fetch forbidden_path on the win-x64 leg, correctly.
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "cb363-serve-desk-" + Guid.NewGuid().ToString("N"));
    private RelayStub _stub = null!;
    private ServeDesk? _desk;
    private ulong _counter = 1;

    public Task InitializeAsync()
    {
        _stub = new RelayStub();
        Directory.CreateDirectory(Path.Combine(_root, "proj"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try { if (_desk is not null) await _desk.DisposeAsync(); }
        finally { await _stub.DisposeAsync(); }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Parse_needs_the_three_inputs_and_fills_the_rest()
    {
        var relay = new Uri("https://relay.example");
        Assert.Null(ServeDesk.Parse(relay, ["--serve-desk", "--status", "s.txt", "--root", "/r"], out var error));
        Assert.Contains("--transcript", error);
        var o = ServeDesk.Parse(relay, ["--serve-desk", "--status", "/x/abc.txt", "--transcript", "t.jsonl", "--root", "/r", "--qr-out", "q.txt", "--name", "Desk", "--identity", "/id"], out _)!;
        Assert.Equal((relay, "/x/abc.txt", "t.jsonl", "/r", null, null, "Desk", "q.txt"), (o.Relay, o.StatusFile, o.Transcript, o.Root, o.Cwd, o.SessionId, o.Name, o.QrOut));
        Assert.Equal("/id", o.IdentityDir);
        var bare = ServeDesk.Parse(relay, ["--status", "a", "--transcript", "b", "--root", "c"], out _)!;
        Assert.Equal(OperatingSystem.IsWindows() ? "Stand-in PC" : "Stand-in Mac", bare.Name);
        Assert.Contains("relay-probe-serve-desk-", bare.IdentityDir);
    }

    [Theory]
    [InlineData("codex", "codex")]
    [InlineData("grok", "grok")]
    [InlineData("", "claude")]
    public void The_session_comes_from_the_hooks_file_with_the_runs_transcript_and_cwd(string cli, string rowCli)
    {
        var status = Path.Combine(_root, "abc-123.txt");
        File.WriteAllText(status, $$"""{"state":"waiting","cli":"{{cli}}","cwd":"/elsewhere","title":"Fix it","session_pid":1,"transcript_path":"/old.jsonl"}""");
        var o = new ServeDesk.Options(new Uri("https://r"), status, "/new.jsonl", _root, "/cwd", null, "D", null, _root);
        var (id, s) = ServeDesk.Session(o);
        Assert.Equal(("abc-123", "/new.jsonl", "/cwd", "abc-123"), (id, s.TranscriptPath, s.Cwd, s.SessionId));
        Assert.True(s.IsLocalCli);
        Assert.Equal(new RelaySession("abc-123", rowCli, "Fix it", "/cwd", "waiting", null, null), ServeDesk.Row(id, s));

        Assert.Equal("named", ServeDesk.Session(o with { SessionId = "named", Cwd = null }).Id);
        Assert.Equal("/elsewhere", ServeDesk.Session(o with { Cwd = null }).Status.Cwd);
        File.WriteAllText(status, "{}");
        Assert.Equal(new RelaySession("abc-123", "claude", "stand-in", "", "idle", null, null), ServeDesk.Row(id, ServeDesk.Session(o with { Cwd = null }).Status));
        // Every source the scan has that is not Codex or Grok reads as claude; the stand-in only ever builds those three.
        foreach (var other in Enum.GetValues<SessionSource>().Where(v => v is not (SessionSource.Codex or SessionSource.Grok)))
            Assert.Equal("claude", ServeDesk.Row(id, new SessionStatus { Source = other }).Cli);
        File.WriteAllText(status, "null");
        Assert.Equal(SessionSource.ClaudeCode, ServeDesk.Session(o).Status.Source);
    }

    private sealed record Phone(string Id, KeyPair IdKey, KeyPair KaKey);

    [Fact]
    public async Task A_phone_pairs_from_the_qr_file_and_watches_the_transcript_and_fetches_a_file_but_cannot_type_or_launch()
    {
        var proj = Path.Combine(_root, "proj");
        var pdf = Path.Combine(proj, "report.pdf");
        var bytes = RandomNumberGenerator.GetBytes(100_000);
        File.WriteAllBytes(pdf, bytes);
        var transcript = Path.Combine(_root, "t.jsonl");
        File.WriteAllText(transcript, JsonSerializer.Serialize(new
        {
            type = "assistant", uuid = "u1", timestamp = "2026-12-07T21:00:00Z",
            message = new { role = "assistant", content = new[] { new { type = "text", text = $"Here it is: [report](vscode://file{pdf})" } } },
        }) + "\n");
        var status = Path.Combine(_root, "sess-1.txt");
        File.WriteAllText(status, """{"state":"idle","cli":"claude","title":"Proof"}""");
        var qrFile = Path.Combine(_root, "qr.txt");
        var log = new List<string>();
        var options = new ServeDesk.Options(_stub.Base, status, transcript, Path.Combine(_root, "proj"), proj, null, "Stand-in", qrFile, Path.Combine(_root, "id"));
        _desk = new ServeDesk(options, new WebSocketRelayTransport(), l => { lock (log) log.Add(l); });

        await _desk.StartAsync(TimeSpan.FromSeconds(10));
        var qr = await _desk.OfferAsync();
        Assert.Equal(qr, File.ReadAllText(qrFile));
        Assert.StartsWith("orbweaver://pair?", qr);

        // ---- pair from the QR, as answer-phone does --------------------------------------------------------------
        var q = qr[(qr.IndexOf('?') + 1)..].Split('&').Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        var desktopId = q["d"];
        var phone = new Phone("ph_00000000000000e3", GenerateKeyPair(), GenerateKeyPair());
        var pairKey = PairKey(FromBase64Url(q["s"])!, q["o"], desktopId, phone.Id);
        var req = $"{{\"t\":\"pair.request\",\"phone_id\":\"{phone.Id}\",\"name\":\"Sim\",\"id_pub\":\"{Hex(phone.IdKey.Public)}\",\"ka_pub\":\"{Hex(phone.KaKey.Public)}\"}}";
        await _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "pr1", from = phone.Id, to = desktopId, ts = 0, @class = "pair", push = "none", ck = "",
            ct = Seal(pairKey, Nonce(PhoneToDesktop, 0, 0), Encoding.UTF8.GetBytes(req), Aad(phone.Id, desktopId, "pair")), offer = q["o"] }));
        Assert.Equal(phone.Id, (await _stub.NextT("link")).GetProperty("phone_id").GetString());
        lock (log) Assert.Contains(log, l => l.StartsWith($"pair request from {phone.Id}", StringComparison.Ordinal) && l.EndsWith(": allow sent=True", StringComparison.Ordinal));
        Assert.Single(_desk.Client.Phones);
        Assert.Equal("sess-1", _desk.SessionId);

        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!_desk.Client.IsOnline(phone.Id)) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }
        var basis = SessionBase(SharedSecret(phone.KaKey, _desk.Identity.Keys().Agreement.Public), desktopId, phone.Id);
        JsonElement OpenBody(JsonElement env)
        {
            var ct = env.GetProperty("ct").GetString()!;
            var plain = RelayCrypto.Open(EpochKey(basis, PeekNonce(ct)!.Value.Epoch), ct, Aad(desktopId, phone.Id, env.GetProperty("class").GetString()!), DesktopToPhone);
            Assert.NotNull(plain);
            return JsonDocument.Parse(Encoding.UTF8.GetString(plain!)).RootElement.Clone();
        }
        async Task<JsonElement> Next(Func<JsonElement, bool> match) =>
            OpenBody(await _stub.Next(e => e.TryGetProperty("v", out _) && e.GetProperty("class").GetString() != "pair" && match(OpenBody(e)), 15));
        Task Send(string id, string plaintext) => _stub.Send(JsonSerializer.Serialize(new { v = 2, id, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "",
            ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, _counter++), Encoding.UTF8.GetBytes(plaintext), Aad(phone.Id, desktopId, "action")) }));

        // ---- caps and roster -------------------------------------------------------------------------------------
        await _desk.Publish();
        // The roster goes on link and the caps on the next publish; the link drops an unchanged copy of either, so
        // both are collected from one stream rather than awaited in an order.
        JsonElement? caps = null, roster = null;
        while (caps is null || roster is null)
        {
            var body = await Next(b => b.GetProperty("t").GetString() is "caps" or "roster");
            if (body.GetProperty("t").GetString() == "caps") caps = body; else roster = body;
        }
        Assert.Contains("open_file", caps.Value.GetProperty("caps").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(ServeDesk.Caps, caps.Value.GetRawText());
        Assert.Equal("sess-1", roster.Value.GetProperty("sessions")[0].GetProperty("session_id").GetString());

        // ---- the real transcript, watched ----------------------------------------------------------------------
        await Send("01HZSERVEW1", """{"t":"watch","session_id":"sess-1"}""");
        await Next(b => b.GetRawText().Contains("Here it is", StringComparison.Ordinal));

        // ---- a file under the root, through the phone's checks ------------------------------------------------
        var transfer = new PhoneFileTransfer("sess-1", pdf);
        var step = PhoneFileTransfer.Step.BatchDone;
        var n = 0;
        while (step == PhoneFileTransfer.Step.BatchDone)
        {
            await Task.Delay(BrowseLimits.RateIntervalMs);
            var id = "01HZSERVE" + n++.ToString("D6");
            await Send(id, transfer.NextRequest());
            transfer.Sent(id);
            do step = transfer.Accept(await Next(b => b.TryGetProperty("ref", out var r) && r.GetString() == id));
            while (step == PhoneFileTransfer.Step.Continue);
        }
        Assert.True(step == PhoneFileTransfer.Step.Complete, $"{step}: {transfer.Code} {transfer.Why} {transfer.Failure}");
        Assert.Equal(bytes, transfer.Bytes);

        // ---- show and serve only -------------------------------------------------------------------------------
        await Send("01HZSERVEI1", """{"t":"input","session_id":"sess-1","text":"rm -rf ~"}""");
        Assert.Equal(RelayReplies.Untypeable, (await Next(b => b.TryGetProperty("ref", out var r) && r.GetString() == "01HZSERVEI1")).GetProperty("code").GetString());
        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf("01HZSERVEOUT", Path.Combine(Path.GetTempPath(), "x.pdf")));

        async Task<string> CodeOf(string id, string path)
        {
            await Task.Delay(BrowseLimits.RateIntervalMs);
            await Send(id, new CanonicalJson().Str("t", "file_request").Str("session_id", "sess-1").Str("path", path).Num("from_byte", 0).ToString());
            return (await Next(b => b.TryGetProperty("ref", out var r) && r.GetString() == id)).GetProperty("code").GetString()!;
        }
    }

    [Fact]
    public async Task Run_serves_until_quit_or_stop_and_pair_makes_a_fresh_offer()
    {
        var status = Path.Combine(_root, "s.txt");
        File.WriteAllText(status, "{}");
        var qrFile = Path.Combine(_root, "qr.txt");
        var log = new List<string>();
        var options = new ServeDesk.Options(_stub.Base, status, Path.Combine(_root, "none.jsonl"), _root, null, null, "D", qrFile, Path.Combine(_root, "id"));
        _desk = new ServeDesk(options, new WebSocketRelayTransport(), l => { lock (log) log.Add(l); });
        Assert.Equal(0, await _desk.RunAsync(new StringReader("pair\nquit\n"), CancellationToken.None));
        lock (log)
        {
            Assert.Equal(2, log.Count(l => l.StartsWith("QR ", StringComparison.Ordinal)));
            Assert.Contains(log, l => l.Contains("transcript MISSING", StringComparison.Ordinal));
        }
        Assert.StartsWith("orbweaver://pair?", File.ReadAllText(qrFile));

        // No stdin at all (a background run): EOF is not quit, so it serves until stopped.
        using var stop = new CancellationTokenSource();
        var run = _desk.RunAsync(new StringReader(""), stop.Token);
        await Task.Delay(1500);
        Assert.False(run.IsCompleted);
        stop.Cancel();
        Assert.Equal(0, await run);
    }

    [Fact]
    public async Task Nothing_it_is_given_can_type_read_a_pane_or_launch()
    {
        var s = new SessionStatus { SessionId = "x", Cwd = _root };
        Assert.Equal(TerminalTyping.Route.None, ServeDesk.NoTyping.Route(s));
        Assert.Null(await ServeDesk.NoTyping.Read(s));
        Assert.False(await ServeDesk.NoTyping.Type(s, "ls"));
        await ServeDesk.NoTyping.Delay(TimeSpan.Zero);
        Assert.Null(ServeDesk.NoTyping.PaneHolds);
        var l = ServeDesk.NoLaunch;
        Assert.Equal((OperatingSystem.IsWindows(), null, false, "", (null, null), null),
            (l.IsWindows, l.Locate("claude"), l.DirectoryExists(_root), l.Shell(), l.PlaceMac(_root, "claude"), l.StartWindows(new System.Diagnostics.ProcessStartInfo("cmd"))));
        var seams = ServeDesk.Seams(new ServeDesk.Options(new Uri("https://r"), "s", "t", _root, null, null, "D", null, _root), new BrowseFileSystem(), _ => { });
        Assert.Same(ServeDesk.NoLaunch, seams.Launch);
        Assert.Equal([Path.GetFullPath(_root)], seams.Browse!.Settings().Roots);
    }

    [Fact]
    public async Task A_relay_that_never_answers_times_out_naming_the_error_and_an_offer_without_qr_out_only_logs()
    {
        var status = Path.Combine(_root, "s.txt");
        File.WriteAllText(status, "{}");
        var dead = new ServeDesk(new ServeDesk.Options(new Uri("http://127.0.0.1:1"), status, "t", _root, null, null, "D", null, Path.Combine(_root, "dead")),
            new WebSocketRelayTransport(), _ => { }, new BrowseFileSystem());
        try { await Assert.ThrowsAsync<TimeoutException>(() => dead.StartAsync(TimeSpan.FromMilliseconds(300))); }
        finally { await dead.DisposeAsync(); }

        var log = new List<string>();
        _desk = new ServeDesk(new ServeDesk.Options(_stub.Base, status, "t", _root, null, null, "D", null, Path.Combine(_root, "id")),
            new WebSocketRelayTransport(), l => { lock (log) log.Add(l); });
        await _desk.StartAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("orbweaver://pair?", await _desk.OfferAsync());
        lock (log) Assert.DoesNotContain(log, l => l.Contains("written to", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root, "qr.txt")));

        // A stop that lands while it is reading stdin ends the run as cleanly as `quit`.
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Equal(0, await _desk.RunAsync(new StringReader("pair\n"), stopped.Token));
    }
}
