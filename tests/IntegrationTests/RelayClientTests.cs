using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-314: RelayClient over real loopback — a real HttpClient registering
/// against RelayStub, a real ClientWebSocket speaking hello, presence, roster
/// and delta, and every way a connection ends: the relay drops it, closes it,
/// goes silent, sends a frame too big, refuses the token or the version.
/// Every wait has a deadline that bounds a failure, never a pass.
/// </summary>
public class RelayClientTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-relay-client-" + Guid.NewGuid());
    private RelayStub _stub = null!;
    private RelayClient? _client;

    private sealed class MemoryStore : IRelaySecretStore
    {
        private readonly Dictionary<string, byte[]> _items = new();
        public string? Protect(string name, byte[] secret) { lock (_items) _items[name] = secret; return "mem:" + name; }
        public byte[]? Unprotect(string reference) { lock (_items) return _items.TryGetValue(reference[4..], out var v) ? v : null; }
        public void Forget(string reference) { }
    }

    private readonly MemoryStore _store = new();

    public Task InitializeAsync()
    {
        _stub = new RelayStub();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try { if (_client is not null) await StopBounded(_client); }   // bounded: a hang here names itself (CB-337)
        finally
        {
            _client?.Dispose();
            await _stub.DisposeAsync();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal static Task StopBounded(RelayClient client) =>
        RelayStub.Bounded("RelayClient.StopAsync", TimeSpan.FromSeconds(10), ct => client.StopAsync().WaitAsync(ct));

    private RelayIdentity Identity() => new(_dir, _store);

    private RelayClient Client(RelayIdentity identity, TimeSpan? ping = null, TimeSpan? silence = null, PromptPipeline.Seams? prompts = null,
        RelayRemote.Seams? remote = null)
    {
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = ping ?? TimeSpan.FromMinutes(5),
            Silence = silence ?? TimeSpan.FromMinutes(5),
            MinBackoff = TimeSpan.FromMilliseconds(20),
            MaxBackoff = TimeSpan.FromMilliseconds(100),
        };
        _client = new RelayClient(identity, options, new WebSocketRelayTransport(), promptSeams: prompts, remoteSeams: remote);
        return _client;
    }

    private static async Task Until(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    // A phone already paired with this desktop, with just enough of its half
    // of the crypto to open what the desktop sends it.
    private sealed record Phone(string Id, KeyPair IdKey, KeyPair KaKey);

    private Phone PairInto(RelayIdentity identity)
    {
        var phone = new Phone("ph_00000000000000c1", GenerateKeyPair(), GenerateKeyPair());
        identity.AddPhone(phone.Id, "Test iPhone", phone.IdKey.Public, phone.KaKey.Public);
        _stub.LinkPhone(phone.Id);
        return phone;
    }

    private static JsonElement OpenAsPhone(JsonElement envelope, Phone phone, RelayIdentity identity)
    {
        var ct = envelope.GetProperty("ct").GetString()!;
        var nonce = PeekNonce(ct)!.Value;
        var desktopId = envelope.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        var plain = Open(EpochKey(basis, nonce.Epoch), ct, Aad(desktopId, phone.Id, envelope.GetProperty("class").GetString()!), DesktopToPhone);
        Assert.NotNull(plain);
        return JsonDocument.Parse(Encoding.UTF8.GetString(plain!)).RootElement;
    }

    private static bool IsEnvelope(JsonElement e) => e.TryGetProperty("v", out _);

    // The error reply specifically: a status, amber or resent envelope may reach
    // the stub first, so a bare Next(IsEnvelope) is not necessarily the refusal.
    private Task<JsonElement> NextError(Phone phone, RelayIdentity identity) =>
        _stub.Next(e => IsEnvelope(e) && OpenAsPhone(e, phone, identity).TryGetProperty("code", out _));

    [Fact]
    public async Task Registers_with_a_signed_challenge_connects_and_is_welcomed()
    {
        var identity = Identity();
        var client = Client(identity);
        var states = new List<RelayClient.Status>();
        // The pump is held behind this gate for the first state, so the list
        // can only be read correctly after the pump has delivered all three:
        // the assert below waits for that rather than for State.
        using var gate = new ManualResetEventSlim();
        client.StateChanged += _ => gate.Wait(TimeSpan.FromSeconds(10));
        client.StateChanged += s => { lock (states) states.Add(s); };
        client.Start();
        client.Start();                                            // idempotent

        var hello = await _stub.NextT("hello");
        Assert.Equal(("token-1", "dsk_stub000000000001", "mac", "9.9.9", 2),
            (hello.GetProperty("token").GetString(), hello.GetProperty("device_id").GetString(),
             hello.GetProperty("platform").GetString(), hello.GetProperty("app_version").GetString(), hello.GetProperty("proto").GetInt32()));
        // The welcome is applied on the pump too, so with the pump held the
        // client cannot reach Connected: the hello having arrived shows the
        // client is past Registering while nothing has been recorded.
        try { lock (states) Assert.Empty(states); }                // the pump is behind, by construction
        finally { gate.Set(); }
        await Until(() => client.State == RelayClient.Status.Connected);
        await Until(() => { lock (states) return states.Count >= 3; });
        Assert.Equal(Hex(identity.Keys().Identity.Public), _stub.LastIdPub);
        Assert.Equal("dsk_stub000000000001", identity.DeviceId);
        lock (states) Assert.Equal([RelayClient.Status.Registering, RelayClient.Status.Connecting, RelayClient.Status.Connected], states);

        await client.StopAsync();
        Assert.Equal(RelayClient.Status.Off, client.State);
    }

    [Fact]
    public async Task An_offer_comes_over_https_and_its_qr_names_this_relay()
    {
        var identity = Identity();
        var client = Client(identity);
        var offer = await client.BeginPairingAsync();             // registers first: no token yet
        Assert.Equal("off_stub", offer.OfferId);
        Assert.True(offer.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(4));
        Assert.StartsWith($"orbweaver://pair?r=127.0.0.1:{_stub.Base.Port}&d=dsk_stub000000000001&o=off_stub&k=", offer.QrText);
        client.CancelPairing();
        Assert.Contains("POST /v1/offers", _stub.Requests);
    }

    // Found on the installed app: the connection loop and the first "Pair
    // phone…" both found no token and both registered; the relay killed the
    // first token when the second registration landed, so the first offer
    // failed 401 and the socket was refused. Registration is serialised now.
    [Fact]
    public async Task Starting_and_pairing_at_once_registers_once_and_both_work()
    {
        _stub.RegisterDelay = TimeSpan.FromMilliseconds(300);
        var identity = Identity();
        var client = Client(identity);
        client.Start();
        var offer = await client.BeginPairingAsync();
        Assert.Equal("off_stub", offer.OfferId);
        await Until(() => client.State == RelayClient.Status.Connected);
        Assert.Equal(1, _stub.Registrations);
    }

    [Fact]
    public async Task A_connect_that_hangs_times_out_and_is_retried()
    {
        var identity = Identity();
        identity.Keys();
        identity.SetRegistration("dsk_stub000000000001", "tok");
        var attempts = 0;
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(150),
            MinBackoff = TimeSpan.FromMilliseconds(10),
            MaxBackoff = TimeSpan.FromMilliseconds(20),
        };
        _client = new RelayClient(identity, options, new Hangs(() => Interlocked.Increment(ref attempts)));
        _client.Start();
        await Until(() => attempts >= 3);
        Assert.NotNull(_client.LastError);
        Assert.Equal(RelayClient.Status.Connecting, _client.State);
    }

    // The connection loop must outlive any exception, not only the ones it
    // expects: one it did not list used to escape RunAsync and end the loop
    // silently — no reconnect, nothing logged, answers queued at the relay for
    // a desktop that never came back (seen as "logged nothing after the
    // socket closed" in QA's run). First a connect that throws something
    // unexpected, then a socket that does mid-session; the client must come
    // back both times.
    [Fact]
    public async Task An_unexpected_exception_does_not_end_the_connection_loop()
    {
        var identity = Identity();
        identity.Keys();
        identity.SetRegistration("dsk_stub000000000001", "tok");
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            MinBackoff = TimeSpan.FromMilliseconds(10),
            MaxBackoff = TimeSpan.FromMilliseconds(20),
        };
        var flaky = new Flaky(new WebSocketRelayTransport());
        _client = new RelayClient(identity, options, flaky);
        _client.Start();
        await _stub.NextT("hello");                              // came back after the throwing connect
        await Until(() => _client.State == RelayClient.Status.Connected);
        flaky.ThrowOnNextReceive = true;
        await _stub.Send("""{"t":"ping"}""");                    // the receive that throws
        await _stub.NextT("hello");                              // and came back again
        Assert.True(flaky.Connects >= 2);
        Assert.Equal(RelayClient.Status.Connected, await WaitState(_client, RelayClient.Status.Connected));
    }

    private static async Task<RelayClient.Status> WaitState(RelayClient c, RelayClient.Status want)
    {
        await Until(() => c.State == want);
        return c.State;
    }

    private sealed class Flaky(IRelayTransport inner) : IRelayTransport
    {
        public int Connects;
        public volatile bool ThrowOnNextReceive;

        public async Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token)
        {
            if (Interlocked.Increment(ref Connects) == 1) throw new InvalidOperationException("not a connection error the loop lists");
            return new Socket(this, await inner.ConnectAsync(uri, token));
        }

        private sealed class Socket(Flaky owner, IRelaySocket inner) : IRelaySocket
        {
            public Task SendAsync(string frame, CancellationToken token) => inner.SendAsync(frame, token);
            public async Task<string?> ReceiveAsync(CancellationToken token)
            {
                var text = await inner.ReceiveAsync(token);
                if (owner.ThrowOnNextReceive) { owner.ThrowOnNextReceive = false; throw new ObjectDisposedException("socket"); }
                return text;
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class Hangs(Action counted) : IRelayTransport
    {
        public async Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token)
        {
            counted();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class RefusingStore : IRelaySecretStore
    {
        public string? Protect(string name, byte[] secret) => "mem:" + name;
        public byte[]? Unprotect(string reference) => throw new RelaySecretUnavailableException("the Keychain refused the relay keys (test)");
        public void Forget(string reference) => throw new InvalidOperationException("nothing may be forgotten");
    }

    // An unsigned build against the signed app's Keychain items: the client
    // says why it cannot connect and keeps trying, and destroys nothing.
    [Fact]
    public async Task Refused_keys_are_reported_and_nothing_is_regenerated()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, RelayIdentity.FileName);
        File.WriteAllText(file, """{"device_id":"dsk_signed","id_pub":"04aa","id_priv":"mem:identity","ka_pub":"04bb","ka_priv":"mem:agreement","phones":[]}""");
        var before = File.ReadAllText(file);
        var client = Client(new RelayIdentity(_dir, new RefusingStore()));
        client.Start();
        await Until(() => client.LastError?.Contains("Keychain refused") == true);
        Assert.NotEqual(RelayClient.Status.Connected, client.State);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.Equal(0, _stub.Registrations);
    }

    [Fact]
    public async Task An_offer_refused_for_a_stale_token_forgets_the_token()
    {
        var identity = Identity();
        identity.Keys();
        identity.SetRegistration("dsk_stub000000000001", "stale");
        var client = Client(identity);
        await Assert.ThrowsAsync<RelayHttpException>(() => client.BeginPairingAsync());
        Assert.Null(identity.Token);
    }

    // CB-315: the amber loop over a real socket. A waiting session's dialog
    // goes out as push amber with an e the phone can open; the phone's signed
    // answer comes back sealed, the fake pane gets exactly one key, and resolved
    // goes out as push resolve under the same id.
    [Fact]
    public async Task A_prompt_goes_out_amber_and_a_signed_answer_presses_once_and_resolves()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var keys = new List<string>();
        var seams = new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { lock (keys) keys.Add(k); screen = "> \n"; return Task.FromResult(true); },
            (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { });
        var client = Client(identity, prompts: seams);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(IsEnvelope);
        Assert.Equal(("action", "amber"), (amber.GetProperty("class").GetString(), amber.GetProperty("push").GetString()));
        var prompt = OpenAsPhone(amber, phone, identity);
        var rid = prompt.GetProperty("request_id").GetString()!;
        Assert.Equal(rid, amber.GetProperty("id").GetString());
        var push = JsonDocument.Parse(PushSeal.Open(phone.KaKey, amber.GetProperty("e").GetString())!).RootElement;
        Assert.Equal(rid, push.GetProperty("request_id").GetString());

        await _stub.Send($$"""{"t":"ok","ref":"{{rid}}","code":"pushed","apns_ms":9}""");
        await _stub.Send($$"""{"t":"ok","ref":"{{rid}}","code":"push_throttled"}""");

        var exp = prompt.GetProperty("expires_at").GetInt64();
        var desktopId = amber.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task SendAnswer(KeyPair signer)
        {
            var nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
            var sig = Base64Url(Sign(signer, AnswerSigning.Message(AnswerSigning.Body(rid, "s1", "approve", "", nonce, exp))));
            var answer = JsonSerializer.Serialize(new
            {
                t = "answer", request_id = rid, session_id = "s1", action = "approve", scope = "", note = "", nonce,
                expires_at = exp, screen_hash = prompt.GetProperty("screen_hash").GetString(), sig,
            });
            var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(answer), Aad(phone.Id, desktopId, "action"));
            return _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "a" + counter, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
        }

        // Signed by some other key: refused, sealed, to this phone, nothing pressed.
        await SendAnswer(GenerateKeyPair());
        var refusal = await NextError(phone, identity);
        Assert.Equal("none", refusal.GetProperty("push").GetString());
        Assert.Equal(("err", "bad_signature"), (OpenAsPhone(refusal, phone, identity).GetProperty("t").GetString(), OpenAsPhone(refusal, phone, identity).GetProperty("code").GetString()));
        lock (keys) Assert.Empty(keys);

        await SendAnswer(phone.IdKey);

        var resolve = await _stub.Next(IsEnvelope);
        Assert.Equal(("resolve", rid), (resolve.GetProperty("push").GetString(), resolve.GetProperty("id").GetString()));
        // The resolve's ck is the amber's, so the passive alert replaces the
        // amber in its thread; its e is the sealed resolve, to this phone.
        Assert.Equal(amber.GetProperty("ck").GetString(), resolve.GetProperty("ck").GetString());
        var sealedResolve = JsonDocument.Parse(PushSeal.Open(phone.KaKey, resolve.GetProperty("e").GetString())!).RootElement;
        Assert.Equal(("resolved", "phone:" + phone.Id, "proj on Test Mac"),
            (sealedResolve.GetProperty("t").GetString(), sealedResolve.GetProperty("by").GetString(), sealedResolve.GetProperty("label").GetString()));
        var resolved = OpenAsPhone(resolve, phone, identity);
        Assert.Equal(("resolved", "phone:" + phone.Id), (resolved.GetProperty("t").GetString(), resolved.GetProperty("by").GetString()));
        lock (keys) Assert.Equal(["1"], keys);
    }

    // CB-323 watch-key addendum over a real socket: the phone publishes its
    // watch key with a sealed key.add and gets a sealed key.ok; a watch-signed
    // "always" is refused (rule 1w) and nothing is pressed; a watch-signed
    // approve presses once and resolves as the phone's.
    [Fact]
    public async Task A_watch_key_added_over_the_socket_lets_a_watch_signed_approve_press_and_refuses_its_always()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. Yes, and don't ask again for commands that start with dotnet test\n   3. No\n";
        var keys = new List<string>();
        var seams = new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { lock (keys) keys.Add(k); screen = "> \n"; return Task.FromResult(true); },
            (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { });
        var client = Client(identity, prompts: seams);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(IsEnvelope);
        var prompt = OpenAsPhone(amber, phone, identity);
        var rid = prompt.GetProperty("request_id").GetString()!;
        var exp = prompt.GetProperty("expires_at").GetInt64();
        var desktopId = amber.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task SendSealed(string cls, string body)
        {
            var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(body), Aad(phone.Id, desktopId, cls));
            return _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "w" + counter, from = phone.Id, to = desktopId, ts = 0, @class = cls, push = "none", ck = "", ct }));
        }

        var watch = GenerateKeyPair();
        var addSig = Sign(phone.IdKey, RelayWatchKey.Message(RelayWatchKey.Body("add", "watch", Hex(watch.Public), phone.Id, 1794111700)));
        await SendSealed("pair", JsonSerializer.Serialize(new { t = "key.add", kind = "watch", pub = Hex(watch.Public), at = 1794111700L, sig = Base64Url(addSig) }));
        var ok = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("class").GetString() == "pair");
        Assert.Equal("""{"t":"key.ok","op":"add","kind":"watch","at":1794111700}""", OpenAsPhone(ok, phone, identity).GetRawText());
        Assert.Equal(Hex(watch.Public), Hex(identity.WatchPublicOf(phone.Id)!));

        Task SendWatchAnswer(string action, string scope)
        {
            var nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
            var sig = Base64Url(Sign(watch, AnswerSigning.Message(AnswerSigning.Body(rid, "s1", action, scope, nonce, exp))));
            return SendSealed("action", JsonSerializer.Serialize(new
            {
                t = "answer", request_id = rid, session_id = "s1", action, scope, note = "", nonce,
                expires_at = exp, screen_hash = prompt.GetProperty("screen_hash").GetString(), sig, key = "watch",
            }));
        }

        await SendWatchAnswer("always", "dotnet test");
        var refusal = OpenAsPhone(await NextError(phone, identity), phone, identity);
        Assert.Equal(("err", "forbidden_option"), (refusal.GetProperty("t").GetString(), refusal.GetProperty("code").GetString()));
        lock (keys) Assert.Empty(keys);

        await SendWatchAnswer("approve", "");
        var resolve = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "resolve");
        Assert.Equal(("resolved", "phone:" + phone.Id), (OpenAsPhone(resolve, phone, identity).GetProperty("t").GetString(), OpenAsPhone(resolve, phone, identity).GetProperty("by").GetString()));
        lock (keys) Assert.Equal(["1"], keys);
    }

    // CB-323: an AskUserQuestion form over a real socket. It goes to the phone
    // as a question with its own choices (it used to go nowhere, and the phone
    // froze on a session waiting on nothing), "Type something." is refused
    // without a key, and the phone's choice presses its digit once and resolves.
    [Fact]
    public async Task A_question_goes_out_as_a_question_and_a_phones_choice_presses_its_digit()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = PaneFixtures.MacColourQuestion;
        var keys = new List<string>();
        var seams = new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { lock (keys) keys.Add(k); screen = "> \n"; return Task.FromResult(true); },
            (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { });
        var client = Client(identity, prompts: seams);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(IsEnvelope);
        Assert.Equal("amber", amber.GetProperty("push").GetString());
        var prompt = OpenAsPhone(amber, phone, identity);
        Assert.Equal("question", prompt.GetProperty("kind").GetString());
        Assert.Equal(["1", "2", "3"], prompt.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()));
        var rid = prompt.GetProperty("request_id").GetString()!;
        var exp = prompt.GetProperty("expires_at").GetInt64();
        var desktopId = amber.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task SendAnswer(string action)
        {
            var nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
            var sig = Base64Url(Sign(phone.IdKey, AnswerSigning.Message(AnswerSigning.Body(rid, "s1", action, "", nonce, exp))));
            var answer = JsonSerializer.Serialize(new
            {
                t = "answer", request_id = rid, session_id = "s1", action, scope = "", note = "", nonce,
                expires_at = exp, screen_hash = prompt.GetProperty("screen_hash").GetString(), sig,
            });
            var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(answer), Aad(phone.Id, desktopId, "action"));
            return _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "q" + counter, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
        }

        await SendAnswer("option:4");
        Assert.Equal("forbidden_option", OpenAsPhone(await NextError(phone, identity), phone, identity).GetProperty("code").GetString());
        lock (keys) Assert.Empty(keys);

        await SendAnswer("option:3");
        var resolve = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "resolve");
        Assert.Equal("phone:" + phone.Id, OpenAsPhone(resolve, phone, identity).GetProperty("by").GetString());
        lock (keys) Assert.Equal(["3"], keys);
    }

    // CB-400: `/mobile`'s overlay over a real socket. It goes out as a question
    // with one Close; a Close that arrives after the screen has gone back to the
    // prompt is stale_prompt with no key (Esc there would open the rewind picker),
    // and a Close while the overlay is up presses Escape once and resolves.
    [Fact]
    public async Task An_overlay_goes_out_as_a_Close_question_and_a_stale_close_presses_nothing()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = PaneFixtures.MobileOverlay80x50;
        var keys = new List<string>();
        var seams = new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { lock (keys) keys.Add(k); screen = PaneFixtures.MobileAfterEsc; return Task.FromResult(true); },
            (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { });
        var client = Client(identity, prompts: seams);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(IsEnvelope);
        // Quiet: an ordinary action frame, push none and no e, so the relay queues it
        // and the app shows it without ever raising a notification.
        Assert.Equal(("action", "none"), (amber.GetProperty("class").GetString(), amber.GetProperty("push").GetString()));
        Assert.False(amber.TryGetProperty("e", out var sealedPush) && sealedPush.ValueKind == JsonValueKind.String);
        var prompt = OpenAsPhone(amber, phone, identity);
        Assert.Equal("question", prompt.GetProperty("kind").GetString());
        var option = Assert.Single(prompt.GetProperty("options").EnumerateArray());
        Assert.Equal(("Escape", "Close"), (option.GetProperty("key").GetString(), option.GetProperty("label").GetString()));
        Assert.Contains("Scan the QR code", prompt.GetProperty("preview").GetString());
        var rid = prompt.GetProperty("request_id").GetString()!;
        var exp = prompt.GetProperty("expires_at").GetInt64();
        var desktopId = amber.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task SendAnswer(string action)
        {
            var nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
            var sig = Base64Url(Sign(phone.IdKey, AnswerSigning.Message(AnswerSigning.Body(rid, "s1", action, "", nonce, exp))));
            var answer = JsonSerializer.Serialize(new
            {
                t = "answer", request_id = rid, session_id = "s1", action, scope = "", note = "", nonce,
                expires_at = exp, screen_hash = prompt.GetProperty("screen_hash").GetString(), sig,
            });
            var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(answer), Aad(phone.Id, desktopId, "action"));
            return _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "o" + counter, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
        }

        screen = PaneFixtures.MobileAfterEsc;
        await SendAnswer("option:Escape");
        Assert.Equal("stale_prompt", OpenAsPhone(await NextError(phone, identity), phone, identity).GetProperty("code").GetString());
        lock (keys) Assert.Empty(keys);

        screen = PaneFixtures.MobileOverlay80x50;
        await SendAnswer("option:Escape");
        var resolve = await _stub.Next(e => IsEnvelope(e) && OpenAsPhone(e, phone, identity).TryGetProperty("t", out var t) && t.GetString() == "resolved");
        Assert.Equal(("none", "phone:" + phone.Id), (resolve.GetProperty("push").GetString(), OpenAsPhone(resolve, phone, identity).GetProperty("by").GetString()));
        lock (keys) Assert.Equal(["Escape"], keys);
    }

    // CB-400: a quiet overlay prompt has no push to carry a copy, so it rides CB-401's
    // replay: a phone that comes online is sent every pending prompt, the overlay included,
    // to it alone and after its roster, with the same request id and push none.
    private async Task<(RelayClient Client, Phone A, Phone B, RelayIdentity Identity)> TwoPhonesWithPending(string screen)
    {
        var identity = Identity();
        identity.Keys();
        var a = PairInto(identity);
        var b = new Phone("ph_00000000000000c2", GenerateKeyPair(), GenerateKeyPair());
        identity.AddPhone(b.Id, "Second iPhone", b.IdKey.Public, b.KaKey.Public);
        _stub.LinkPhone(b.Id);
        var seams = new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { });
        var client = Client(identity, prompts: seams);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        // One prompt envelope per paired phone, sent whether or not it is online.
        await _stub.Next(IsEnvelope);
        await _stub.Next(IsEnvelope);
        return (client, a, b, identity);
    }

    private Task Presence(Phone phone, bool online) =>
        _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online, last_seen = 1 }));

    [Fact]
    public async Task A_phone_coming_online_is_sent_the_overlay_prompt_alone_and_quietly_after_its_roster()
    {
        var (_, a, b, identity) = await TwoPhonesWithPending(PaneFixtures.MobileOverlay80x50);

        await Presence(a, online: true);
        var roster = await _stub.Next(IsEnvelope);
        Assert.Equal((a.Id, "roster"), (roster.GetProperty("to").GetString(), OpenAsPhone(roster, a, identity).GetProperty("t").GetString()));
        var resent = await _stub.Next(IsEnvelope);
        Assert.Equal((a.Id, "action", "none"), (resent.GetProperty("to").GetString(), resent.GetProperty("class").GetString(), resent.GetProperty("push").GetString()));
        Assert.False(resent.TryGetProperty("e", out var sealedPush) && sealedPush.ValueKind == JsonValueKind.String);
        var body = OpenAsPhone(resent, a, identity);
        Assert.Equal(("prompt", "question"), (body.GetProperty("t").GetString(), body.GetProperty("kind").GetString()));
        Assert.Equal(body.GetProperty("request_id").GetString(), resent.GetProperty("id").GetString());

        // The next frames are the second phone's own presence: nothing went to it before.
        await Presence(b, online: true);
        var rosterB = await _stub.Next(IsEnvelope);
        Assert.Equal((b.Id, "roster"), (rosterB.GetProperty("to").GetString(), OpenAsPhone(rosterB, b, identity).GetProperty("t").GetString()));
        var resentB = await _stub.Next(IsEnvelope);
        Assert.Equal((b.Id, "none"), (resentB.GetProperty("to").GetString(), resentB.GetProperty("push").GetString()));
        Assert.Equal(resent.GetProperty("id").GetString(), resentB.GetProperty("id").GetString());   // same request id
    }

    [Fact]
    public async Task A_phone_already_online_or_going_offline_is_sent_nothing()
    {
        var (_, a, b, identity) = await TwoPhonesWithPending(PaneFixtures.MobileOverlay80x50);

        await Presence(a, online: true);
        await _stub.Next(IsEnvelope);     // roster
        await _stub.Next(IsEnvelope);     // the resent prompt
        await Presence(a, online: true);  // already online
        await Presence(a, online: false); // going offline
        await Presence(b, online: true);
        var next = await _stub.Next(IsEnvelope);
        Assert.Equal((b.Id, "roster"), (next.GetProperty("to").GetString(), OpenAsPhone(next, b, identity).GetProperty("t").GetString()));
    }

    // CB-316: the v4 round trip through a real socket — a sealed watch from the
    // phone becomes ok watching and a chat window, an input is typed and
    // answered, a request whose handler throws costs only itself, usage goes
    // out as state with the usage ck, and a dropped socket ends every watch.
    [Fact]
    public async Task A_watch_and_an_input_round_trip_and_usage_follows_the_readings()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var typed = new List<string>();
        var screen = PaneFixtures.MacPromptAfterEsc;
        var lines = new List<TranscriptWatch.WireLine> { TranscriptWatch.Line("user", "hello", 1) };
        var throwOnce = true;
        var remote = new RelayRemote.Seams(
            () => DateTimeOffset.UtcNow, d => Task.Delay(d),
            s => s.Title == "boom" && throwOnce ? throw new InvalidOperationException("one bad request")
                : new TranscriptWatcher.Seams(() => "/t", p => new TranscriptWatcher.Stamp(p, lines.Count, DateTime.UnixEpoch), _ => lines),
            new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.Tmux, _ => Task.FromResult<string?>(screen),
                (_, t) => { lock (typed) typed.Add(t); return Task.FromResult(true); }, _ => Task.CompletedTask)),
            new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/sh", (_, _) => (null, null), _ => null),
            _ => { });
        var client = Client(identity, prompts: new PromptPipeline.Seams(_ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult(false), (_, _) => Task.FromResult(false), () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }),
            remote: remote);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("s1", new SessionStatus { Source = SessionSource.ClaudeCode, Title = "proj" }),
                                 ("s2", new SessionStatus { Source = SessionSource.ClaudeCode, Title = "boom" })]);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        var roster = await _stub.Next(IsEnvelope);
        Assert.Equal("roster", OpenAsPhone(roster, phone, identity).GetProperty("t").GetString());

        var desktopId = roster.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task Send(string id, string body)
        {
            var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(body), Aad(phone.Id, desktopId, "action"));
            return _stub.Send(JsonSerializer.Serialize(new { v = 2, id, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
        }

        // A handler that throws is logged and answered with nothing; the next
        // request on the same connection is still served.
        await Send("w0", """{"t":"watch","session_id":"s2"}""");
        await Send("w1", """{"t":"watch","session_id":"s1"}""");
        var ok = await _stub.Next(IsEnvelope);
        var okBody = OpenAsPhone(ok, phone, identity);
        Assert.Equal(("ok", "w1", "watching", 1), (okBody.GetProperty("t").GetString(), okBody.GetProperty("ref").GetString(),
            okBody.GetProperty("code").GetString(), okBody.GetProperty("total").GetInt32()));
        var window = await _stub.Next(IsEnvelope);
        Assert.Equal(("chat", ok.GetProperty("ck").GetString()), (window.GetProperty("class").GetString(), window.GetProperty("ck").GetString()));
        Assert.Equal("hello", OpenAsPhone(window, phone, identity).GetProperty("lines")[0].GetProperty("text").GetString());

        await Send("i1", """{"t":"input","session_id":"s1","text":"go on"}""");
        var typedReply = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal(("typed", "i1"), (typedReply.GetProperty("code").GetString(), typedReply.GetProperty("ref").GetString()));
        lock (typed) Assert.Equal(["go on"], typed);

        // A tail, through the client's own poll loop.
        lines.Add(TranscriptWatch.Line("assistant", "done", 2));
        var tail = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal((true, 1), (tail.GetProperty("live").GetBoolean(), tail.GetProperty("from_line").GetInt32()));

        // Usage: one frame for a change, none for the same reading again.
        var accounts = new List<RelayUsage.Account> { new("me", "claude", "max", 10, 100, null, null, 1, true) };
        RelayService.UseForTests(null);
        RelayService.OnUsage(accounts);                                     // no client: nothing, and no throw
        RelayService.UseForTests(client);
        try { RelayService.OnUsage(accounts); }
        finally { RelayService.UseForTests(null); }
        var usage = await _stub.Next(IsEnvelope);
        Assert.Equal(("state", "none"), (usage.GetProperty("class").GetString(), usage.GetProperty("push").GetString()));
        Assert.Equal("usage", OpenAsPhone(usage, phone, identity).GetProperty("t").GetString());
        client.OnUsage(accounts);
        client.OnUsage([accounts[0] with { WindowPct = 85 }]);
        var limit = await _stub.Next(IsEnvelope);
        Assert.Equal("limit", limit.GetProperty("push").GetString());

        Assert.Equal(1, client.Remote.WatchCount);
        await _stub.CloseConnection();
        await Until(() => client.Remote.WatchCount == 0);
    }

    // CB-316: a large backfill once never reached the phone, and the desk's
    // link flapped about once a second. The cause, measured on a real 6.7 MB
    // transcript: a full 48,000-byte window sealed to a 64,000-character ct and
    // the default JSON encoder wrote every base64 `+` as \u002B, so the envelope
    // was 69,176 bytes and the relay closed the desk for an oversize frame.
    // Here a backfill built to be as escape-heavy as real tool output goes
    // through the stub relay, which now enforces the relay's own 64 KB cap
    // exactly as Router.ReadTextAsync does: every window must arrive, every
    // frame must fit, and the link must stay up on its first connection.
    [Fact]
    public async Task A_large_escape_heavy_backfill_arrives_whole_and_the_link_stays_up()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var chunk = string.Concat(Enumerable.Repeat("say \"hi\" \\ C:\\x\n\ttab ", 300));
        var lines = Enumerable.Range(0, 199)
            .Select(i => TranscriptWatch.Line(i % 2 == 0 ? "user" : "system", (i + " " + chunk)[..Math.Min(chunk.Length, 7990)], i))
            .Append(TranscriptWatch.Line("system", new string('\u0001', 8000), 999))   // 6 escaped bytes per character
            .ToList();
        var remote = new RelayRemote.Seams(
            () => DateTimeOffset.UtcNow, d => Task.Delay(d),
            _ => new TranscriptWatcher.Seams(() => "/big", p => new TranscriptWatcher.Stamp(p, lines.Count, DateTime.UnixEpoch), _ => lines),
            new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.Tmux, _ => Task.FromResult<string?>(null),
                (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
            new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/sh", (_, _) => (null, null), _ => null),
            _ => { });
        var client = Client(identity, prompts: new PromptPipeline.Seams(_ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult(false), (_, _) => Task.FromResult(false), () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }),
            remote: remote);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("big", new SessionStatus { Source = SessionSource.ClaudeCode, Title = "big" })]);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        var roster = await _stub.Next(IsEnvelope);
        var desktopId = roster.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        var watch = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, 0), Encoding.UTF8.GetBytes("""{"t":"watch","session_id":"big"}"""), Aad(phone.Id, desktopId, "action"));
        await _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "w-big", from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct = watch }));

        var ok = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal(("watching", 200), (ok.GetProperty("code").GetString(), ok.GetProperty("total").GetInt32()));
        var received = 0;
        var windows = 0;
        while (received < 200)
        {
            var env = await _stub.Next(IsEnvelope);
            Assert.True(Encoding.UTF8.GetByteCount(env.GetRawText()) <= RelayStub.MaxFrameBytes);
            var w = OpenAsPhone(env, phone, identity);
            Assert.Equal(received, w.GetProperty("from_line").GetInt32());   // contiguous: nothing lost
            received += w.GetProperty("lines").GetArrayLength();
            windows++;
        }
        Assert.True(windows > 20, $"meant to need many full windows, got {windows}");
        Assert.Equal(0, _stub.TooBigCloses);
        Assert.Equal(1, _stub.Connections);
        Assert.Equal(RelayClient.Status.Connected, client.State);
    }

    // CB-321, with CB-322's failure as the thing to rule out: a large persona
    // picture over a real socket goes out as many bounded windows, paced, and
    // the read loop keeps answering the phone while it does — a resync sent
    // mid-transfer gets its roster before the picture has finished. Then the
    // personas frame follows roster on the next connect, and a hash the
    // desktop never offered is refused unknown_image.
    [Fact]
    public async Task A_large_picture_streams_in_windows_while_the_link_keeps_answering()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var rng = new Random(321);
        var frames = Enumerable.Range(0, 24).Select(_ =>
        {
            var b = new byte[30_000];
            rng.NextBytes(b);
            return new PersonaFrames.Frame(100, b);
        }).ToList();
        var bundle = new PersonaImageBundle(new string('d', 64), 216, 216, frames);
        var remote = new RelayRemote.Seams(
            () => DateTimeOffset.UtcNow, d => Task.Delay(d),
            _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
            new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.Tmux, _ => Task.FromResult<string?>(null),
                (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
            new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/sh", (_, _) => (null, null), _ => null),
            _ => { }) { Images = h => h == bundle.Hash ? bundle : null };
        var client = Client(identity, prompts: new PromptPipeline.Seams(_ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult(false), (_, _) => Task.FromResult(false), () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }),
            remote: remote);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        var personas = PersonaFrames.Personas([new PersonaFrames.Row("1cdab556cd43b1b2", "Vector", "VE", true, bundle.Hash)]);
        client.OnPersonas(personas);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));

        var first = await _stub.Next(IsEnvelope);
        Assert.Equal("roster", OpenAsPhone(first, phone, identity).GetProperty("t").GetString());
        var second = await _stub.Next(IsEnvelope);
        Assert.Equal(personas, OpenAsPhone(second, phone, identity).GetRawText());     // roster, then personas (no usage yet)

        var desktopId = first.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        ulong counter = 0;
        Task Ask(string id, string body) => _stub.Send(JsonSerializer.Serialize(new
        {
            v = 2, id, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "",
            ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter++), Encoding.UTF8.GetBytes(body), Aad(phone.Id, desktopId, "action")),
        }));
        await Ask("img-1", PersonaFrames.Request(bundle.Hash));

        var held = new SortedDictionary<int, int>();
        var resyncAnsweredAt = -1;
        var sentResync = false;
        var started = DateTime.UtcNow;
        while (held.Values.Sum() < frames.Count)
        {
            var env = await _stub.Next(IsEnvelope);
            Assert.True(Encoding.UTF8.GetByteCount(env.GetRawText()) <= RelayStub.MaxFrameBytes);
            var body = OpenAsPhone(env, phone, identity);
            if (body.GetProperty("t").GetString() == "roster")
            {
                resyncAnsweredAt = held.Values.Sum();
                continue;
            }
            Assert.Equal(("chat", "persona_image", bundle.Hash), (env.GetProperty("class").GetString(), body.GetProperty("t").GetString(), body.GetProperty("hash").GetString()));
            Assert.Equal(frames.Count, body.GetProperty("frames_total").GetInt32());
            held[body.GetProperty("from_frame").GetInt32()] = body.GetProperty("frames").GetArrayLength();
            if (!sentResync)
            {
                sentResync = true;
                await _stub.Send(JsonSerializer.Serialize(new { t = "resync", peer_id = phone.Id }));
            }
        }
        var elapsed = DateTime.UtcNow - started;
        Assert.Equal(held.Keys, held.Keys.Select((k, i) => held.Keys.Take(i).Sum(x => held[x])).ToArray());    // contiguous
        Assert.True(held.Count >= 12, $"meant to need many windows, got {held.Count}");
        Assert.InRange(resyncAnsweredAt, 1, frames.Count - 1);                                 // answered mid-picture
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(100 * (held.Count - 2)), $"not paced: {held.Count} windows in {elapsed}");
        Assert.Equal(0, _stub.TooBigCloses);
        Assert.Equal(1, _stub.Connections);

        await Ask("img-2", PersonaFrames.Request(new string('e', 64)));
        var refusal = OpenAsPhone(await NextError(phone, identity), phone, identity);
        Assert.Equal("""{"t":"err","ref":"img-2","code":"unknown_image"}""", refusal.GetRawText());
        Assert.Equal(RelayClient.Status.Connected, client.State);
    }

    // Lead's decision: every pending prompt goes out again on every welcome.
    // The relay's 30-second alert throttle (frames-v3 rate_limits.amber) is
    // what keeps that from being a second alert: this stub plays the relay's
    // half — pushed for the first amber of an id, push_throttled for a repeat
    // inside 30 s — and the client must see exactly one pushed.
    [Fact]
    public async Task A_repeat_on_reconnect_goes_out_with_the_same_id_and_comes_back_throttled()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        var replies = new List<(string Id, string Code)>();
        client.PushReplied += (id, code, _) => { lock (replies) replies.Add((id, code)); };
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);

        var pushedAt = new Dictionary<string, DateTime>();
        async Task<string> RelayAnswers()
        {
            var amber = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "amber");
            var id = amber.GetProperty("id").GetString()!;
            var code = pushedAt.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(30) ? "push_throttled" : "pushed";
            if (code == "pushed") pushedAt[id] = DateTime.UtcNow;
            await _stub.Send(JsonSerializer.Serialize(new { t = "ok", @ref = id, code }));
            return id;
        }

        var first = await RelayAnswers();
        await _stub.DropConnection();
        await _stub.NextT("hello");
        var second = await RelayAnswers();
        Assert.Equal(first, second);
        await Until(() => { lock (replies) return replies.Count == 2; });
        lock (replies) Assert.Equal([(first, "pushed"), (first, "push_throttled")], replies);
    }

    // CB-321 addendum 2, end to end through the client over a real socket:
    // the done and the amber name the session's roster persona, the limit the
    // PC's default persona handed in beside the personas frame, each as the
    // last key of the e a phone opens with its own agreement key.
    [Fact]
    public async Task Done_amber_and_limit_pushes_carry_their_persona_inside_e()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        const string hash = "6a3f8c2d1e0b9a7f4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3";
        var aurora = new RelayPersona("Aurora", "AU", null, "3f7a9c1e5b2d8046", hash);
        RelaySession Row(string state) => new("s1", "claude", "proj", "/c", state, null, aurora);
        // The default persona arrives the production way: a scan through
        // RelayService, whose projection hands the personas frame's default row
        // to the client beside the frame. Every seam is put back.
        var novaId = PersonaFrames.PersonaId("/u/.claude/CLAUDE.md", "Nova");
        try
        {
            RelayService.UserConfigDirs = () => ["/u/.claude"];
            RelayService.PersonaName = (_, _) => null;
            RelayService.LocalPersonaFor = _ => null;
            RelayService.OfferImage = _ => null;
            RelayService.DefaultPersona = _ => new LocalPersona.Persona("Nova", null, null, null, null, ["/u/.claude/CLAUDE.md"]);
            RelayService.UseForTests(client);
            RelayService.OnScanned([]);
        }
        finally
        {
            RelayService.UseForTests(null);
            RelayService.UserConfigDirs = RelayService.DefaultUserConfigDirs;
            RelayService.PersonaName = RelayService.CachedPersonaName;
            RelayService.LocalPersonaFor = LocalPersonas.For;
            RelayService.OfferImage = RelayService.DefaultOfferImage;
            RelayService.DefaultPersona = RelayService.CachedDefaultPersona;
        }
        client.OnScanned([Row("generating")]);
        client.OnScanned([Row("idle")]);
        string OpenE(JsonElement env) => Encoding.UTF8.GetString(PushSeal.Open(phone.KaKey, env.GetProperty("e").GetString())!);
        const string auroraJson = ""","persona":{"id":"3f7a9c1e5b2d8046","name":"Aurora","image_hash":"6a3f8c2d1e0b9a7f4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3"}}""";

        var done = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "done");
        Assert.EndsWith(auroraJson, OpenE(done));

        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "amber");
        Assert.EndsWith(auroraJson, OpenE(amber));

        client.OnUsage([new RelayUsage.Account("user@example.com", "claude", "max", 85, 1794117192, null, null, 1, true)]);
        var limit = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "limit");
        Assert.EndsWith($$$""","persona":{"id":"{{{novaId}}}","name":"Nova"}}""", OpenE(limit));
    }

    // A prompt minted before the socket is up produces no frame; the welcome
    // sends it.
    [Fact]
    public async Task A_prompt_minted_before_the_relay_welcomes_goes_out_on_the_welcome()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        Assert.Equal(1, client.Prompts.PendingCount);

        client.Start();
        await _stub.NextT("hello");
        var amber = await _stub.Next(IsEnvelope);
        Assert.Equal("amber", amber.GetProperty("push").GetString());
        Assert.Equal("prompt", OpenAsPhone(amber, phone, identity).GetProperty("t").GetString());
    }

    // CB-401: a prompt sent in the instant before a phone reconnects reached
    // nobody, and the desk's own welcome never repeats it. The phone coming
    // online gets its roster, then the same prompt again — same request_id,
    // same plaintext — and quietly: no amber push, no e.
    [Fact]
    public async Task A_phone_coming_online_after_a_prompt_was_minted_receives_it_again_without_a_push()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        var amber = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "amber");
        var original = OpenAsPhone(amber, phone, identity).GetRawText();

        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        var roster = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("class").GetString() == "state");
        Assert.Equal("roster", OpenAsPhone(roster, phone, identity).GetProperty("t").GetString());
        var again = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("class").GetString() == "action");
        Assert.Equal(amber.GetProperty("id").GetString(), again.GetProperty("id").GetString());
        Assert.Equal("none", again.GetProperty("push").GetString());
        Assert.False(again.TryGetProperty("e", out _));
        Assert.Equal(original, OpenAsPhone(again, phone, identity).GetRawText());
    }

    // CB-401: the replay is for the phone that came online, not for every phone.
    [Fact]
    public async Task A_phone_coming_online_does_not_replay_the_prompt_to_another_phone()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var other = new Phone("ph_00000000000000c2", GenerateKeyPair(), GenerateKeyPair());
        identity.AddPhone(other.Id, "Other iPhone", other.IdKey.Public, other.KaKey.Public);
        _stub.LinkPhone(other.Id);
        var screen = "────────────────────────────────────────\n Bash command\n   dotnet test\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n";
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "proj" })]);
        await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "amber" && e.GetProperty("to").GetString() == phone.Id);
        await _stub.Next(e => IsEnvelope(e) && e.GetProperty("push").GetString() == "amber" && e.GetProperty("to").GetString() == other.Id);

        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        var replay = await _stub.Next(e => IsEnvelope(e) && e.GetProperty("class").GetString() == "action");
        Assert.Equal(phone.Id, replay.GetProperty("to").GetString());
        // Nothing for `other` follows: Next would return it, so only the deadline ends this.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _stub.Next(
            e => IsEnvelope(e) && e.GetProperty("to").GetString() == other.Id, seconds: 1));
    }

    // Gate (a): the notification extension's /v1/ack reaches the desktop as a
    // control envelope with a plaintext ct; the client raises it with the
    // request id and the phone's at_ms.
    [Fact]
    public async Task A_push_ack_from_the_phone_is_raised_with_its_request_id()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var client = Client(identity);
        var acks = new List<(string, string, long)>();
        client.PushAcked += (p, r, t) => { lock (acks) acks.Add((p, r, t)); };
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        var ct = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"t":"push-ack","request_id":"01JC9R0A5N2Q7W8X3E4T6Y9ZBD","at_ms":1794111792500}"""));
        await _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "k1", from = phone.Id, to = _stub.DeviceId, ts = 0, @class = "control", push = "none", ck = "", ct }));
        await Until(() => { lock (acks) return acks.Count == 1; });
        lock (acks) Assert.Equal((phone.Id, "01JC9R0A5N2Q7W8X3E4T6Y9ZBD", 1794111792500L), acks[0]);
    }

    [Fact]
    public async Task With_no_phone_paired_no_pane_is_read()
    {
        var identity = Identity();
        identity.Keys();
        var captures = 0;
        var client = Client(identity, prompts: new PromptPipeline.Seams(
            _ => { captures++; return Task.FromResult<string?>(null); }, (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, _ => { }));
        await client.OnStatuses([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode })]);
        Assert.Equal(0, captures);
    }

    [Fact]
    public async Task A_paired_phone_coming_online_gets_a_roster_then_scans_become_deltas()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var client = Client(identity);
        client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", "idle", null, null)]);   // before connecting: kept in the book
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        // Events run on the client's own pump, never on the read loop, so
        // IsOnline can be true before PhonesChanged has run. Hold the pump
        // behind a gate so that ordering is the one this test always sees.
        using var gate = new ManualResetEventSlim();
        client.PhonesChanged += () => gate.Wait(TimeSpan.FromSeconds(10));
        var changed = 0;
        client.PhonesChanged += () => Interlocked.Increment(ref changed);
        try
        {
            await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1794111792 }));
            var roster = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
            Assert.Equal(("roster", "s1"), (roster.GetProperty("t").GetString(), roster.GetProperty("sessions")[0].GetProperty("session_id").GetString()));
            await Until(() => client.IsOnline(phone.Id));
            Assert.Equal(0, Volatile.Read(ref changed));          // the pump is behind, by construction
        }
        finally { gate.Set(); }
        await Until(() => Volatile.Read(ref changed) > 0);

        client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", "generating", null, null)]);
        var delta = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal(("delta", 2L, "generating"), (delta.GetProperty("t").GetString(), delta.GetProperty("seq").GetInt64(), delta.GetProperty("state").GetString()));

        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = false, last_seen = 1794111800 }));
        await Until(() => !client.IsOnline(phone.Id));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794111800), client.LastSeen(phone.Id));
        Assert.Single(client.Phones);
    }

    // Found against the live relay: a hundred back-to-back flips drew
    // err rate_limited and a dropped frame. Thirty deltas queued at once must
    // all arrive, in order, and spread out under the pacer rather than in one
    // burst the relay would drop.
    [Fact]
    public async Task A_burst_of_frames_is_paced_and_none_is_dropped()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var client = Client(identity);
        client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", "idle", null, null)]);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true }));
        await _stub.Next(IsEnvelope);                              // the roster

        // The clock starts BEFORE the first frame is queued, so it is earlier
        // than the pacer's first Reserve, whatever the scheduler does next. It
        // used to start after queueing, and on a loaded run the pacer had
        // already sent part of the burst by then, so the window it measured
        // shrank and went red at 257 ms with pacing working (CB-321).
        var clock = System.Diagnostics.Stopwatch.StartNew();
        const int frames = 30;
        for (var i = 0; i < frames; i++)
            client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", i % 2 == 0 ? "generating" : "idle", null, null)]);

        var seqs = new List<long>();
        for (var i = 0; i < frames; i++)
            seqs.Add(OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity).GetProperty("seq").GetInt64());
        var lastArrived = clock.Elapsed;

        Assert.Equal(Enumerable.Range(2, frames).Select(i => (long)i), seqs);
        // What the token bucket guarantees: n frames reserved from a moment no
        // earlier than the clock's start cannot all be sent before
        // (n - burst) / rate has passed, because at most `burst` tokens were
        // banked at the first Reserve and the rest refill at `rate`. The last
        // frame's arrival, read here, is no earlier than its send, so a slow
        // reader or a busy machine only lengthens what is measured: the bound
        // fails only when frames went out faster than the pacer allows.
        // Per-frame gaps are deliberately not asserted: the first `burst`
        // frames go together by design, and a late reader drains buffered
        // frames together too, so a gap can be zero with pacing correct.
        var floor = TimeSpan.FromSeconds((frames - RelayPacer.DefaultBurst) / RelayPacer.DefaultRate);
        Assert.True(lastArrived >= floor, $"{frames} frames all arrived {lastArrived.TotalMilliseconds:F0} ms after queueing began; pacing allows no fewer than {floor.TotalMilliseconds:F0} ms");
    }

    // Acceptance 4 across a quit, through the real client: Remove while the
    // relay is unreachable, stop the client, start a new one over the same
    // files, and the relay receives the unlink on the first connection.
    [Fact]
    public async Task An_unlink_owed_across_a_restart_reaches_the_relay()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var first = Client(identity);
        first.Start();
        await _stub.NextT("hello");
        await Until(() => first.State == RelayClient.Status.Connected);

        _stub.AcceptSockets = false;
        await _stub.DropConnection();
        await Until(() => first.State != RelayClient.Status.Connected);
        first.Remove(phone.Id);
        await first.StopAsync();
        first.Dispose();
        _client = null;

        _stub.AcceptSockets = true;
        var reopened = new RelayIdentity(_dir, _store);
        Assert.Equal([phone.Id], reopened.PendingUnlinks);
        var second = Client(reopened);
        second.Start();
        Assert.Equal(phone.Id, (await _stub.NextT("unlink")).GetProperty("peer_id").GetString());
        await Until(() => new RelayIdentity(_dir, _store).PendingUnlinks.Count == 0);   // the stub's ok settled it
    }

    // Hana's PR #9: an unlink refused for rate was not processed, so the
    // client must send it again — after a backoff — until it lands.
    [Fact]
    public async Task An_unlink_refused_for_rate_is_sent_again_until_it_lands()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var client = Client(identity);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        _stub.RefuseUnlinks = 2;

        client.Remove(phone.Id);
        for (var i = 0; i < 3; i++)
            Assert.Equal(phone.Id, (await _stub.NextT("unlink")).GetProperty("peer_id").GetString());
        await Until(() => identity.PendingUnlinks.Count == 0);                          // the third was acked
    }

    [Fact]
    public async Task Stopping_while_a_retry_waits_cancels_it()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var waiting = new TaskCompletionSource();
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac") { PingInterval = TimeSpan.FromMinutes(5), Silence = TimeSpan.FromMinutes(5) };
        _client = new RelayClient(identity, options, new WebSocketRelayTransport(), delay: async (t, ct) =>
        {
            if (t < TimeSpan.FromMinutes(1)) waiting.TrySetResult();           // the retry's short wait, not the ping's
            await Task.Delay(Timeout.Infinite, ct);
        });
        _stub.RefuseUnlinks = 1;
        _client.Start();
        await _stub.NextT("hello");
        await Until(() => _client.State == RelayClient.Status.Connected);
        _client.Remove(phone.Id);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await StopBounded(_client);
        Assert.Equal([phone.Id], identity.PendingUnlinks);                               // still owed, for the next run
    }

    // The probe's --no-pacer switch: the same burst arrives whole and in
    // order, only faster — what the relay's own limiter is then tested with.
    [Fact]
    public async Task With_pacing_off_a_burst_goes_out_at_once_and_in_order()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac") { PaceFrames = false, PingInterval = TimeSpan.FromMinutes(5), Silence = TimeSpan.FromMinutes(5) };
        // Asserted on the cause, not the clock: a wall-clock bound fails on a
        // loaded runner. Every wait the client asks for is recorded; with
        // pacing off, none may be a pacing wait (the ping's five minutes is the
        // only one expected).
        var waits = new System.Collections.Concurrent.ConcurrentBag<TimeSpan>();
        _client = new RelayClient(identity, options, new WebSocketRelayTransport(), delay: (t, ct) => { waits.Add(t); return Task.Delay(t, ct); });
        _client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", "idle", null, null)]);
        _client.Start();
        await _stub.NextT("hello");
        await Until(() => _client.State == RelayClient.Status.Connected);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true }));
        await _stub.Next(IsEnvelope);

        for (var i = 0; i < 30; i++)
            _client.OnScanned([new RelaySession("s1", "claude", "proj", "/c", i % 2 == 0 ? "generating" : "idle", null, null)]);
        var seqs = new List<long>();
        for (var i = 0; i < 30; i++)
            seqs.Add(OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity).GetProperty("seq").GetInt64());
        Assert.Equal(Enumerable.Range(2, 30).Select(i => (long)i), seqs);
        // CB-323: the burst also changes the activity snapshot, and its 2 s
        // debounce asks for exactly one wait — the burst's first change defers,
        // the other 29 ride that deferral. Pacing 30 frames past a burst of 10
        // would ask for about twenty, so at most one short wait still says
        // pacing was off.
        Assert.True(waits.Count(w => w < TimeSpan.FromMinutes(1)) <= 1, string.Join(", ", waits));
    }

    // CB-314 #11244: in the two-process end to end, the probe's PairRequested
    // continuation ran inline on the client's read loop and blocked there,
    // so a forwarded resync was never read while deltas kept flowing. Events
    // now come off a serial queue; a handler that never returns must not
    // stop the client reading.
    [Fact]
    public async Task A_handler_that_never_returns_does_not_stop_the_client_reading()
    {
        var identity = Identity();
        var client = Client(identity);
        using var release = new ManualResetEventSlim();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PairRequested += _ => { stuck.TrySetResult(); release.Wait(); };  // never returns until the end of the test
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        var offer = await client.BeginPairingAsync();

        var phone = new Phone("ph_00000000000000c3", GenerateKeyPair(), GenerateKeyPair());
        var q = offer.QrText[(offer.QrText.IndexOf('?') + 1)..].Split('&').Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        var body = $"{{\"t\":\"pair.request\",\"phone_id\":\"{phone.Id}\",\"name\":\"P\",\"id_pub\":\"{Hex(phone.IdKey.Public)}\",\"ka_pub\":\"{Hex(phone.KaKey.Public)}\"}}";
        var ct = Seal(PairKey(FromBase64Url(q["s"])!, q["o"], q["d"], phone.Id), Nonce(PhoneToDesktop, 0, 0), Encoding.UTF8.GetBytes(body), Aad(phone.Id, q["d"], "pair"));
        await _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "x", from = phone.Id, to = q["d"], ts = 0, @class = "pair", push = "none", ck = "", ct, offer = q["o"] }));
        await stuck.Task.WaitAsync(TimeSpan.FromSeconds(10));                 // the handler is now stuck

        await _stub.Send("""{"t":"ping"}""");
        await _stub.NextT("pong");                                            // still reading
        release.Set();
    }

    [Fact]
    public async Task Notes_reach_the_logged_event()
    {
        var client = Client(Identity());
        var notes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        client.Logged += notes.Enqueue;
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await _stub.Send("""{"t":"resync","peer_id":"ph_nobody"}""");
        await Until(() => notes.Contains("resync for ph_nobody ignored: not an online paired phone (not paired)"));
    }

    // CB-337 (R4): the next hang has to fail naming the await it was stuck in.
    [Fact]
    public async Task A_bounded_await_that_never_completes_fails_naming_itself()
    {
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            RelayStub.Bounded("a stuck thing", TimeSpan.FromMilliseconds(100), ct => Task.Delay(Timeout.Infinite, ct)));
        Assert.Contains("a stuck thing", ex.Message);
        await RelayStub.Bounded("a quick thing", TimeSpan.FromSeconds(10), _ => Task.CompletedTask);   // control: an await that completes is untouched
    }

    // CB-337 (R4): a reply stuck inside a session used to end that session in
    // Handle's catch, and the test failed later at a bare timeout that never
    // mentioned the stub. It is now recorded and rethrown, named, on dispose.
    [Fact]
    public async Task A_reply_stuck_inside_a_session_surfaces_naming_the_await()
    {
        await using var stub = new RelayStub { IoDeadline = TimeSpan.FromMilliseconds(200) };
        stub.BeforeReply = ct => Task.Delay(Timeout.Infinite, ct);
        lock (stub.ValidTokens) stub.ValidTokens.Add("tok");
        using var bare = new ClientWebSocket();
        await bare.ConnectAsync(new Uri($"ws://127.0.0.1:{stub.Base.Port}/v1/socket"), CancellationToken.None);
        await bare.SendAsync(Encoding.UTF8.GetBytes("""{"t":"hello","token":"tok"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        await Until(() => !stub.Faults.IsEmpty);
        var ex = await Assert.ThrowsAsync<TimeoutException>(async () => await stub.DisposeAsync());
        Assert.Contains("reply welcome", ex.Message);
    }

    // CB-337: pins the event's signature. A handler that runs late is handed
    // the state that was raised, not whatever State has become by then. The
    // welcome is applied on the event pump itself, so only changes made by the
    // run loop can overtake a held pump; a refused token makes it change State
    // twice more (Registering, then Connecting again) while the first event is
    // still being held, so a handler that read State late would see Connecting
    // for all of them.
    [Fact]
    public async Task StateChanged_carries_the_state_that_was_raised_even_when_the_pump_is_behind()
    {
        var identity = Identity();
        identity.Keys();
        identity.SetRegistration("dsk_stub000000000001", "stale");   // refused, re-registered, reconnected
        var client = Client(identity);
        var states = new List<RelayClient.Status>();
        using var gate = new ManualResetEventSlim();
        client.StateChanged += _ => gate.Wait(TimeSpan.FromSeconds(10));
        client.StateChanged += s => { lock (states) states.Add(s); };
        try
        {
            client.Start();
            Assert.Equal("stale", (await _stub.NextT("hello")).GetProperty("token").GetString());
            Assert.Equal("token-1", (await _stub.NextT("hello")).GetProperty("token").GetString());   // Connecting again; Registering still queued
            lock (states) Assert.Empty(states);
        }
        finally { gate.Set(); }
        await Until(() => { lock (states) return states.Count >= 4; });
        lock (states) Assert.Equal(
            [RelayClient.Status.Connecting, RelayClient.Status.Registering, RelayClient.Status.Connecting, RelayClient.Status.Connected], states);
    }

    // CB-337: a socket accepted while the desktop's hello is in flight used to
    // take the desktop's welcome, because the stub answered on its newest
    // socket instead of the one the hello came in on.
    [Fact]
    public async Task A_second_socket_that_never_says_hello_does_not_take_the_welcome()
    {
        var release = new TaskCompletionSource();
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = TimeSpan.FromMinutes(5), Silence = TimeSpan.FromMinutes(5),
            MinBackoff = TimeSpan.FromMilliseconds(20), MaxBackoff = TimeSpan.FromMilliseconds(100),
        };
        _client = new RelayClient(Identity(), options, new HeldHello(new WebSocketRelayTransport(), release.Task));
        _client.Start();
        // Open for the whole test: closing it early would clear the old stub's
        // idea of the newest socket and hide the bug this pins.
        using var other = new ClientWebSocket();
        try
        {
            await Until(() => Volatile.Read(ref _stub.Connections) == 1);   // the desktop's socket, its hello held back
            await other.ConnectAsync(new Uri($"ws://127.0.0.1:{_stub.Base.Port}/v1/socket"), CancellationToken.None);
            await Until(() => Volatile.Read(ref _stub.Connections) == 2);   // a second socket, newest now
        }
        finally { release.TrySetResult(); }
        await _stub.NextT("hello");
        await Until(() => _client.State == RelayClient.Status.Connected);
    }

    // CB-337: frames a test sends go to the desktop that said hello, however
    // many sockets have been accepted since.
    [Fact]
    public async Task Frames_the_test_sends_go_to_the_desktop_that_said_hello()
    {
        var client = Client(Identity());
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        using var other = new ClientWebSocket();
        await other.ConnectAsync(new Uri($"ws://127.0.0.1:{_stub.Base.Port}/v1/socket"), CancellationToken.None);
        await Until(() => Volatile.Read(ref _stub.Connections) == 2);
        await _stub.Send("""{"t":"ping"}""");
        await _stub.NextT("pong");
    }

    private sealed class HeldHello(IRelayTransport inner, Task release) : IRelayTransport
    {
        public async Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token) => new Held(await inner.ConnectAsync(uri, token), release);

        private sealed class Held(IRelaySocket inner, Task release) : IRelaySocket
        {
            public async Task SendAsync(string frame, CancellationToken token) { await release.WaitAsync(token); await inner.SendAsync(frame, token); }
            public Task<string?> ReceiveAsync(CancellationToken token) => inner.ReceiveAsync(token);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_handler_that_throws_does_not_end_later_events()
    {
        var identity = Identity();
        var client = Client(identity);
        // One handler that throws on its first call and counts after that:
        // the pump has to survive the throw for the later calls to happen.
        var calls = 0;
        client.StateChanged += _ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("a handler bug");
        };
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await Until(() => Volatile.Read(ref calls) >= 3);                     // Registering (threw), Connecting, Connected
        await client.StopAsync();
        await Until(() => client.State == RelayClient.Status.Off);
    }

    [Fact]
    public async Task Remove_sends_revoke_and_unlink_to_the_relay()
    {
        var identity = Identity();
        identity.Keys();
        var phone = PairInto(identity);
        var client = Client(identity);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true }));
        await _stub.Next(IsEnvelope);                              // the roster

        client.Remove(phone.Id);
        var revoke = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal("pair.revoke", revoke.GetProperty("t").GetString());
        Assert.Equal(phone.Id, (await _stub.NextT("unlink")).GetProperty("peer_id").GetString());
        Assert.Empty(client.Phones);
    }

    [Fact]
    public async Task A_refused_token_re_registers_with_the_same_identity_and_reconnects()
    {
        var identity = Identity();
        var keys = identity.Keys();
        identity.SetRegistration("dsk_stub000000000001", "stale");
        var client = Client(identity);
        client.Start();

        Assert.Equal("stale", (await _stub.NextT("hello")).GetProperty("token").GetString());
        Assert.Equal("token-1", (await _stub.NextT("hello")).GetProperty("token").GetString());
        await Until(() => client.State == RelayClient.Status.Connected);
        Assert.Equal(1, _stub.Registrations);
        Assert.Equal(Hex(keys.Identity.Public), _stub.LastIdPub);   // same identity key
    }

    [Fact]
    public async Task A_refused_version_stops_trying_and_says_why()
    {
        _stub.HelloCode = "version";
        var client = Client(Identity());
        client.Start();
        await Until(() => client.State == RelayClient.Status.Refused);
        Assert.Contains("version", client.LastError);
        var connections = _stub.Connections;
        await Task.Delay(300);
        Assert.Equal(connections, _stub.Connections);               // no retry loop
    }

    [Fact]
    public async Task A_dropped_or_closed_connection_reconnects()
    {
        var client = Client(Identity());
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await _stub.DropConnection();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await _stub.CloseConnection();
        await _stub.NextT("hello");
        Assert.True(_stub.Connections >= 3);
    }

    [Fact]
    public async Task A_close_against_a_peer_that_never_answers_gives_up_within_its_bound()
    {
        var returned = WebSocketRelayTransport.CloseBounded(ct => Task.Delay(Timeout.Infinite, ct), TimeSpan.FromMilliseconds(100));
        await returned.WaitAsync(TimeSpan.FromSeconds(10));   // a hang fails here, not at the host
    }

    [Fact]
    public async Task A_close_that_ignores_its_token_still_gives_up_within_its_bound()
    {
        // CB-336: the token is not a bound when the close never looks at it.
        var returned = WebSocketRelayTransport.CloseBounded(_ => new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(100));
        await returned.WaitAsync(TimeSpan.FromSeconds(10));   // a hang fails here, not at the host
    }

    private sealed class SendIgnoresToken(IRelayTransport inner) : IRelayTransport
    {
        public async Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token) => new Socket(await inner.ConnectAsync(uri, token));

        private sealed class Socket(IRelaySocket inner) : IRelaySocket
        {
            public Task SendAsync(string frame, CancellationToken token) => new TaskCompletionSource().Task;   // never completes, never looks at token
            public Task<string?> ReceiveAsync(CancellationToken token) => inner.ReceiveAsync(token);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stopping_a_client_whose_writer_is_stuck_in_a_send_returns_within_its_bound()
    {
        // CB-336: the connection's wind-down waited on the writer with no bound.
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = TimeSpan.FromMinutes(5),
            Silence = TimeSpan.FromMinutes(5),
            MinBackoff = TimeSpan.FromMilliseconds(20),
            MaxBackoff = TimeSpan.FromMilliseconds(100),
            WinddownTimeout = TimeSpan.FromMilliseconds(200),
        };
        _client = new RelayClient(Identity(), options, new SendIgnoresToken(new WebSocketRelayTransport()));
        _client.Start();
        await Until(() => _stub.Connections >= 1);
        await _client.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));   // a hang fails here, not at the host
    }

    private sealed class SendFailsWhenReleased(IRelayTransport inner, TaskCompletionSource send) : IRelayTransport
    {
        public async Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token) => new Socket(await inner.ConnectAsync(uri, token), send);

        private sealed class Socket(IRelaySocket inner, TaskCompletionSource send) : IRelaySocket
        {
            public Task SendAsync(string frame, CancellationToken token) => send.Task;   // ignores the token
            public Task<string?> ReceiveAsync(CancellationToken token) => inner.ReceiveAsync(token);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_abandoned_writer_that_faults_with_ObjectDisposed_raises_no_unobserved_exception()
    {
        // CB-336: after the wind-down gives up on a stuck send, the socket is
        // disposed and the send may fault with ObjectDisposedException. That
        // fault belongs to a task nobody awaits any more; it must be filtered,
        // not left to surface as an unobserved task exception.
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unobserved = new List<Exception>();
        void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e) { lock (unobserved) unobserved.AddRange(e.Exception.Flatten().InnerExceptions); }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
            {
                PingInterval = TimeSpan.FromMinutes(5),
                Silence = TimeSpan.FromMinutes(5),
                MinBackoff = TimeSpan.FromMilliseconds(20),
                MaxBackoff = TimeSpan.FromMilliseconds(100),
                WinddownTimeout = TimeSpan.FromMilliseconds(200),
            };
            _client = new RelayClient(Identity(), options, new SendFailsWhenReleased(new WebSocketRelayTransport(), send));
            _client.Start();
            await Until(() => _stub.Connections >= 1);
            await _client.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));   // wind-down timed out and moved on

            send.SetException(new ObjectDisposedException("ws"));            // the stuck send faults after the timeout
            await Task.Delay(100);
            for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            lock (unobserved) Assert.DoesNotContain(unobserved, e => e is ObjectDisposedException { ObjectName: "ws" });   // ours; other tests' stubs may report their own
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }
    }

    [Fact]
    public async Task A_close_that_fails_is_given_up_quietly()
    {
        await WebSocketRelayTransport.CloseBounded(_ => throw new WebSocketException("gone"), TimeSpan.FromSeconds(10));
        await WebSocketRelayTransport.CloseBounded(_ => throw new ObjectDisposedException("ws"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_close_cancelled_by_someone_else_is_not_swallowed()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            WebSocketRelayTransport.CloseBounded(_ => throw new OperationCanceledException(), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_listener_close_that_never_returns_fails_naming_itself()
    {
        using var release = new ManualResetEventSlim();
        var stub = new RelayStub { IoDeadline = TimeSpan.FromMilliseconds(200), BeforeListenerClose = () => release.Wait(TimeSpan.FromSeconds(30)) };
        try
        {
            var ex = await Assert.ThrowsAsync<TimeoutException>(async () => await stub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("the listener's Close", ex.Message);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_socket_dispose_that_never_returns_gives_up_within_its_bound()
    {
        // CB-378: ClientWebSocket.Dispose is synchronous.
        using var release = new ManualResetEventSlim();
        try
        {
            await WebSocketRelayTransport.DisposeBounded(() => release.Wait(TimeSpan.FromSeconds(30)), TimeSpan.FromMilliseconds(100))
                .WaitAsync(TimeSpan.FromSeconds(10));   // a hang fails here, not at the host
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Disposing_a_client_whose_stop_never_finishes_throws_naming_it_within_its_bound()
    {
        // CB-378: Dispose's StopAsync wait. A send that ignores its token and a
        // wind-down longer than the dispose bound keep StopAsync pending.
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = TimeSpan.FromMinutes(5),
            Silence = TimeSpan.FromMinutes(5),
            WinddownTimeout = TimeSpan.FromSeconds(30),
            DisposeTimeout = TimeSpan.FromMilliseconds(200),
        };
        var client = new RelayClient(Identity(), options, new SendIgnoresToken(new WebSocketRelayTransport()));
        client.Start();
        await Until(() => _stub.Connections >= 1);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(client.Dispose).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("RelayClient.Dispose", ex.Message);
    }

    [Fact]
    public async Task A_stub_abort_that_never_returns_fails_naming_it()
    {
        // CB-378: the stub's synchronous Abort calls.
        using var release = new ManualResetEventSlim();
        var stub = new RelayStub { IoDeadline = TimeSpan.FromMilliseconds(200) };
        try
        {
            // A valid token and the welcome read back: the stub only addresses a
            // session after the welcome, so DropConnection has a session to abort
            // and the gate is certain to be reached, on any platform.
            lock (stub.ValidTokens) stub.ValidTokens.Add("tok");
            using var bare = new ClientWebSocket();
            await bare.ConnectAsync(new Uri($"ws://127.0.0.1:{stub.Base.Port}/v1/socket"), CancellationToken.None);
            await bare.SendAsync(Encoding.UTF8.GetBytes("""{"t":"hello","token":"tok"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[4096];
            using var read = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var welcome = await bare.ReceiveAsync(buffer, read.Token);
            Assert.Contains("welcome", Encoding.UTF8.GetString(buffer, 0, welcome.Count));
            stub.BeforeAbort = () => release.Wait(TimeSpan.FromSeconds(30));
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => stub.DropConnection().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("DropConnection's abort", ex.Message);
        }
        finally { release.Set(); stub.BeforeAbort = null; try { await stub.DisposeAsync(); } catch (TimeoutException) { } }
    }

    [Fact]
    public async Task A_relay_that_is_down_is_retried_with_backoff()
    {
        _stub.AcceptSockets = false;
        var client = Client(Identity());
        client.Start();
        await Until(() => client.LastError is not null && _stub.Requests.Count(r => r == "GET /v1/socket") >= 2);
        Assert.Equal(RelayClient.Status.Connecting, client.State);
        _stub.AcceptSockets = true;
        await Until(() => client.State == RelayClient.Status.Connected);
    }

    // Two tests, not one: they used to share a 600 ms silence window, and on a
    // loaded CI runner the window closed before the stub's ping went out, so
    // the client had already (correctly) dropped the socket. Each now checks
    // one thing with nothing racing it.
    [Fact]
    public async Task We_ping_on_our_interval_and_answer_the_relays_ping()
    {
        var client = Client(Identity(), ping: TimeSpan.FromMilliseconds(150), silence: TimeSpan.FromMinutes(5));
        client.Start();
        await _stub.NextT("hello");
        await _stub.NextT("ping");                                 // our heartbeat
        await _stub.Send("""{"t":"ping"}""");
        await _stub.NextT("pong");                                 // and an answer to theirs
        Assert.Equal(1, _stub.Connections);
    }

    [Fact]
    public async Task Silence_longer_than_the_limit_ends_the_socket_and_reconnects()
    {
        // The stub never speaks unprompted and we send no pings in the window,
        // so the silence limit is the only thing that can end the socket.
        var client = Client(Identity(), ping: TimeSpan.FromMinutes(5), silence: TimeSpan.FromMilliseconds(300));
        client.Start();
        await _stub.NextT("hello");
        await _stub.NextT("hello", seconds: 10);
        Assert.True(_stub.Connections >= 2);
    }

    [Fact]
    public async Task An_oversized_frame_ends_the_connection_and_a_binary_one_is_ignored()
    {
        var client = Client(Identity());
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);

        await _stub.SendRaw([1, 2, 3], WebSocketMessageType.Binary);
        await _stub.Send("""{"t":"ping"}""");
        await _stub.NextT("pong");                                 // still the same, healthy connection
        Assert.Equal(1, _stub.Connections);

        await _stub.SendRaw(Encoding.UTF8.GetBytes(new string('x', WebSocketRelayTransport.MaxFrame + 10)), WebSocketMessageType.Text);
        await _stub.NextT("hello");
        await Until(() => client.LastError?.Contains("64 KB") == true);
    }

    [Fact]
    public async Task A_pair_request_reaches_the_ui_event_and_allow_links()
    {
        var identity = Identity();
        var client = Client(identity);
        client.Start();
        await _stub.NextT("hello");
        await Until(() => client.State == RelayClient.Status.Connected);
        var offer = await client.BeginPairingAsync();

        RelayLink.PairRequest? asked = null;
        client.PairRequested += r => asked = r;
        var phone = new Phone("ph_00000000000000c2", GenerateKeyPair(), GenerateKeyPair());
        var q = offer.QrText[(offer.QrText.IndexOf('?') + 1)..].Split('&').Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        var pairKey = PairKey(FromBase64Url(q["s"])!, q["o"], q["d"], phone.Id);
        var body = $"{{\"t\":\"pair.request\",\"phone_id\":\"{phone.Id}\",\"name\":\"QA iPhone\",\"id_pub\":\"{Hex(phone.IdKey.Public)}\",\"ka_pub\":\"{Hex(phone.KaKey.Public)}\"}}";
        var ct = Seal(pairKey, Nonce(PhoneToDesktop, 0, 0), Encoding.UTF8.GetBytes(body), Aad(phone.Id, q["d"], "pair"));
        await _stub.Send(JsonSerializer.Serialize(new { v = 2, id = "x", from = phone.Id, to = q["d"], ts = 0, @class = "pair", push = "none", ck = "", ct, offer = q["o"] }));
        await Until(() => asked is not null);
        Assert.Equal("QA iPhone", asked!.Name);

        client.Allow(asked);
        await _stub.Next(e => IsEnvelope(e) && e.GetProperty("class").GetString() == "pair");
        Assert.Equal(phone.Id, (await _stub.NextT("link")).GetProperty("phone_id").GetString());
        var roster = OpenAsPhone(await _stub.Next(IsEnvelope), phone, identity);
        Assert.Equal("roster", roster.GetProperty("t").GetString());

        client.Deny(asked);                                        // stale: harmless
        Assert.Single(client.Phones);
    }
}

/// <summary>
/// CB-314: RelayClient against a relay that answers HTTP wrongly, through a
/// fake handler — every malformed answer must surface as a RelayHttpException
/// the UI can show, never as a crash or a half-registered identity.
/// </summary>
public class RelayClientHttpTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-relay-http-" + Guid.NewGuid());

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class MemoryStore : IRelaySecretStore
    {
        private readonly Dictionary<string, byte[]> _items = new();
        public string? Protect(string name, byte[] secret) { _items[name] = secret; return "mem:" + name; }
        public byte[]? Unprotect(string reference) => _items.TryGetValue(reference[4..], out var v) ? v : null;
        public void Forget(string reference) { }
    }

    private sealed class Canned(Func<HttpRequestMessage, int, (int Status, string Body)> answer) : HttpMessageHandler
    {
        private int _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answer(request, _calls++);
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }

    private sealed class NeverConnects : IRelayTransport
    {
        public Task<IRelaySocket> ConnectAsync(Uri uri, CancellationToken token) => throw new IOException("unreachable in this test");
    }

    private (RelayClient Client, RelayIdentity Identity) New(Func<HttpRequestMessage, int, (int, string)> answer, bool registered = false)
    {
        var identity = new RelayIdentity(_dir, new MemoryStore());
        identity.Keys();
        if (registered) identity.SetRegistration("dsk_x", "tok");
        var client = new RelayClient(identity, new RelayClient.Options(new Uri("https://relay.example"), "win", "1", "M"),
            new NeverConnects(), new Canned(answer), () => DateTimeOffset.UtcNow, (t, ct) => Task.Delay(t, ct));
        return (client, identity);
    }

    [Theory]
    [InlineData(500, "{}", "answered 500")]
    [InlineData(200, "[1]", "not an object")]
    [InlineData(200, "{}", "no challenge")]
    [InlineData(200, """{"challenge":7}""", "no challenge")]
    [InlineData(200, """{"challenge":"A"}""", "not base64url")]
    public async Task A_bad_first_registration_answer_is_a_relay_error(int status, string body, string message)
    {
        var (client, identity) = New((_, _) => (status, body));
        var ex = await Assert.ThrowsAsync<RelayHttpException>(() => client.BeginPairingAsync());
        Assert.Contains(message, ex.Message);
        Assert.Null(identity.DeviceId);
        client.Dispose();
    }

    [Theory]
    [InlineData("""{"token":"t"}""", "no device id")]
    [InlineData("""{"device_id":"dsk_1"}""", "no token")]
    public async Task A_bad_second_registration_answer_registers_nothing(string second, string message)
    {
        var (client, identity) = New((_, call) => call == 0 ? (200, """{"challenge":"AAAA"}""") : (200, second));
        var ex = await Assert.ThrowsAsync<RelayHttpException>(() => client.BeginPairingAsync());
        Assert.Contains(message, ex.Message);
        Assert.Null(identity.Token);
        client.Dispose();
    }

    [Theory]
    [InlineData("""{"expires_at":1794111792}""", "no id")]
    [InlineData("""{"offer_id":"off_1"}""", "no expiry")]
    public async Task A_bad_offer_answer_is_a_relay_error(string body, string message)
    {
        var (client, _) = New((_, _) => (200, body), registered: true);
        var ex = await Assert.ThrowsAsync<RelayHttpException>(() => client.BeginPairingAsync());
        Assert.Contains(message, ex.Message);
        client.Dispose();
    }

    [Fact]
    public async Task Stopping_during_backoff_returns_promptly()
    {
        var identity = new RelayIdentity(_dir, new MemoryStore());
        identity.Keys();
        identity.SetRegistration("dsk_x", "tok");
        var backingOff = new TaskCompletionSource();
        var client = new RelayClient(identity, new RelayClient.Options(new Uri("https://relay.example"), "win", "1", "M"),
            new NeverConnects(), new Canned((_, _) => (500, "")), null,
            async (t, ct) => { backingOff.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
        client.Start();
        await backingOff.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("unreachable in this test", client.LastError);
        await RelayClientTests.StopBounded(client);
        Assert.Equal(RelayClient.Status.Off, client.State);
        client.Dispose();
    }
}

/// <summary>CB-314: RelayClient's pure helpers, no socket needed.</summary>
public class RelayClientHelperTests
{
    [Theory]
    [InlineData(null, "https://orbweaver-relay.uplifttech.org/")]
    [InlineData("", "https://orbweaver-relay.uplifttech.org/")]
    [InlineData("not a url", "https://orbweaver-relay.uplifttech.org/")]
    [InlineData("ftp://x.example/", "https://orbweaver-relay.uplifttech.org/")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    [InlineData("https://relay.example", "https://relay.example/")]
    public void Base_url_override_accepts_only_http_or_https(string? value, string expected) =>
        Assert.Equal(expected, RelayClient.BaseFrom(value).ToString());

    [Fact]
    public void Socket_uri_and_host_follow_the_base()
    {
        var https = new RelayClient.Options(new Uri("https://relay.example"), "mac", "1", "M");
        Assert.Equal("wss://relay.example/v1/socket", https.SocketUri.ToString());
        Assert.Equal("relay.example", https.RelayHost);
        var http = new RelayClient.Options(new Uri("http://127.0.0.1:5000"), "win", "1", "M");
        Assert.Equal("ws://127.0.0.1:5000/v1/socket", http.SocketUri.ToString());
        Assert.Equal("127.0.0.1:5000", http.RelayHost);
        Assert.Equal((TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(60)), (https.PingInterval, https.Silence));
    }

    [Theory]
    [InlineData("""{"t":"ping"}""", null)]
    [InlineData("""{"t":"pong"}""", null)]
    [InlineData("""{"t":"resync","peer_id":"ph_1"}""", "t=resync peer=ph_1")]
    [InlineData("""{"t":"presence","device_id":"ph_1","online":true}""", "t=presence peer=ph_1")]
    [InlineData("""{"t":"err","ref":"unlink","code":"rate_limited"}""", "t=err code=rate_limited")]
    [InlineData("""{"t":"ok","ref":"hello","code":"welcome"}""", "t=ok code=welcome")]
    [InlineData("""{"v":2,"from":"ph_1","to":"dsk_1","class":"pair","ct":"SECRET"}""", "envelope class=pair from=ph_1")]
    [InlineData("""{"hello":1}""", null)]
    [InlineData("""[1]""", null)]
    [InlineData("not json", null)]
    public void The_inbound_log_names_a_frame_without_its_payload(string frame, string? expected) =>
        Assert.Equal(expected, RelayClient.InboundKind(frame));

    // nadia's hostile-relay cases (PR #225): nothing a relay sends can forge
    // a log line, flood the log, or put a payload in it.
    [Fact]
    public void A_hostile_relay_cannot_forge_flood_or_smuggle_through_the_inbound_log()
    {
        var forged = RelayClient.InboundKind("""{"t":"x\nFAKE relay-in line: t=ok code=welcome"}""")!;
        Assert.Equal("t=other", forged);

        var flood = RelayClient.InboundKind(JsonSerializer.Serialize(new { t = "resync", peer_id = new string('a', 20_000) }))!;
        Assert.True(flood.Length < 100, $"{flood.Length} characters");
        Assert.EndsWith("…", flood);

        var smuggled = RelayClient.InboundKind("""{"v":2,"class":"SECRET-PAYLOAD-IN-CLASS","from":"c2VjcmV0/+==\n","ct":"x"}""")!;
        Assert.Equal("envelope class=other from=c2VjcmV0…", smuggled);
        Assert.DoesNotContain("\n", smuggled);
    }

    [Fact]
    public void Rate_limit_retries_back_off_from_a_quarter_second_with_jitter()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), RelayClient.RetryDelay(1, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(500 + 125), RelayClient.RetryDelay(2, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(4000 + 250), RelayClient.RetryDelay(9, 1));
    }

    [Fact]
    public void Backoff_doubles_to_its_ceiling()
    {
        var min = TimeSpan.FromSeconds(1);
        var max = TimeSpan.FromSeconds(60);
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60], Enumerable.Range(0, 8).Select(a => (int)RelayClient.Backoff(a, min, max).TotalSeconds));
        Assert.Equal(max, RelayClient.Backoff(1000, min, max));
    }

    [Theory]
    [InlineData("""{"expires_at":1794111792}""", 1794111792L)]
    [InlineData("""{"expires_at":"2026-11-08T08:00:00Z"}""", 1794124800L)]
    [InlineData("""{"expires_at":"soon"}""", null)]
    [InlineData("""{"expires_at":true}""", null)]
    [InlineData("""{}""", null)]
    public void Expiry_reads_unix_seconds_or_iso(string json, long? expected) =>
        Assert.Equal(expected, RelayClient.ExpiresAt(JsonDocument.Parse(json).RootElement)?.ToUnixTimeSeconds());
}
