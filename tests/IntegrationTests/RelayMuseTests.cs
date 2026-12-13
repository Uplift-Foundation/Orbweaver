using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkiaSharp;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-521 round 2 (frames-v21) over a real socket against RelayStub: a paired phone is sent a Muse row only after it
/// says muse_rows, watches the chat (backfill numbered from 100000, an older page ending at its before), is offered a
/// picture and fetches it window by window to bytes that hash to the hash on the line, and sends through the desk's one
/// gate: switched off, confirmed, and unconfirmed, with a repeated ref never sent twice. The Muse gateway is a fake; the
/// relay, the sealing, the roster, the watch, the thread, the picture store and the send rule are the shipped code.
/// </summary>
public class RelayMuseTests : IAsyncLifetime
{
    private const string Main = "muse:main";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-relay-muse-" + Guid.NewGuid());
    private RelayStub _stub = null!;
    private RelayClient? _client;
    private ulong _counter;

    private sealed class MemoryStore : IRelaySecretStore
    {
        private readonly Dictionary<string, byte[]> _items = new();
        public string? Protect(string name, byte[] secret) { lock (_items) _items[name] = secret; return "mem:" + name; }
        public byte[]? Unprotect(string reference) { lock (_items) return _items.TryGetValue(reference[4..], out var v) ? v : null; }
        public void Forget(string reference) { }
    }

    private sealed record Phone(string Id, KeyPair IdKey, KeyPair KaKey);

    // A Muse gateway holding a conversation of `count` messages, the newest of which carries a picture.
    private sealed class FakeMuse : IMuseGateway
    {
        public readonly List<string> Events = new();
        public bool Unconfirmed;
        public int Streams;

        public FakeMuse(int count)
        {
            for (var i = 1; i <= count; i++)
            {
                var picture = i == count
                    ? ",\"resources\":[{\"kind\":\"image\",\"label\":\"chart\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/chart.png\"}]" : "";
                Events.Add($"{{\"event_name\":\"{(i % 2 == 1 ? "message.user" : "message.assistant")}\",\"seq\":{i},\"message_id\":\"id{i}\"," +
                           $"\"display_text\":\"line {i}\",\"reply_to_message_id\":\"\",\"occurred_at_ms\":1795930213903{picture}}}");
            }
        }

        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            // As Muse answers: at most 200 events whatever the limit, newest first, and `before_seq` as the cursor.
            var q = System.Web.HttpUtility.ParseQueryString(request.Path[(request.Path.IndexOf('?') + 1)..]);
            var limit = Math.Min(int.Parse(q["limit"]!), 200);
            var before = q["before_seq"] is { } b ? long.Parse(b) : long.MaxValue;
            var older = Events.Where(e => JsonDocument.Parse(e).RootElement.GetProperty("seq").GetInt64() < before).ToList();
            var slice = older.Skip(Math.Max(0, older.Count - limit)).ToList();
            var body = "{\"ok\":true,\"result\":{\"has_more\":" + (older.Count > limit ? "true" : "false") + ",\"chat_events\":[" + string.Join(",", slice) + "]}}";
            return Task.FromResult(new MuseReply(200, [], Encoding.UTF8.GetBytes(body)));
        }

        public async IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Streams);
            await Task.CompletedTask;
            if (Unconfirmed) yield break;
            yield return JsonDocument.Parse("{\"message_id\":\"sent1\"}").RootElement.Clone();
        }

        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoSubscription : IDisposable { public void Dispose() { } }

    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(300, 200, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(30, 90, 200));
            using var paint = new SKPaint { Color = SKColors.Yellow };
            canvas.DrawCircle(150, 100, 60, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public Task InitializeAsync() { _stub = new RelayStub(); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        try { if (_client is not null) await RelayClientTests.StopBounded(_client); }
        finally { _client?.Dispose(); await _stub.DisposeAsync(); }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Open(JsonElement envelope, Phone phone, RelayIdentity identity)
    {
        var ct = envelope.GetProperty("ct").GetString()!;
        var nonce = PeekNonce(ct)!.Value;
        var desktopId = envelope.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        var plain = RelayCrypto.Open(EpochKey(basis, nonce.Epoch), ct, Aad(desktopId, phone.Id, envelope.GetProperty("class").GetString()!), DesktopToPhone);
        Assert.NotNull(plain);
        return JsonDocument.Parse(Encoding.UTF8.GetString(plain!)).RootElement;
    }

    private static bool IsEnvelope(JsonElement e) => e.TryGetProperty("v", out _);

    private Task SendFrame(RelayIdentity identity, Phone phone, string id, string cls, string plaintext)
    {
        var desktopId = _stub.DeviceId;
        var basis = SessionBase(SharedSecret(phone.KaKey, identity.Keys().Agreement.Public), desktopId, phone.Id);
        var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, _counter++), Encoding.UTF8.GetBytes(plaintext), Aad(phone.Id, desktopId, cls));
        return _stub.Send(JsonSerializer.Serialize(new { v = 2, id, from = phone.Id, to = desktopId, ts = 0, @class = cls, push = "none", ck = "", ct }));
    }

    // The next frame the desk sends the phone that satisfies `match`, opened.
    private async Task<JsonElement> NextBody(Phone phone, RelayIdentity identity, Func<JsonElement, bool> match, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var left = (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds);
            if (left <= 0) throw new TimeoutException("no matching frame");
            var env = await _stub.Next(IsEnvelope, left);
            var body = Open(env, phone, identity);
            if (match(body)) return body.Clone();
        }
    }

    [Fact]
    public async Task A_phone_is_sent_a_muse_row_only_after_it_asks_and_watches_pages_fetches_a_picture_and_sends_through_the_one_gate()
    {
        // ---- the desk, with a fake Muse behind the real relay -----------------------------------------------------
        var muse = new FakeMuse(120);
        var sendOn = false;
        var pictures = new MusePictureOffer();
        var host = new MuseRemoteThreads(() => true, () => sendOn, _ => new MuseRemoteThread.Seams(
            () => muse, () => sendOn, () => "0123456789abcdef", () => "s", _ => new NoSubscription(), () => DateTime.UtcNow, Task.Delay,
            (_, _) => Task.FromResult(pictures.Add(Png())?.Hash),
            TimeSpan.FromSeconds(30), pictures.Pin, pictures.Unpin), pictures.ByHash);
        var remoteSeams = RelayClient.DefaultRemoteSeams(() => DateTimeOffset.UtcNow) with { Muse = host, ChatImages = pictures.ByHash };

        var identity = new RelayIdentity(_dir, new MemoryStore());
        identity.Keys();
        var phone = new Phone("ph_00000000000000d2", GenerateKeyPair(), GenerateKeyPair());
        identity.AddPhone(phone.Id, "Test iPhone", phone.IdKey.Public, phone.KaKey.Public);
        _stub.LinkPhone(phone.Id);
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = TimeSpan.FromMinutes(5), Silence = TimeSpan.FromMinutes(5),
            MinBackoff = TimeSpan.FromMilliseconds(20), MaxBackoff = TimeSpan.FromMilliseconds(100),
        };
        _client = new RelayClient(identity, options, new WebSocketRelayTransport(), remoteSeams: remoteSeams);
        _client.Start();
        await _stub.NextT("hello");
        var until = DateTime.UtcNow.AddSeconds(10);
        while (_client.State != RelayClient.Status.Connected) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = phone.Id, online = true, last_seen = 1 }));
        until = DateTime.UtcNow.AddSeconds(10);
        while (!_client.IsOnline(phone.Id)) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }

        var rows = new[] { new RelaySession("c1", "claude", "proj", "/c", "idle", null, null), new RelaySession(Main, "muse", "Muse", "", "idle", null, null) };
        var snapshot = new (string, SessionStatus)[] { ("c1", new SessionStatus { Cwd = "/c" }), (Main, new SessionStatus { Source = SessionSource.Muse, Title = "Muse" }) };

        // ---- a phone that never asked is sent no Muse row ----------------------------------------------------------
        _client.OnScanned(rows);
        await _client.OnStatuses(snapshot);
        var plain = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "roster" && b.GetProperty("sessions").GetArrayLength() > 0);
        Assert.Equal(["c1"], plain.GetProperty("sessions").EnumerateArray().Select(r => r.GetProperty("session_id").GetString()));

        // ---- it asks: prefs.ok and a fresh roster with the Muse row -----------------------------------------------
        await SendFrame(identity, phone, "p1", "pair", """{"t":"prefs","done_alerts":"all","amber_members":true,"muse_rows":true}""");
        await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "prefs.ok");
        var withMuse = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "roster" && b.GetProperty("sessions").GetArrayLength() > 1);
        Assert.Contains(withMuse.GetProperty("sessions").EnumerateArray(), r => r.GetProperty("session_id").GetString() == Main && r.GetProperty("cli").GetString() == "muse");

        // ---- watch: the backfill is numbered from 100000, its ok states the same total ----------------------------
        await SendFrame(identity, phone, "w1", "action", $$"""{"t":"watch","session_id":"{{Main}}"}""");
        var ok = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "ok" && b.GetProperty("ref").GetString() == "w1");
        Assert.Equal(("watching", 100050L), (ok.GetProperty("code").GetString(), ok.GetProperty("total").GetInt64()));
        var first = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "window");
        Assert.Equal((100000, 100050, false), (first.GetProperty("from_line").GetInt32(), first.GetProperty("total").GetInt32(), first.GetProperty("live").GetBoolean()));
        var lines = first.GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal("line 71", lines[0].GetProperty("text").GetString());

        // ---- a picture: the last line carries img (once the picture is ready) and the phone fetches it ------------
        string img = lines.Select(l => l.TryGetProperty("img", out var h) ? h.GetString()! : "").FirstOrDefault(h => h.Length > 0) ?? "";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (img.Length == 0 && DateTime.UtcNow < deadline)
        {
            var window = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "window");
            foreach (var l in window.GetProperty("lines").EnumerateArray())
                if (l.TryGetProperty("img", out var h)) img = h.GetString()!;
        }
        Assert.True(PersonaFrames.IsHash(img), "no line carried a picture hash");

        await SendFrame(identity, phone, "i1", "action", $$"""{"t":"chat_image","hash":"{{img}}"}""");
        var assembled = new List<byte>();
        long total = 0;
        while (total == 0 || assembled.Count < total)
        {
            var w = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "chat_image");
            Assert.Equal(assembled.Count, w.GetProperty("from_byte").GetInt64());
            total = w.GetProperty("bytes_total").GetInt64();
            var data = w.GetProperty("data").GetString()!;
            assembled.AddRange(Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/').PadRight((data.Length + 3) / 4 * 4, '=')));
        }
        Assert.Equal(img, Convert.ToHexString(SHA256.HashData(assembled.ToArray())).ToLowerInvariant());   // the bytes hash to the hash on the line
        using (var decoded = SKBitmap.Decode(assembled.ToArray())) Assert.Equal((300, 200), (decoded.Width, decoded.Height));

        // A hash this desk never offered is refused and reads nothing.
        await SendFrame(identity, phone, "i2", "action", $$"""{"t":"chat_image","hash":"{{new string('0', 64)}}"}""");
        var refused = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "err" && b.GetProperty("ref").GetString() == "i2");
        Assert.Equal("unknown_image", refused.GetProperty("code").GetString());

        // ---- an older page: the window ends at its before ----------------------------------------------------------
        await SendFrame(identity, phone, "w2", "action", $$"""{"t":"watch","session_id":"{{Main}}","before":100000}""");
        var older = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "window" && b.GetProperty("from_line").GetInt32() == 99950);
        Assert.Equal(50, older.GetProperty("lines").GetArrayLength());
        Assert.Equal("line 21", older.GetProperty("lines")[0].GetProperty("text").GetString());

        // ---- the gated send ---------------------------------------------------------------------------------------
        await SendFrame(identity, phone, "s1", "action", $$"""{"t":"input","session_id":"{{Main}}","text":"hello"}""");
        var off = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "err" && b.GetProperty("ref").GetString() == "s1");
        Assert.Equal(("send_failed", MuseSend.OffNote), (off.GetProperty("code").GetString(), off.GetProperty("why").GetString()));
        Assert.Equal(0, muse.Streams);                                           // nothing was sent while the switch was off

        sendOn = true;
        await SendFrame(identity, phone, "s2", "action", $$"""{"t":"input","session_id":"{{Main}}","text":"hello"}""");
        var sent = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "ok" && b.GetProperty("ref").GetString() == "s2");
        Assert.Equal("typed", sent.GetProperty("code").GetString());
        Assert.Equal(1, muse.Streams);
        // The same ref again is answered without sending again.
        await SendFrame(identity, phone, "s2", "action", $$"""{"t":"input","session_id":"{{Main}}","text":"hello"}""");
        await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "ok" && b.GetProperty("ref").GetString() == "s2");
        Assert.Equal(1, muse.Streams);

        muse.Unconfirmed = true;
        await SendFrame(identity, phone, "s3", "action", $$"""{"t":"input","session_id":"{{Main}}","text":"again"}""");
        var unconfirmed = await NextBody(phone, identity, b => b.GetProperty("t").GetString() == "err" && b.GetProperty("ref").GetString() == "s3");
        Assert.Equal(("send_unconfirmed", MuseSend.UnconfirmedNote), (unconfirmed.GetProperty("code").GetString(), unconfirmed.GetProperty("why").GetString()));
    }
}
