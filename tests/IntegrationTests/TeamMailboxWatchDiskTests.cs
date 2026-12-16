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
        Put(Box("finished", "team-lead"), "left-behind");
        Config("before", 41);
        Config("finished", 42);

        using var watch = new TeamMailboxWatch(TeamMailboxWatch.Real(new TeamConfig.Reader(), pid => pid == 41, log.Enqueue));
        watch.Said += (team, mail) => { foreach (var r in mail.Requests) heard.Add(Path.GetFileName(team) + " " + r.RequestId); };
        watch.Follow([_teams]);

        // Read once the watcher is on, so from here on it is listening. The wait only
        // detects a watcher that never works; nothing passes by waiting it out.
        Assert.True(heard.TryTake(out var first, TimeSpan.FromSeconds(25)), "the watcher never came on");
        Assert.Equal("before there-already", first);

        Put(Box("after", "team-lead"), "new");
        Assert.True(heard.TryTake(out var second, TimeSpan.FromSeconds(25)), "a team made later was not heard");
        Assert.Equal("after new", second);
        Assert.StartsWith("team-mailbox-live ", Assert.Single(log));
    }

    private void Config(string team, int leadPid) =>
        File.WriteAllText(Path.Combine(_teams, team, "config.json"), $"{{\"leadSessionId\":\"lead-{team}\",\"leadProcess\":{{\"pid\":{leadPid}}}}}");

    // Whose mailbox is read when a watcher comes on, and whose lead may get a card.
    [Fact]
    public void OnlyATeamWithARunningLeadIsListed()
    {
        Directory.CreateDirectory(Path.Combine(_teams, "no-config"));
        Box("live", "tina");
        Box("dead", "team-lead");
        Config("live", 41);
        Config("dead", 42);
        Box("unnamed", "team-lead");
        File.WriteAllText(Path.Combine(_teams, "unnamed", "config.json"), "{\"leadSessionId\":\"x\"}");

        var (folder, config) = Assert.Single(new TeamConfig.Reader().LiveTeams(_teams, pid => pid == 41));
        Assert.Equal((Path.Combine(_teams, "live"), "lead-live"), (folder, config.LeadSessionId));
        Assert.Empty(new TeamConfig.Reader().LiveTeams(Path.Combine(_teams, "missing"), _ => true));
    }

    [Fact]
    public void AConfigIsReadAgainOnlyWhenItChangesAndIsForgottenWithItsTeam()
    {
        var reader = new TeamConfig.Reader();
        var team = Path.GetDirectoryName(Path.GetDirectoryName(Box("t", "team-lead")))!;
        Assert.Null(reader.Read(team));

        Config("t", 41);
        var first = reader.Read(team);
        Assert.Equal("lead-t", first!.LeadSessionId);
        Assert.Same(first, reader.Read(team));

        Config("t", 4242);
        Assert.Equal(4242, reader.Read(team)!.LeadPid);

        File.Delete(Path.Combine(team, "config.json"));
        Assert.Null(reader.Read(team));
    }

    // There, and not readable just now: not remembered as a config that says nothing.
    [Fact]
    public void AConfigThatCouldNotBeReadIsReadTheNextTime()
    {
        var reader = new TeamConfig.Reader();
        var team = Path.GetDirectoryName(Path.GetDirectoryName(Box("t", "team-lead")))!;
        Assert.False(TeamConfig.Reader.Exists(team));
        Config("t", 41);
        var file = Path.Combine(team, "config.json");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(reader.Read(team));
        Assert.True(TeamConfig.Reader.Exists(team));
        Assert.Equal(41, reader.Read(team)!.LeadPid);
    }

    // The watcher itself cannot be made here: it says so, and nothing is left deaf.
    [Fact]
    public void AFolderThatCannotBeWatchedIsReported()
    {
        using var said = new ManualResetEventSlim();
        using var watch = TeamMailboxWatch.Real(new TeamConfig.Reader(), _ => true, _ => { })
            .Watch(Path.Combine(_teams, "missing"), _ => { }, () => { }, said.Set);
        Assert.True(said.Wait(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void AReadSharesTheFileAndGivesUpOnOneThatIsMissingOrHuge()
    {
        var box = Box("t", "team-lead");
        File.WriteAllText(box, "[]");
        using (new FileStream(box, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal("[]", TeamMailboxWatch.ReadShared(box));

        Assert.Null(TeamMailboxWatch.ReadShared(box + ".gone"));

        using (var big = File.OpenWrite(box)) big.SetLength(TeamMailboxWatch.MaxBytes + 1);
        Assert.Null(TeamMailboxWatch.ReadShared(box));
    }

    // Making a link needs a privilege on Windows that a test run does not have.
    [Theory]
    [InlineData("file")]
    [InlineData("inboxes")]
    [InlineData("team")]
    public void ALinkAnywhereBelowTeamsIsNotFollowed(string what)
    {
        if (OperatingSystem.IsWindows()) return;
        var real = Box("real", "team-lead");
        File.WriteAllText(real, "[]");
        var box = Path.Combine(_teams, "t", "inboxes", "team-lead.json");
        Directory.CreateDirectory(what == "file" ? Path.GetDirectoryName(box)! : Path.Combine(_teams, what == "inboxes" ? "t" : ""));
        if (what == "file") File.CreateSymbolicLink(box, real);
        else if (what == "inboxes") Directory.CreateSymbolicLink(Path.Combine(_teams, "t", "inboxes"), Path.GetDirectoryName(real)!);
        else Directory.CreateSymbolicLink(Path.Combine(_teams, "t"), Path.Combine(_teams, "real"));

        Assert.True(File.Exists(box));
        Assert.Null(TeamMailboxWatch.ReadShared(box));
        Assert.Equal("[]", TeamMailboxWatch.ReadShared(real));
    }

    [Fact]
    public void StatusFilesAreReadAndABrokenOneIsLeftOut()
    {
        File.WriteAllText(Path.Combine(_teams, "one.txt"), "{\"state\":\"idle\",\"transcript_path\":\"/a/projects/p/one.jsonl\"}");
        File.WriteAllText(Path.Combine(_teams, "none.txt"), "{\"state\":\"idle\"}");
        File.WriteAllText(Path.Combine(_teams, "torn.txt"), "{\"state\":");
        File.WriteAllText(Path.Combine(_teams, "null.txt"), "null");

        var found = Assert.Single(TeammateSessions.ReadStatusFiles([_teams, Path.Combine(_teams, "missing")]));
        Assert.Equal(("one", "/a/projects/p/one.jsonl"), (found.SessionId, found.TranscriptPath));
        Assert.True(found.Written > DateTime.UnixEpoch);

        string[] dirs = [Path.Combine(_teams, "missing"), _teams];
        var one = TeammateSessions.StatusOf(dirs, "one")!;
        Assert.Equal(("one", "/a/projects/p/one.jsonl"), (one.SessionId, one.TranscriptPath));
        foreach (var id in new[] { "torn", "null", "nobody" }) Assert.Null(TeammateSessions.StatusOf(dirs, id));
    }
}
