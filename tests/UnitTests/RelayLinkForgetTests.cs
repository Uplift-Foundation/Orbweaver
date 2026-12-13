using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-530: what the desktop does when the relay forgets a phone. A snapshot after
/// `ok link` (the relay stores none from a desk with no linked phone, so the first
/// link is when it can hold one), and a welcome whose `links` no longer lists a
/// stored phone drops it, because the `unlinked` frame that would have said so is
/// long gone.
/// </summary>
public partial class RelayLinkTests
{
    private const string Okay = """{"t":"ok","ref":"link","code":"linked"}""";

    // A second phone paired to the same desk, after Paired() made the first.
    private FakePhone PairAnother(RelayLink link, string id)
    {
        var phone = new FakePhone(id);
        var offer = link.BeginPairing("off_2", _now.AddMinutes(5));
        RelayLink.PairRequest? asked = null;
        link.PairRequested += r => asked = r;
        link.OnFrame(phone.Request(offer.QrText));
        link.Allow(asked!, "MacBook Pro");
        link.OnFrame(Okay);   // its link landed, so nothing is owed
        return phone;
    }

    [Fact]
    public void A_welcome_that_no_longer_lists_a_stored_phone_drops_it_and_keeps_the_one_it_lists()
    {
        var (link, identity, first, _, _) = Paired();
        link.OnFrame(Okay);
        var second = PairAnother(link, "ph_00000000000000b2");
        var removed = new List<string>();
        link.PhoneRemoved += removed.Add;

        link.Disconnected();
        link.OnFrame(Welcome(second.Id));

        Assert.Equal([first.Id], removed);
        Assert.Null(identity.PhoneById(first.Id));
        Assert.NotNull(identity.PhoneById(second.Id));
        // The dropped phone has no channel: its presence is ignored, the kept one's is answered.
        Assert.Empty(link.OnFrame(Presence(first.Id, online: true)));
        Assert.NotEmpty(link.OnFrame(Presence(second.Id, online: true)));
    }

    [Fact]
    public void A_welcome_that_lists_every_stored_phone_drops_nobody()
    {
        var (link, identity, phone, _, _) = Paired();
        link.OnFrame(Okay);
        var removed = new List<string>();
        link.PhoneRemoved += removed.Add;
        link.Disconnected();
        link.OnFrame(Welcome(phone.Id, "dsk_ignored_extra", "ph_00000000000000ff"));
        Assert.Empty(removed);
        Assert.NotNull(identity.PhoneById(phone.Id));
    }

    [Theory]
    [InlineData("""{"t":"ok","ref":"hello","code":"welcome"}""")]                       // an older relay: no links at all
    [InlineData("""{"t":"ok","ref":"hello","code":"welcome","links":"ph_x"}""")]       // not an array
    public void A_welcome_without_a_links_array_drops_nobody(string welcome)
    {
        var (link, identity, phone, _, _) = Paired();
        link.OnFrame(Okay);
        link.Disconnected();
        link.OnFrame(welcome);
        Assert.NotNull(identity.PhoneById(phone.Id));
    }

    [Fact]
    public void A_non_string_entry_in_links_is_ignored_and_does_not_keep_a_phone()
    {
        var (link, identity, phone, _, _) = Paired();
        link.OnFrame(Okay);
        link.Disconnected();
        link.OnFrame("""{"t":"ok","ref":"hello","code":"welcome","links":[5,null,{"a":1}]}""");
        Assert.Null(identity.PhoneById(phone.Id));
    }

    [Fact]
    public void A_pairing_whose_link_is_still_owed_is_not_dropped_by_a_welcome_that_cannot_list_it_yet()
    {
        // Paired() leaves the link owed: no `ok link` has come back.
        var (link, identity, phone, _, _) = Paired();
        link.OnFrame(Welcome());
        Assert.NotNull(identity.PhoneById(phone.Id));
        // Once the relay confirms it, the same unlisted welcome drops it: the guard is the owed link, not the phone.
        link.OnFrame(Okay);
        link.OnFrame(Welcome());
        Assert.Null(identity.PhoneById(phone.Id));
    }

    [Fact]
    public void An_ok_link_sends_a_snapshot_at_once_and_a_second_one_sends_the_next_seq()
    {
        var (link, _, _, _, _) = Paired(new RelayActivity.Tracker(Boot));
        var sent = link.OnFrame(Okay);
        Assert.Equal(["activity"], sent.Select(T));
        Assert.Equal(2, Activity(sent[0]).GetProperty("seq").GetInt64());     // the welcome in Paired() was seq 1, with no debounce in the way
        Assert.Equal(3, Activity(link.OnFrame(Okay).Single()).GetProperty("seq").GetInt64());
    }

    [Fact]
    public void An_ok_link_without_an_activity_tracker_sends_nothing()
    {
        var (link, _, _, _, _) = Paired();
        Assert.Empty(link.OnFrame(Okay));
    }
}
