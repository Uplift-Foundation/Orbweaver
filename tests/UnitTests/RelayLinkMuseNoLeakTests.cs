using Xunit;

namespace Orbweaver.Tests;

// CB-521: nothing a Muse chat says reaches RelayLink.Note, the log line every relay event writes. A Muse row carries
// a title, a hover line and a last-run summary, and a phone can send text to it; each is given a marker no real log
// line would hold, and the roster, a change to each field, a prefs flip and a send all run before the notes are read.
public partial class RelayLinkTests
{
    [Fact]
    public void No_muse_title_hover_line_summary_or_sent_text_reaches_a_relay_note()
    {
        const string title = "ZQTITLE7f31", detail = "ZQSNIP7f31", summary = "ZQSUM7f31", sent = "ZQSENT7f31", later = "ZQLATER7f31";
        var (link, _, phone, notes, _) = Paired();
        RosterIn(phone, link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"all","amber_members":true,"muse_rows":true}""")));

        RelaySession Row(string t, string d, string? sum, string state = "idle") =>
            new("muse:task:1", "muse", t, "", state, null, null, MuseKind: "cron", MuseDim: true, MuseDetail: d, MuseLastSummary: sum);

        var roster = RosterIn(phone, link.OnScan([Row(title, detail, summary)]));
        Assert.NotNull(roster);
        Assert.Contains(title, roster!.Value.ToString());   // control: the markers do travel to the phone

        link.OnScan([Row(title, later, summary, "generating")]);          // a delta, with a new hover line
        link.OnScan([Row(title + "2", later, summary + "2", "generating")]);   // a re-sent roster
        link.OnFrame(phone.Sealed("pair", "{\"t\":\"input\",\"ref\":\"r1\",\"session_id\":\"muse:task:1\",\"text\":\"" + sent + "\"}"));
        link.OnFrame(phone.Sealed("pair", """{"t":"prefs","done_alerts":"all"}"""));   // the rows go away again

        Assert.NotEmpty(notes);   // control: the link was writing notes
        foreach (var mark in new[] { title, detail, summary, sent, later })
            Assert.DoesNotContain(notes, n => n.Contains(mark, StringComparison.Ordinal));
    }
}
