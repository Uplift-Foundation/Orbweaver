using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.PaperclipFx;

namespace Orbweaver.Tests;

// CB-524: a Paperclip roster row names the machine Paperclip runs on, so the phone can say so instead of naming
// whichever desktop relayed it.
[Collection("Settings")]
public class PaperclipHostTests
{
    private static PaperclipAgent Agent(string id) =>
        new(id, id, "r", "t", "idle", null, "paperclip_runner", "idle", PaperclipMark.None, null,
            [], null, null, null, null, null, Now.AddHours(-3),
            "http://127.0.0.1:3100/EX/agents/" + id, true, null, null, 5000, 0, null);

    [Theory]
    [InlineData("http://127.0.0.1:3100", "Warrens-Mini", "Warrens-Mini")]
    [InlineData("http://localhost:3100/", "Warrens-Mini", "Warrens-Mini")]
    [InlineData("http://[::1]:3100", "Warrens-Mini", "Warrens-Mini")]
    [InlineData("http://127.0.0.2:3100", "Warrens-Mini", "Warrens-Mini")]
    [InlineData("http://192.168.1.20:3100", "Warrens-Mini", "192.168.1.20")]
    [InlineData("https://paperclip.lan:3100/EX", "Warrens-Mini", "paperclip.lan")]
    [InlineData("studio.local:3100", "Warrens-Mini", "studio.local")]
    [InlineData("", "Warrens-Mini", null)]
    [InlineData(null, "Warrens-Mini", null)]
    [InlineData("http://:::", "Warrens-Mini", null)]
    [InlineData("http://localhost:3100", "", null)]
    public void The_host_is_this_machine_for_a_loopback_url_and_the_url_host_otherwise(string? url, string mine, string? expected) =>
        Assert.Equal(expected, PaperclipHost.Of(url, mine));

    [Fact]
    public void Current_reads_the_configured_url_and_names_this_machine_for_a_loopback_one()
    {
        var saved = OrbweaverSettings.PaperclipUrl;
        try
        {
            OrbweaverSettings.PaperclipUrl = "http://192.168.1.20:3100";
            Assert.Equal("192.168.1.20", PaperclipHost.Current());
            OrbweaverSettings.PaperclipUrl = "http://127.0.0.1:3100";
            Assert.Equal(MachineNames.Mine(), PaperclipHost.Current());
            OrbweaverSettings.PaperclipUrl = "";
            Assert.Null(PaperclipHost.Current());
        }
        finally { OrbweaverSettings.PaperclipUrl = saved; }
    }

    [Fact]
    public void The_scan_row_carries_the_host_and_is_blank_without_one()
    {
        var with = new PaperclipScan().Entries([Agent("a")], PaperclipLink.Connected, "t", "fold", Now, host: "paperclip.lan")[0].Status;
        Assert.Equal("paperclip.lan", with.PaperclipHost);
        var without = new PaperclipScan().Entries([Agent("a")], PaperclipLink.Connected, "t", "fold", Now)[0].Status;
        Assert.Null(without.PaperclipHost);
    }

    [Theory]
    [InlineData("Warrens-Mini")]   // a loopback URL resolved to this desktop's name
    [InlineData("192.168.1.20")]   // a LAN URL
    public void The_headless_rows_carry_the_host_onto_the_wire(string host)
    {
        PaperclipSessions.Publish([Agent("a")], PaperclipLink.Connected, "t");
        try
        {
            var kept = SessionManager.HeadlessPaperclipRows(new List<(string, SessionStatus)>(), Now, host);
            var rows = RelayRoster.Project(kept);
            Assert.Equal(host, Assert.Single(rows).Host);
            var json = JsonDocument.Parse(RelayRoster.RosterJson(1, rows)).RootElement.GetProperty("sessions")[0];
            Assert.Equal(host, json.GetProperty("host").GetString());
        }
        finally { PaperclipSessions.Publish([], PaperclipLink.Connected, ""); }
    }

    [Fact]
    public void A_row_with_no_host_writes_no_host_key_and_the_host_is_part_of_the_shape()
    {
        PaperclipSessions.Publish([Agent("a")], PaperclipLink.Connected, "t");
        try
        {
            var kept = SessionManager.HeadlessPaperclipRows(new List<(string, SessionStatus)>(), Now, "");
            var rows = RelayRoster.Project(kept);
            Assert.Null(Assert.Single(rows).Host);
            Assert.False(JsonDocument.Parse(RelayRoster.RosterJson(1, rows)).RootElement.GetProperty("sessions")[0].TryGetProperty("host", out _));
            Assert.False(rows[0].SameShape(rows[0] with { Host = "x" }));
        }
        finally { PaperclipSessions.Publish([], PaperclipLink.Connected, ""); }
    }
}
