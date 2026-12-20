using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

// CB-505 across its seams (frames-v19 refresh_usage): a phone's sealed request goes through a real ClientWebSocket
// and RelayStub into the real RelayClient, which answers it, makes the headless usage poll due on a Mac parked at
// the lock screen, and sends the usage frame back sealed — even when the reading has not changed, and only to the
// phone that asked unless it did. A real Codex rollout on disk is what the poll reads, and a settings file saying
// usage is off is the negative control. The unit suite owns the decisions; this owns the exchange.
[Collection("Settings")]
public class RelayRefreshUsageTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb505-int-" + Guid.NewGuid());
    private readonly string? _settingsDir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
    private RelayStub _stub = null!;
    private RelayClient? _client;
    private RelayIdentity? _identity;
    private Source _source = null!;

    // The real poller's per-home path over one temp $CODEX_HOME, counted.
    private sealed class Source(string codexHome) : IUsageSource
    {
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);
        public IReadOnlyList<AccountUsage> Read()
        {
            Interlocked.Increment(ref _reads);
            return CodexUsagePoller.ReadFrom([codexHome], DateTimeOffset.UtcNow, _ => null);
        }
    }

    // A token_count in the shape Codex writes (CodexUsageScanTests' capture),
    // with reset times in the future so neither window reads as expired.
    private string CodexHome()
    {
        var home = Path.Combine(_dir, "codex-home");
        var day = Path.Combine(home, "sessions", "2026", "11", "18");
        Directory.CreateDirectory(day);
        File.WriteAllText(Path.Combine(day, "rollout-locked.jsonl"),
            """
            {"timestamp":"2026-11-18T04:00:00.000Z","ordinal":183,"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":37,"window_minutes":300,"resets_at":4102444800},"secondary":{"used_percent":12,"window_minutes":10080,"resets_at":4102444800},"plan_type":"team"}}}
            """ + "\n");
        return home;
    }

    private sealed class MemoryStore : IRelaySecretStore
    {
        private readonly Dictionary<string, byte[]> _items = new();
        public string? Protect(string name, byte[] secret) { lock (_items) _items[name] = secret; return "mem:" + name; }
        public byte[]? Unprotect(string reference) { lock (_items) return _items.TryGetValue(reference[4..], out var v) ? v : null; }
        public void Forget(string reference) { }
    }

    private sealed record Phone(string Id, KeyPair IdKey, KeyPair KaKey);

    public Task InitializeAsync()
    {
        _stub = new RelayStub();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        RelayService.ResetHeadlessForTests();
        RelayService.UseForTests(null);
        RelayService.Factory = RelayService.RealClient;
        RelayService.UserConfigDirs = RelayService.DefaultUserConfigDirs;
        RelayService.DefaultPersona = RelayService.CachedDefaultPersona;
        try { if (_client is not null) await RelayClientTests.StopBounded(_client); }
        finally
        {
            _client?.Dispose();
            await _stub.DisposeAsync();
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _settingsDir);
            OrbweaverSettings.ReloadForTests();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // The settings file as it would be on the mini, written as text and read
    // back by the app's own loader rather than set through a setter.
    private void SettingsFile(bool relay, bool codexUsage)
    {
        var dir = Path.Combine(_dir, "settings");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"),
            $$"""{ "relayEnabled": {{(relay ? "true" : "false")}}, "accountUsageEnabled": false, "grokAccountUsageEnabled": false, "codexAccountUsageEnabled": {{(codexUsage ? "true" : "false")}} }""");
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();
    }

    private (Phone A, Phone B) Wire()
    {
        _identity = new RelayIdentity(Path.Combine(_dir, "relay"), new MemoryStore());
        _identity.Keys();
        var phone = new Phone("ph_00000000000000c9", GenerateKeyPair(), GenerateKeyPair());
        _identity.AddPhone(phone.Id, "Test iPhone", phone.IdKey.Public, phone.KaKey.Public);
        _stub.LinkPhone(phone.Id);
        var second = new Phone("ph_00000000000000ca", GenerateKeyPair(), GenerateKeyPair());
        _identity.AddPhone(second.Id, "Second iPhone", second.IdKey.Public, second.KaKey.Public);
        _stub.LinkPhone(second.Id);

        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Locked Mac")
        {
            MinBackoff = TimeSpan.FromMilliseconds(20),
            MaxBackoff = TimeSpan.FromMilliseconds(100),
        };
        RelayService.Factory = () => _client = new RelayClient(_identity, options, new WebSocketRelayTransport());
        RelayService.HeadlessScan = () => [];
        RelayService.HeadlessEvery = Timeout.InfiniteTimeSpan;
        RelayService.UserConfigDirs = () => [];
        RelayService.DefaultPersona = _ => null;

        _source = new Source(CodexHome());
        RelayService.UsageFactory = () => new HeadlessUsage(HeadlessUsage.Production(_source) with
        {
            OffThread = work => work(),
            RefreshGrok = () => throw new InvalidOperationException("no test may start Grok"),
        });
        RelayService.UsageFirstTick = Timeout.InfiniteTimeSpan;
        RelayService.UsageEvery = Timeout.InfiniteTimeSpan;
        return (phone, second);
    }

    private JsonElement OpenAsPhone(JsonElement envelope, Phone phone)
    {
        var ct = envelope.GetProperty("ct").GetString()!;
        var nonce = PeekNonce(ct)!.Value;
        var desktopId = envelope.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, _identity!.Keys().Agreement.Public), desktopId, phone.Id);
        var plain = Open(EpochKey(basis, nonce.Epoch), ct, Aad(desktopId, phone.Id, envelope.GetProperty("class").GetString()!), DesktopToPhone);
        Assert.NotNull(plain);
        return JsonDocument.Parse(Encoding.UTF8.GetString(plain!)).RootElement;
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


    private string RolloutPath => Path.Combine(_dir, "codex-home", "sessions", "2026", "11", "18", "rollout-locked.jsonl");

    // The rollout again with a different five-hour percentage: what a changed reading is.
    private void Reading(int percent) => File.WriteAllText(RolloutPath,
        """
        {"timestamp":"2026-11-18T04:00:00.000Z","ordinal":183,"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":PCT,"window_minutes":300,"resets_at":4102444800},"secondary":{"used_percent":12,"window_minutes":10080,"resets_at":4102444800},"plan_type":"team"}}}
        """.Replace("PCT", percent.ToString()) + "\n");

    private readonly Dictionary<string, ulong> _counters = new();

    // A sealed, unsigned action from a phone, as the iPhone sends it: the epoch-0 key of the pair, the next counter.
    private Task PhoneSends(Phone phone, string id, string body)
    {
        var desktopId = _identity!.DeviceId;
        var counter = _counters.GetValueOrDefault(phone.Id);
        _counters[phone.Id] = counter + 1;
        var basis = SessionBase(SharedSecret(phone.KaKey, _identity.Keys().Agreement.Public), desktopId, phone.Id);
        var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, counter), Encoding.UTF8.GetBytes(body), Aad(phone.Id, desktopId, "action"));
        return _stub.Send(JsonSerializer.Serialize(new { v = 2, id, from = phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
    }

    // Everything the desk sends, opened as the phone it was for, up to and including the first frame that
    // satisfies `stop`: the stream is ordered, so a frame that is not there before a later one never was.
    private async Task<List<(string To, JsonElement Body)>> Until(Phone a, Phone b, Func<string, JsonElement, bool> stop)
    {
        var seen = new List<(string, JsonElement)>();
        while (true)
        {
            var env = await _stub.Next(e => e.TryGetProperty("v", out _));
            var to = env.GetProperty("to").GetString()!;
            var body = OpenAsPhone(env, to == a.Id ? a : b);
            seen.Add((to, body));
            if (stop(to, body)) return seen;
        }
    }

    private async Task Online(params Phone[] phones)
    {
        RelayService.ServeEarly();
        await _stub.NextT("hello");
        await Until(() => _client!.State == RelayClient.Status.Connected);
        foreach (var p in phones)
        {
            await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = p.Id, online = true, last_seen = 1 }));
            await Until(() => _client!.IsOnline(p.Id));
        }
    }

    private static bool IsUsage(JsonElement b) => b.GetProperty("t").GetString() == "usage";
    private static bool IsReply(JsonElement b, string code) => b.TryGetProperty("code", out var c) && c.GetString() == code;

    [Fact]
    public async Task A_refresh_on_a_parked_Mac_sends_the_asking_phone_the_frame_though_nothing_changed_and_the_other_phone_none()
    {
        SettingsFile(relay: true, codexUsage: true);
        var (a, b) = Wire();
        await Online(a, b);

        RelayService.UsageFeed!.Tick();                                   // the poll's own first read: both phones hear it
        var first = await Until(a, b, (to, body) => IsUsage(body) && to == b.Id);
        var initial = first.Where(f => IsUsage(f.Body)).ToList();
        Assert.Equal(2, initial.Count);
        Assert.Equal(1, _source.Reads);
        Assert.Equal(1, _client!.UsageFramesSent);

        await PhoneSends(a, "01JCE0REFRESH0000000000001", """{"t":"refresh_usage"}""");
        var got = await Until(a, b, (to, body) => IsUsage(body) && to == a.Id);

        // ok refreshing first (no session id), then the frame, to A alone, from a second read of the same reading.
        Assert.Equal(["ok", "usage"], got.Select(g => g.Body.GetProperty("t").GetString()).ToArray());
        Assert.All(got, g => Assert.Equal(a.Id, g.To));
        Assert.Equal("""{"t":"ok","ref":"01JCE0REFRESH0000000000001","code":"refreshing"}""", got[0].Body.GetRawText());
        Assert.Equal(2, _source.Reads);
        Assert.Equal(1, _client.UsageFramesSent);                          // the tracker saw no change: the resend is not its frame
        Assert.Equal(_client.LatestUsageFrame, got[1].Body.GetRawText());   // the bytes the desk would send on a change

        // The barrier: A asks again at once and is refused; the stream is ordered, so nothing for B came before it.
        await PhoneSends(a, "01JCE0REFRESH0000000000002", """{"t":"refresh_usage"}""");
        var after = await Until(a, b, (_, body) => IsReply(body, "rate_limited"));
        Assert.Equal("""{"t":"err","ref":"01JCE0REFRESH0000000000002","code":"rate_limited"}""", after[^1].Body.GetRawText());
        Assert.DoesNotContain(after, f => f.To == b.Id);
        Assert.Equal(2, _source.Reads);                                    // a refused request starts no read
    }

    [Fact]
    public async Task A_refresh_that_finds_a_changed_reading_sends_every_phone_one_frame_and_the_asker_not_two()
    {
        SettingsFile(relay: true, codexUsage: true);
        var (a, b) = Wire();
        await Online(a, b);
        RelayService.UsageFeed!.Tick();
        await Until(a, b, (to, body) => IsUsage(body) && to == b.Id);

        Reading(41);
        await PhoneSends(a, "01JCE0REFRESH0000000000001", """{"t":"refresh_usage"}""");
        var usageFor = new HashSet<string>();
        var seen = await Until(a, b, (to, body) => IsUsage(body) && usageFor.Add(to) && usageFor.Count == 2);

        Assert.Equal(["ok", "usage"], seen.Where(f => f.To == a.Id).Select(f => f.Body.GetProperty("t").GetString()).ToArray());
        Assert.Equal(["usage"], seen.Where(f => f.To == b.Id).Select(f => f.Body.GetProperty("t").GetString()).ToArray());
        Assert.All(seen.Where(f => IsUsage(f.Body)), f => Assert.Contains("\"window_5h_pct\":41", f.Body.GetRawText()));
        Assert.Equal(2, _client!.UsageFramesSent);                          // the first poll's and this change's

        // The barrier: anything the refresh queued for A beyond that one frame would sit before this reply.
        await PhoneSends(a, "01JCE0REFRESH0000000000002", """{"t":"refresh_usage"}""");
        var after = await Until(a, b, (_, body) => IsReply(body, "rate_limited"));
        Assert.DoesNotContain(after, f => IsUsage(f.Body));
    }

    // The negative control: the same Mac with usage switched off says so, reads nothing and sends no frame.
    [Fact]
    public async Task A_refresh_on_a_Mac_with_usage_off_is_unavailable_and_reads_nothing()
    {
        SettingsFile(relay: true, codexUsage: false);
        var (a, b) = Wire();
        await Online(a, b);

        await PhoneSends(a, "01JCE0REFRESH0000000000001", """{"t":"refresh_usage"}""");
        var got = await Until(a, b, (_, body) => IsReply(body, "unavailable"));

        Assert.Equal("""{"t":"err","ref":"01JCE0REFRESH0000000000001","code":"unavailable","why":"Usage is switched off on this desk."}""", got[^1].Body.GetRawText());
        Assert.DoesNotContain(got, f => IsUsage(f.Body));
        Assert.Equal(0, _source.Reads);
        Assert.Equal(0, _client!.UsageFramesSent);

        // A refused request does not move the window, and an unavailable one is not "accepted": asking again is
        // answered unavailable again, never rate_limited.
        await PhoneSends(a, "01JCE0REFRESH0000000000002", """{"t":"refresh_usage"}""");
        var again = await Until(a, b, (to, body) => body.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String);
        Assert.Equal("unavailable", again[^1].Body.GetProperty("code").GetString());
    }

    // The caps frame a phone is sent on connect names both new caps.
    [Fact]
    public async Task A_phone_that_comes_online_is_told_the_desk_answers_interrupt_and_usage_refresh()
    {
        SettingsFile(relay: true, codexUsage: true);
        var (a, b) = Wire();
        await Online(a, b);
        RelayService.OnScanned([]);
        var caps = await Until(a, b, (_, body) => body.GetProperty("t").GetString() == "caps");
        var names = caps[^1].Body.GetProperty("caps").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.Contains("interrupt", names);
        Assert.Contains("usage_refresh", names);
    }
}
