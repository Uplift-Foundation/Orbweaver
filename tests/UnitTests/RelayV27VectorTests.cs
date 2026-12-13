using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-530: the desk's half of frames-v27 (the relay forgets a phone), replayed against the committed
/// frames-v27-vectors.json, whose independent check is Orbweaver-Mobile's check_v27_vectors.py. Only what a desk
/// receives is the desk's to prove: each lifecycle row's `to` and `queued` frames for a desktop go through a real
/// RelayLink holding the phones that desk was linked to. An `err unlinked` (after its `presence`) drops that
/// phone and only that phone; an `ok unlink` settles the unlink the desk itself owed. The relay's HTTP route,
/// its snapshot store, and the apps' rules are the relay's and the phones' to prove and are not read here.
/// </summary>
public partial class RelayLinkTests
{
    private static readonly JsonElement V27 = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v27-vectors.json"))).RootElement;

    private const string DeskOfVectors = "dsk_5f3c9a0e1b7d2468";

    private FakePhone PairAs(RelayLink link, string id, string offerId)
    {
        var phone = new FakePhone(id);
        var offer = link.BeginPairing(offerId, _now.AddMinutes(5));
        RelayLink.PairRequest? asked = null;
        void Take(RelayLink.PairRequest r) => asked = r;
        link.PairRequested += Take;
        link.OnFrame(phone.Request(offer.QrText));
        link.PairRequested -= Take;
        link.Allow(asked!, "MacBook Pro");
        link.OnFrame(Okay);
        return phone;
    }

    public static IEnumerable<object[]> V27Lifecycle() =>
        V27.GetProperty("lifecycle").EnumerateArray().Select(r => new object[] { r.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(V27Lifecycle))]
    public void The_desks_frames_in_every_v27_lifecycle_row_drop_or_settle_exactly_the_phone_the_row_says(string name)
    {
        var row = V27.GetProperty("lifecycle").EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);
        var by = row.GetProperty("event").GetProperty("by").GetString()!;
        var frame = row.GetProperty("event").TryGetProperty("frame", out var fr) ? JsonDocument.Parse(fr.GetString()!).RootElement : default;
        var target = frame.ValueKind == JsonValueKind.Object ? frame.GetProperty("peer_id").GetString() : null;
        var stored = row.GetProperty("before").GetProperty("links").EnumerateArray()
            .Where(l => l[0].GetString() == DeskOfVectors).Select(l => l[1].GetString()!).ToList();

        var received = new List<string>();
        foreach (var bag in new[] { "to", "queued" })
            if (row.GetProperty(bag).TryGetProperty(DeskOfVectors, out var frames))
                received.AddRange(frames.EnumerateArray().Select(f => f.GetString()!));

        var (link, identity, _) = New();
        link.OnFrame(Welcome());
        var phones = stored.Select((id, i) => PairAs(link, id, "off_v27_" + i)).ToList();
        foreach (var p in phones) link.OnFrame(Presence(p.Id, online: true));
        var removed = new List<string>();
        link.PhoneRemoved += removed.Add;

        var desk = by == DeskOfVectors;
        if (desk) link.Remove(target!);                                                       // the unlink the desk owes and sent

        foreach (var f in received)
        {
            var j = JsonDocument.Parse(f).RootElement;
            if (T(f) == "presence")
            {
                // The relay's clock: compared by shape, then handled like any presence.
                Assert.Equal(JsonValueKind.Number, j.GetProperty("last_seen").ValueKind);
                Assert.False(j.GetProperty("online").GetBoolean());
            }
            link.OnFrame(f);
        }

        var unlinkedPeers = received.Where(f => T(f) == "err").Select(f => J(f).GetProperty("peer_id").GetString()!).ToList();
        Assert.Equal(unlinkedPeers.Where(stored.Contains), removed);                         // a drop per phone the desk held, no more
        foreach (var p in phones)
            Assert.Equal(!unlinkedPeers.Contains(p.Id) && !(desk && p.Id == target), identity.PhoneById(p.Id) is not null);
        if (desk) Assert.DoesNotContain(target!, link.PendingUnlinks);                        // `ok unlink` settled it
    }

    [Fact]
    public void A_v27_welcome_that_no_longer_lists_a_forgotten_phone_drops_it_for_a_desk_that_missed_the_frame()
    {
        // The offline-desk rows queue one `unlinked`; D2 is what covers the desk offline past the queue's 15 minutes.
        var row = V27.GetProperty("lifecycle").EnumerateArray().First(r => r.GetProperty("queued").TryGetProperty(DeskOfVectors, out _));
        var phoneId = row.GetProperty("before").GetProperty("links")[0][1].GetString()!;
        var (link, identity, _) = New();
        link.OnFrame(Welcome());
        PairAs(link, phoneId, "off_v27_q");
        link.Disconnected();
        link.OnFrame(Welcome());                                                              // the relay lists no link for it any more
        Assert.Null(identity.PhoneById(phoneId));
    }
}
