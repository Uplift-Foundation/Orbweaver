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
        internal sealed class Handle(string folder, Action<string> heard, Action lost) : IDisposable
        {
            internal string Folder => folder;
            internal Action<string> Heard => heard;
            internal Action Lost => lost;
            internal bool Disposed;
            public void Dispose() => Disposed = true;
        }

        internal readonly Dictionary<string, string?> Files = new();
        internal readonly HashSet<string> Folders = [Teams];
        internal readonly List<Handle> Watches = [];
        internal readonly List<string> Log = [], Said = [];
        internal readonly TeamMailboxWatch Watch;
        internal Exception? ListingFails;

        internal Desk()
        {
            Watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams(
                (folder, heard, lost) => { var h = new Handle(folder, heard, lost); Watches.Add(h); return h; },
                Folders.Contains,
                folder => ListingFails is { } ex ? throw ex : Files.Keys.Where(f => f.StartsWith(folder)).ToList(),
                f => Files.GetValueOrDefault(f), Log.Add));
            Watch.Asked += (team, r) => Said.Add($"{Path.GetFileName(team)} {r.Teammate} asks {r.RequestId}");
            Watch.Answered += (team, r) => Said.Add($"{Path.GetFileName(team)} {(r.Allowed ? "yes" : "no")} {r.RequestId}");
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
        Assert.Equal(11, desk.Said.Count);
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

    [Fact]
    public void WhatWasAlreadyThereIsReadWhenTheWatcherComesOnAndWhenItLosesEvents()
    {
        using var desk = new Desk();
        desk.Files[Lead] = Ask("a");
        desk.Files[Tina] = Verdict("z");
        desk.Watch.Follow([Teams]);
        Assert.Empty(desk.Said);

        desk.Watches[0].Lost();
        Assert.Equal(["t1 tina asks a", "t1 yes z"], desk.Said);

        desk.Files[Lead] = Ask("a", "b");
        desk.Watches[0].Lost();
        Assert.Equal("t1 tina asks b", desk.Said[^1]);
        Assert.Equal(3, desk.Said.Count);

        desk.ListingFails = new IOException();
        desk.Watches[0].Lost();
        desk.ListingFails = new UnauthorizedAccessException();
        desk.Watches[0].Lost();
        Assert.Equal(3, desk.Said.Count);
    }

    [Fact]
    public void FollowingIsIncrementalAndWaitsForAFolderToExist()
    {
        using var desk = new Desk();
        var second = Path.Combine("cfg2", "teams");

        desk.Watch.Follow([Teams, second, Teams]);
        desk.Watch.Follow([Teams, second]);
        Assert.Equal(Teams, Assert.Single(desk.Watches).Folder);

        desk.Folders.Add(second);
        desk.Watch.Follow([Teams, second]);
        Assert.Equal([Teams, second], desk.Watches.Select(w => w.Folder));

        // Gone from disk, then no longer named: both let go, and neither disturbs the other.
        desk.Folders.Remove(Teams);
        desk.Watch.Follow([Teams, second]);
        Assert.Equal([true, false], desk.Watches.Select(w => w.Disposed));
        desk.Watch.Follow([]);
        Assert.True(desk.Watches[1].Disposed);

        desk.Watch.Follow([second]);
        desk.Watch.Dispose();
        Assert.True(desk.Watches[2].Disposed);
        desk.Watch.Follow([second]);
        Assert.Equal(3, desk.Watches.Count);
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
        desk.Watch.Asked += (_, _) => { if (throws) throw new InvalidOperationException("mine"); };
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
        using var watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams((_, _, _) => throw new InvalidOperationException(),
            _ => true, _ => [], f => f == Lead ? Ask("a") : Verdict("a"), log.Add));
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
            Assert.Equal((team, Lead), TeamMailboxWatch.MailboxAt(path));

        foreach (var path in new[]
        {
            Path.Combine(team, "config.json"), Path.Combine(team, "inboxes"), Lead + ".lock", Path.Combine(team, "inboxes", ".json"),
            Path.Combine(team, "inboxes", ".json.tmp.1"), Path.Combine("inboxes", "tina.json"), "tina.json", "",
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
    public void EveryEventThatCanCarryAMessageIsWiredAndLostEventsReadAllAgain()
    {
        var heard = new List<string>();
        var lost = 0;
        using var watcher = new Raising(Path.GetTempPath());

        TeamMailboxWatch.Wire(watcher, p => heard.Add(Path.GetFileName(p)), () => lost++);
        Assert.Equal(1, lost);
        watcher.Raise("x");

        Assert.Equal(["x-created", "x-changed", "x-renamed"], heard);
        Assert.Equal(2, lost);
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
