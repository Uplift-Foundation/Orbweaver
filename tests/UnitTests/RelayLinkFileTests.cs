using Xunit;

namespace Orbweaver.Tests;

public partial class RelayLinkTests
{
    // CB-363 (frames-v24): a file window seals to the phone that asked, class chat, under Ck("file:" + ref), and is
    // dropped rather than queued for a phone that is unknown, offline, or a link that is not welcomed.
    [Fact]
    public void File_windows_seal_to_the_asking_phone_as_chat_under_the_file_ck()
    {
        var (link, _, phone, _, _) = Paired();
        var window = link.SendFileWindow(phone.Id, "01HZREF", """{"t":"file"}""").Single();
        Assert.Equal(("chat", RelayCrypto.Ck(RelayCrypto.CoalesceKey(phone.Base()), "file:01HZREF")),
            (J(window).GetProperty("class").GetString(), CkOf(window)));
        Assert.Equal("file", phone.OpenFromDesktop(window).GetProperty("t").GetString());

        Assert.Empty(link.SendFileWindow("ph_nobody", "R", "{}"));
        link.OnFrame(Presence(phone.Id, false));
        Assert.Empty(link.SendFileWindow(phone.Id, "R", "{}"));      // offline: dropped, never queued
        link.Disconnected();
        Assert.Empty(link.SendFileWindow(phone.Id, "R", "{}"));      // not welcomed
    }
}
