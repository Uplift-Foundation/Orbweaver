using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: the mailbox watcher against real files and the operating system's own
// watcher. The speed of it (a message held 70 ms and 20 ms) was measured by hand and
// is written in TeamMailboxWatch's header; here the message stays until it is heard,
// so nothing depends on how busy the machine is.
public class TeamMailboxWatchDiskTests : IDisposable
{
    private readonly string _teams = Path.Combine(Path.GetTempPath(), "cb-teammailbox-" + Guid.NewGuid().ToString("N"));

    public TeamMailboxWatchDiskTests() => Directory.CreateDirectory(_teams);

    public void Dispose()
    {
        try { Directory.Delete(_teams, recursive: true); } catch { /* best effort */ }
    }

    private string Box(string team, string name)
    {
        var inbox = Path.Combine(_teams, team, "inboxes");
        Directory.CreateDirectory(inbox);
        return Path.Combine(inbox, name + ".json");
    }

    // The way Claude Code writes one: a temp file beside it, renamed over it.
    private static void Put(string box, string id)
    {
        var temp = box + ".tmp.1e88320c";
        File.WriteAllText(temp, JsonSerializer.Serialize(new[] { new
        {
            from = "tina",
            text = JsonSerializer.Serialize(new { type = "permission_request", request_id = id, agent_id = "tina", tool_name = "Bash", tool_use_id = "c", input = new { command = "ls" } }),
        } }));
        File.Move(temp, box, overwrite: true);
    }

    [Fact]
    public void ARequestIsHeardFromATeamThatExistedAndFromOneMadeAfterwards()
    {
        var heard = new System.Collections.Concurrent.BlockingCollection<string>();
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Put(Box("before", "team-lead"), "there-already");

        using var watch = new TeamMailboxWatch(TeamMailboxWatch.Real(log.Enqueue));
        watch.Asked += (team, r) => heard.Add(Path.GetFileName(team) + " " + r.RequestId);
        watch.Follow([_teams]);

        // Read once the watcher is on, so from here on it is listening. The wait only
        // detects a watcher that never works; nothing passes by waiting it out.
        Assert.True(heard.TryTake(out var first, TimeSpan.FromSeconds(25)), "the watcher never came on");
        Assert.Equal("before there-already", first);

        Put(Box("after", "team-lead"), "new");
        Assert.True(heard.TryTake(out var second, TimeSpan.FromSeconds(25)), "a team made later was not heard");
        Assert.Equal("after new", second);
        Assert.Empty(log);
    }

    [Fact]
    public void OnlyMailboxesAreListedAndATeamWithoutOneIsFine()
    {
        Directory.CreateDirectory(Path.Combine(_teams, "no-inbox"));
        var box = Box("t", "team-lead");
        File.WriteAllText(box, "[]");
        File.WriteAllText(box + ".lock", "");
        File.WriteAllText(Path.Combine(_teams, "t", "config.json"), "{}");

        Assert.Equal([box], TeamMailboxWatch.MailboxesIn(_teams));
    }

    [Fact]
    public void AReadSharesTheFileAndGivesUpOnOneThatIsMissingOrHuge()
    {
        var read = TeamMailboxWatch.Real(_ => { }).Read;
        var box = Box("t", "team-lead");
        File.WriteAllText(box, "[]");
        using (new FileStream(box, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal("[]", read(box));

        Assert.Null(read(box + ".gone"));

        using (var big = File.OpenWrite(box)) big.SetLength(TeamMailboxWatch.MaxBytes + 1);
        Assert.Null(read(box));
    }
}
