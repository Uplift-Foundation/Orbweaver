using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: what the mailbox watcher does with what it is told. Nothing here turns a
// real watcher on (see DeferredWatcherTests for why); the seam stands in for it, and
// a FileSystemWatcher that is built but never enabled raises its own events where
// the wiring is the subject. TeamMailboxWatchDiskTests does it with the real one.
public class TeamMailboxWatchTests
{
    private sealed class Desk : IDisposable
    {
        internal sealed class Handle(string folder, Action<string> heard, Action live, Action broke) : IDisposable
        {
            internal string Folder => folder;
            internal Action<string> Heard => heard;
            internal Action Live => live;
            internal Action Broke => broke;
            internal bool Disposed;
            public void Dispose() => Disposed = true;
        }

        internal readonly Dictionary<string, string?> Files = new();
        internal readonly HashSet<string> Folders = [Teams];
        internal readonly List<Handle> Watches = [];
        internal readonly List<string> Log = [], Said = [];
        internal readonly TeamMailboxWatch Watch;
        internal readonly List<Action> Later = [];
        internal Exception? ListingFails;
        internal long Ticks = 1000;

        internal Desk()
        {
            Watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams(
                (folder, heard, live, broke) => { var h = new Handle(folder, heard, live, broke); Watches.Add(h); return h; },
                Folders.Contains,
                folder => ListingFails is { } ex ? throw ex : Files.Keys.Where(f => f.StartsWith(folder)).ToList(),
                f => Files.GetValueOrDefault(f), () => Ticks, Later.Add, Log.Add));
            Watch.Said += (team, mail) =>
            {
                Said.AddRange(mail.Requests.Select(r => $"{Path.GetFileName(team)} {r.Teammate} asks {r.RequestId}"));
                Said.AddRange(mail.Responses.Select(r => $"{Path.GetFileName(team)} {(r.Allowed ? "yes" : "no")} {r.RequestId}"));
                Said.AddRange(mail.Idles.Select(i => $"{Path.GetFileName(team)} {i.Teammate} idle"));
            };
        }

        public void Dispose() => Watch.Dispose();
    }

    private static readonly string Teams = Path.Combine("cfg", "teams"), Lead = Box("t1", "team-lead"), Tina = Box("t1", "tina");

    private static string Box(string team, string name) => Path.Combine(Teams, team, "inboxes", name + ".json");

    private static string Ask(params string[] ids) => JsonSerializer.Serialize(ids.Select(id => new
    {
        from = "tina",
        text = JsonSerializer.Serialize(new { type = "permission_request", request_id = id, agent_id = "tina", tool_name = "Bash", tool_use_id = "c-" + id, input = new { command = "ls" } }),
    }));

    private static string Verdict(string id) => JsonSerializer.Serialize(new[] { new
    {
        from = "team-lead",
        text = JsonSerializer.Serialize(new { type = "permission_response", request_id = id, subtype = "success", tool_use_id = "c-" + id }),
    } });

    // The whole recording, replayed as the events the file system raises for it: the
    // temp name, then the mailbox's own, twice. Every approval comes out once and in order.
    [Fact]
    public void TheRecordingReplayedGivesEachRequestAndVerdictOnce()
    {
        using var desk = new Desk();
        desk.Watch.Follow([Teams]);

        foreach (var (file, text) in TeamMailboxTests.Recording())
        {
            var path = Path.Combine([Teams, .. file.Split('/')]);
            desk.Files[path] = text;
            foreach (var name in new[] { path + ".tmp.1e88320c", path, path }) desk.Watches[0].Heard(name);
        }

        Assert.Equal(6, desk.Said.Count(s => s.Contains(" asks ")));
        Assert.Equal(6, desk.Said.Count(s => s.EndsWith(" idle")));
        Assert.Equal(17, desk.Said.Count);
        Assert.Equal("session-00000001 tina asks perm-1797401252183-kobumkm", desk.Said[0]);
        Assert.Equal("session-00000001 yes perm-1797401252183-kobumkm", desk.Said[1]);
        Assert.Contains("session-00000001 no perm-1797401322404-rod0yqg", desk.Said);
        Assert.Empty(desk.Log);
    }

    // The window is short, so the read happens inside the event and not after it: the
    // file is emptied the moment Heard returns, and what it held has been told.
    [Fact]
    public void TheFileIsReadBeforeHeardReturns()
    {
        using var desk = new Desk();
        desk.Files[Lead] = Ask("a");
        desk.Watch.Heard(Lead);
        desk.Files[Lead] = "[]";
        desk.Watch.Heard(Lead);

        Assert.Equal(["t1 tina asks a"], desk.Said);
    }

    // Switching a watcher on takes seconds, so each folder says when it was really listening
    // and how long that took; the account's folder is named, never the path.
    [Fact]
    public void ComingOnIsLoggedAndReadsTheMailboxesOfRunningLeads()
    {
        using var desk = new Desk();
        desk.Files[Lead] = Ask("a");
        var found = new List<bool>();
        desk.Watch.Said += (_, mail) => found.Add(mail.Found);
        desk.Watch.Follow([Teams]);
        Assert.Empty(desk.Said);

        desk.Ticks += 1234;
        desk.Watches[0].Live();
        Assert.Equal(["t1 tina asks a"], desk.Said);
        desk.Files[Lead] = Ask("b");
        desk.Watch.Heard(Lead);
        desk.Files[Lead] = Ask("c");
        desk.Watch.Reread(Lead);
        Assert.Equal([true, false, true], found);
        Assert.Equal(["team-mailbox-live cfg after 1234 ms"], desk.Log);

        desk.ListingFails = new IOException();
        desk.Watches[0].Live();
        desk.ListingFails = new UnauthorizedAccessException();
        desk.Watches[0].Live();
        Assert.Equal(3, desk.Said.Count);
    }

    // A watcher that dropped events is replaced, away from its own callback, and the new one
    // reads what is there. Saying so twice does not replace the new one as well.
    [Fact]
    public void ABrokenWatcherIsReplacedOnceAndNotFromItsOwnCallback()
    {
        using var desk = new Desk();
        desk.Watch.Follow([Teams]);
        desk.Ticks += TeamMailboxWatch.Lasted;
        desk.Watches[0].Broke();
        desk.Watches[0].Broke();
        Assert.Single(desk.Watches);
        Assert.False(desk.Watches[0].Disposed);

        desk.Later.ForEach(w => w());
        Assert.Equal([true, false], desk.Watches.Select(w => w.Disposed));
        Assert.Equal(["warning team-mailbox-watch-broke"], desk.Log);

        // Its folder is gone: let go, and not watched again until Follow sees it back.
        desk.Ticks += TeamMailboxWatch.Lasted;
        desk.Folders.Clear();
        desk.Watches[1].Broke();
        desk.Later[^1]();
        Assert.Equal([true, true], desk.Watches.Select(w => w.Disposed));
    }

    // One that cannot be kept on is tried again when the list is made, not in a loop.
    [Fact]
    public void AWatcherThatBreaksAtOnceWaitsForTheNextList()
    {
        using var desk = new Desk();
        desk.Watch.Follow([Teams]);
        desk.Ticks += TeamMailboxWatch.Lasted - 1;
        desk.Watches[0].Broke();
        desk.Later[0]();
        Assert.True(Assert.Single(desk.Watches).Disposed);

        desk.Watch.Follow([Teams]);
        Assert.Equal(2, desk.Watches.Count);
    }

    [Fact]
    public void FollowingOnlyAddsAndWaitsForAFolderToExist()
    {
        using var desk = new Desk();
        var second = Path.Combine("cfg2", "teams");

        desk.Watch.Follow([Teams, second, Teams]);
        desk.Watch.Follow([Teams, second]);
        Assert.Equal(Teams, Assert.Single(desk.Watches).Folder);

        desk.Folders.Add(second);
        desk.Watch.Follow([second]);
        Assert.Equal([Teams, second], desk.Watches.Select(w => w.Folder));
        Assert.All(desk.Watches, w => Assert.False(w.Disposed));

        // Gone from disk: let go, and watched afresh when it comes back.
        desk.Folders.Remove(Teams);
        desk.Watch.Follow([]);
        Assert.Equal([true, false], desk.Watches.Select(w => w.Disposed));
        desk.Folders.Add(Teams);
        desk.Watch.Follow([Teams]);
        Assert.Equal(3, desk.Watches.Count);

        desk.Watch.Dispose();
        Assert.All(desk.Watches, w => Assert.True(w.Disposed));
        desk.Watch.Follow([Teams]);
        Assert.Equal(3, desk.Watches.Count);
    }

    [Fact]
    public void ADistrosFolderOverTheNetworkIsNotWatched()
    {
        using var desk = new Desk();
        var wsl = @"\\wsl.localhost\Ubuntu\home\me\.claude\teams";
        desk.Folders.Add(wsl);
        desk.Watch.Follow([wsl]);
        Assert.Empty(desk.Watches);
    }

    [Fact]
    public void AnApprovalNobodyCanUseIsPassedOnFromTheLeadsMailboxOnly()
    {
        using var desk = new Desk();
        var unusable = new List<bool>();
        desk.Watch.Said += (_, mail) => unusable.Add(mail.Unusable);
        desk.Files[Lead] = desk.Files[Tina] = Ask("a").Replace("tool_use_id", "another_name");
        desk.Watch.Heard(Tina);
        Assert.Empty(unusable);
        desk.Watch.Heard(Lead);
        Assert.Equal([true], unusable);
    }

    // A request is only ever the lead's mail and a verdict only ever a teammate's.
    [Fact]
    public void ARowInTheWrongMailboxSaysNothing()
    {
        using var desk = new Desk();
        desk.Files[Tina] = Ask("a");
        desk.Files[Lead] = Verdict("a");
        desk.Watch.Heard(Tina);
        desk.Watch.Heard(Lead);
        Assert.Empty(desk.Said);
    }

    [Fact]
    public void AnUnknownFormatIsLoggedAndAMissingEmptyOrOtherFileIsNot()
    {
        using var desk = new Desk();
        var config = Path.Combine(Teams, "t1", "config.json");
        desk.Files[config] = "{}";
        desk.Watch.Heard(config);
        desk.Watch.Heard(Lead);
        desk.Files[Lead] = "";
        desk.Watch.Heard(Lead);
        Assert.Empty(desk.Log);

        desk.Files[Lead] = "{\"messages\":[]}";
        desk.Watch.Heard(Lead);
        Assert.Equal(["warning team-mailbox-unreadable"], desk.Log);
        Assert.Empty(desk.Said);
    }

    // Heard runs on the thread every watcher in the app shares; an exception there ends the app.
    [Fact]
    public void AHandlerThatThrowsIsLoggedAndTheNextMessageStillArrives()
    {
        using var desk = new Desk();
        var throws = true;
        desk.Watch.Said += (_, _) => { if (throws) throw new InvalidOperationException("mine"); };
        desk.Files[Lead] = Ask("a");
        desk.Watch.Heard(Lead);
        Assert.Equal(["warning team-mailbox-failed InvalidOperationException"], desk.Log);

        throws = false;
        desk.Files[Lead] = Ask("b");
        desk.Watch.Heard(Lead);
        Assert.Equal("t1 tina asks b", desk.Said[^1]);
    }

    [Fact]
    public void WithNobodyListeningNothingIsSaidAndNothingFails()
    {
        var log = new List<string>();
        using var watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams((_, _, _, _) => throw new InvalidOperationException(),
            _ => true, _ => [], f => f == Lead ? Ask("a") : Verdict("a"), () => 0, _ => { }, log.Add));
        watch.Heard(Lead);
        watch.Heard(Tina);
        Assert.Empty(log);
    }

    // The memory of what was told is bounded; the oldest id is the one let go.
    [Fact]
    public void OnlyTheLatestIdsAreRemembered()
    {
        using var desk = new Desk();
        void Hear(string id) { desk.Files[Lead] = Ask(id); desk.Watch.Heard(Lead); }

        for (var i = 0; i <= TeamMailboxWatch.Remembered; i++) Hear("n" + i);
        Hear("n1");
        Assert.Equal(TeamMailboxWatch.Remembered + 1, desk.Said.Count);
        Hear("n0");
        Assert.Equal(TeamMailboxWatch.Remembered + 2, desk.Said.Count);
    }

    [Fact]
    public void OnlyAMailboxOrItsTempFileNamesAMailbox()
    {
        var team = Path.Combine(Teams, "t1");
        foreach (var path in new[] { Lead, Lead + ".tmp.1e88320c" })
            Assert.Equal((team, Lead, true), TeamMailboxWatch.MailboxAt(path));
        Assert.Equal((team, Tina, false), TeamMailboxWatch.MailboxAt(Tina));

        foreach (var path in new[]
        {
            Path.Combine(team, "config.json"), Path.Combine(team, "inboxes"), Lead + ".lock", Path.Combine(team, "inboxes", ".json"),
            Path.Combine(team, "inboxes", ".json.tmp.1"), Path.Combine("inboxes", "tina.json"), "tina.json", "",
            Path.Combine(team, "inboxes", "ti na.json"), Path.Combine(Teams, "t_1", "inboxes", "tina.json"), Path.Combine(team, "other", "tina.json"),
        })
            Assert.Null(TeamMailboxWatch.MailboxAt(path));
    }

    private sealed class Raising(string folder) : FileSystemWatcher(folder)
    {
        internal void Raise(string name)
        {
            OnCreated(new FileSystemEventArgs(WatcherChangeTypes.Created, Path, name + "-created"));
            OnChanged(new FileSystemEventArgs(WatcherChangeTypes.Changed, Path, name + "-changed"));
            OnRenamed(new RenamedEventArgs(WatcherChangeTypes.Renamed, Path, name + "-renamed", name + "-old"));
            OnDeleted(new FileSystemEventArgs(WatcherChangeTypes.Deleted, Path, name + "-deleted"));
            OnError(new ErrorEventArgs(new InternalBufferOverflowException()));
        }
    }

    [Fact]
    public void EveryEventThatCanCarryAMessageIsWiredAndAnErrorIsNotOne()
    {
        var heard = new List<string>();
        var (live, broke) = (0, 0);
        using var watcher = new Raising(Path.GetTempPath());

        TeamMailboxWatch.Wire(watcher, p => heard.Add(Path.GetFileName(p)), () => live++, () => broke++);
        Assert.Equal((1, 0), (live, broke));
        watcher.Raise("x");

        Assert.Equal(["x-created", "x-changed", "x-renamed"], heard);
        Assert.Equal((1, 1), (live, broke));
    }

    [Fact]
    public void TheWatcherCoversTeamsMadeLaterAndIsNotOnYet()
    {
        using var watcher = TeamMailboxWatch.Build(Path.GetTempPath());
        Assert.True(watcher.IncludeSubdirectories);
        Assert.True(watcher.NotifyFilter.HasFlag(NotifyFilters.FileName));
        Assert.False(watcher.EnableRaisingEvents);
    }
}
