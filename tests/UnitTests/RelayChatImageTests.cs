using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21 chat_image): the request, the transfer paced and queued behind any picture already
// going to the phone, and the refusal of a hash that was never offered.
public class RelayChatImageTests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, JsonElement Body)> Replies = [];
        public readonly List<(string Phone, string Hash, string Kind, JsonElement Body)> Images = [];
        public bool Accept = true;
        public Func<int, bool>? AcceptWindow;
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, J(plaintext))); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext)
        { lock (this) { Images.Add((phoneId, hash, "persona", J(plaintext))); return Accept; } }
        public bool ChatImageWindow(string phoneId, string hash, string plaintext)
        { lock (this) { Images.Add((phoneId, hash, "chat", J(plaintext))); return AcceptWindow?.Invoke(Images.Count) ?? Accept; } }
    }

    private sealed class Desk
    {
        public readonly Sent Sent = new();
        public readonly Dictionary<string, MusePictureOffer.Offered> Offers = new();
        public readonly List<TimeSpan> Delays = [];
        public Func<TimeSpan, Task>? OnDelay;
        public readonly RelayRemote Remote;
        public readonly List<string> Logs = [];

        public Desk(bool withSeam = true)
        {
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => DateTimeOffset.FromUnixTimeSeconds(1794111792),
                d => { lock (Delays) Delays.Add(d); return OnDelay?.Invoke(d) ?? Task.CompletedTask; },
                _ => throw new InvalidOperationException("no transcript"),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
                m => { lock (Logs) Logs.Add(m); })
            { ChatImages = withSeam ? (h => Offers.GetValueOrDefault(h)) : null }, Sent, new NonceWindow());
        }

        public MusePictureOffer.Offered Offer(int size, byte seed)
        {
            var bytes = new byte[size];
            Array.Fill(bytes, seed);
            var o = new MusePictureOffer.Offered(MusePictureOffer.HashOf(bytes), "image/jpeg", bytes);
            Offers[o.Hash] = o;
            return o;
        }
    }

    [Fact]
    public void A_chat_image_request_needs_a_well_formed_hash_and_is_a_known_type()
    {
        static RelayRequest? P(string json) => RelayRequests.Parse(JsonDocument.Parse(json).RootElement, "r");
        var hash = new string('0', 64);
        Assert.Equal(new ChatImageRequest("r", hash), P($$"""{"t":"chat_image","hash":"{{hash}}"}"""));
        Assert.Equal(new BadFrameRequest("r", null), P("""{"t":"chat_image"}"""));
        Assert.Equal(new BadFrameRequest("r", null), P("""{"t":"chat_image","hash":7}"""));
        Assert.Equal(new BadFrameRequest("r", null), P($$"""{"t":"chat_image","hash":"{{hash.ToUpperInvariant()}}A"}"""));
        Assert.Contains("chat_image", RelayRequests.Types);
    }

    [Fact]
    public async Task An_offered_picture_is_sent_in_order_at_the_image_pace_and_a_never_offered_hash_is_unknown_image()
    {
        var d = new Desk();
        var picture = d.Offer(200_000, 7);
        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", picture.Hash));
        Assert.All(d.Sent.Images, i => Assert.Equal(("ph", picture.Hash, "chat"), (i.Phone, i.Hash, i.Kind)));
        var windows = d.Sent.Images.Select(i => i.Body).ToList();
        Assert.True(windows.Count > 4);
        Assert.Equal(Enumerable.Range(0, windows.Count).Select(i => windows[i].GetProperty("from_byte").GetInt64()).Order(),
            windows.Select(w => w.GetProperty("from_byte").GetInt64()));
        Assert.Equal(windows.Count - 1, d.Delays.Count);          // paced between windows, not before the first
        Assert.All(d.Delays, x => Assert.Equal(RelayRemote.ImageWindowEvery, x));
        Assert.False(d.Remote.IsSendingImage("ph"));

        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r2", new string('b', 64)));
        var err = Assert.Single(d.Sent.Replies).Body;
        Assert.Equal(("err", "r2", "unknown_image"), (err.GetProperty("t").GetString(), err.GetProperty("ref").GetString(), err.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Without_the_seam_every_chat_image_is_unknown_image()
    {
        var d = new Desk(withSeam: false);
        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", new string('a', 64)));
        Assert.Equal("unknown_image", Assert.Single(d.Sent.Replies).Body.GetProperty("code").GetString());
        Assert.Empty(d.Sent.Images);
    }

    [Fact]
    public async Task A_second_request_queues_behind_the_picture_already_going_to_that_phone()
    {
        var d = new Desk();
        var a = d.Offer(80_000, 1);
        var b = d.Offer(80_000, 2);
        var gate = new TaskCompletionSource();
        Task? second = null;
        d.OnDelay = _ =>
        {
            if (second is null) second = d.Remote.HandleAsync("ph", [], new ChatImageRequest("r2", b.Hash));
            return Task.CompletedTask;
        };
        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", a.Hash));
        await second!;
        var order = d.Sent.Images.Select(i => i.Hash).ToList();
        var firstB = order.IndexOf(b.Hash);
        Assert.All(order.Take(firstB), h => Assert.Equal(a.Hash, h));
        Assert.All(order.Skip(firstB), h => Assert.Equal(b.Hash, h));
        gate.SetResult();
    }

    [Fact]
    public async Task A_picture_forgotten_while_queued_is_unknown_image_when_its_turn_comes()
    {
        var d = new Desk();
        var a = d.Offer(80_000, 1);
        var b = d.Offer(80_000, 2);
        Task? second = null;
        d.OnDelay = _ =>
        {
            if (second is null)
            {
                second = d.Remote.HandleAsync("ph", [], new ChatImageRequest("r2", b.Hash));
                d.Offers.Remove(b.Hash);
            }
            return Task.CompletedTask;
        };
        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", a.Hash));
        await second!;   // the second request runs on its own task; wait for it before judging what it sent
        Assert.DoesNotContain(d.Sent.Images, i => i.Hash == b.Hash);
        Assert.Equal("unknown_image", Assert.Single(d.Sent.Replies).Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_phone_that_goes_offline_or_a_link_that_sends_nothing_ends_the_transfer()
    {
        var d = new Desk();
        var a = d.Offer(200_000, 3);
        d.OnDelay = _ => { d.Remote.PhoneOffline("ph"); return Task.CompletedTask; };
        await d.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", a.Hash));
        Assert.Single(d.Sent.Images);
        Assert.Contains(d.Logs, l => l.Contains("abandoned") && l.Contains("phone offline") && l.StartsWith("chat_image"));

        var e = new Desk();
        var picture = e.Offer(200_000, 4);
        e.Sent.AcceptWindow = n => n < 2;
        await e.Remote.HandleAsync("ph", [], new ChatImageRequest("r1", picture.Hash));
        Assert.Equal(2, e.Sent.Images.Count);
        Assert.Contains(e.Logs, l => l.Contains("abandoned") && l.Contains("not sent"));
    }

    [Fact]
    public void A_sender_that_predates_chat_images_produces_nothing()
    {
        IRemoteSender old = new OldSender();
        Assert.False(old.ChatImageWindow("ph", "h", "{}"));
    }

    private sealed class OldSender : IRemoteSender
    {
        public void Reply(string phoneId, string? sessionId, string plaintext) { }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => true;
        public void Run(string phoneId, string sessionId, string plaintext) { }
    }
}
