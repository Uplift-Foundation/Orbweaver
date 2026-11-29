using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21): muse_chat and muse_send, sorted in with the rest, and one gate behind both.
[Collection("Settings")]
public class RelayMuseCapsTests : IDisposable
{
    private readonly Func<bool> _chat = RelayService.MuseChatAvailableSource;
    private readonly Func<bool> _send = RelayService.MuseSendEnabledSource;

    public void Dispose()
    {
        RelayService.MuseChatAvailableSource = _chat;
        RelayService.MuseSendEnabledSource = _send;
    }

    [Fact]
    public void The_names_are_sorted_in_byte_order_and_absent_without_muse()
    {
        Assert.Equal("""{"t":"caps","caps":["list_dir","muse_chat","muse_send","paperclip_chat",""" + MoreNames("paperclip_chat"),
            BrowseFrames.CapsFor(true, museChat: true, museSend: true));
        var without = BrowseFrames.CapsFor(true);
        Assert.DoesNotContain("muse_", without);
        Assert.Equal(BrowseFrames.CapsFor(true, museChat: false, museSend: false), without);
        Assert.Contains("\"list_dir\",\"muse_chat\",\"paperclip_chat\"", BrowseFrames.CapsFor(true, museChat: true));
    }

    private static string MoreNames(string after)
    {
        var all = BrowseFrames.CapsFor(true, museChat: true, museSend: true);
        return all[(all.IndexOf("\"paperclip_chat\",", StringComparison.Ordinal) + "\"paperclip_chat\",".Length)..];
    }

    [Fact]
    public void Send_needs_chat_and_the_one_send_gate_asked_now()
    {
        var gate = false;
        var chat = false;
        RelayService.MuseChatAvailableSource = () => chat;
        RelayService.MuseSendEnabledSource = () => gate;
        Assert.DoesNotContain("muse_", RelayService.CapsFrame());

        chat = true;
        Assert.Contains("muse_chat", RelayService.CapsFrame());
        Assert.DoesNotContain("muse_send", RelayService.CapsFrame());

        gate = true;
        Assert.Contains("muse_send", RelayService.CapsFrame());
        Assert.True(RelayService.MuseSendAvailable);

        chat = false;   // signed out with the switch on: neither name
        Assert.DoesNotContain("muse_", RelayService.CapsFrame());
        Assert.False(RelayService.MuseSendAvailable);
    }
}
