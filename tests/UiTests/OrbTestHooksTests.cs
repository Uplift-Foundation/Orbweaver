using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-437: the orb-menu test seam. Gate off means nothing runs; with it on, a command file is answered through
// the real Opening and Click handlers, so what a harness reads back is what a user's menu would have said.
//
// [Collection("Settings")]: constructing an OrbWindow reads a colour setting.
[Collection("Settings")]
public class OrbTestHooksTests
{
    private const string Key = "rc:.claude:sid:abc";

    private static SessionStatus Remote() => new()
    {
        Source = SessionSource.RemoteControl,
        RemoteCli = "claude",
        RemoteMachine = "mini",
        RemoteRoute = "sid:abc",
        RemoteEnd = 1,
        State = "idle",
        Title = "job-hunter",
    };

    private static (OrbWindow Orb, List<string> Calls, TaskCompletionSource<PeerEndResult> Answer) Orb()
    {
        var calls = new List<string>();
        var answer = new TaskCompletionSource<PeerEndResult>();
        var orb = new OrbWindow(Key)
        {
            PeerOnline = _ => true,
            RemoteEndAction = (m, r, _) => { calls.Add(m + "/" + r); return answer.Task; },
        };
        orb.UpdateFrom(Remote());
        return (orb, calls, answer);
    }

    private static Func<string, OrbMatch> Finder(OrbWindow orb) => k => k == Key ? new(orb, [Key]) : new(null, []);

    private static JsonElement Run(OrbWindow orb, string op, string header = "", string key = Key) =>
        JsonDocument.Parse(OrbTestHooks.Handle(
            JsonSerializer.Serialize(new { id = "c1", op, key, header }), Finder(orb))).RootElement;

    private static JsonElement Row(JsonElement answer, string header) =>
        answer.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("header").GetString() == header);

    // ---- the gate ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public void OnlyAnExplicitOneTurnsTheHooksOn(string? value, bool expected) =>
        Assert.Equal(expected, OrbTestHooks.Enabled(name => name == "ORBWEAVER_ORB_MENU_TEST_HOOKS" ? value : null));

    [AvaloniaFact]
    public void WithTheGateOffNothingIsStartedAndNoCommandIsRead()
    {
        OrbTestHooks.StopForTests();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        try
        {
            Assert.False(OrbTestHooks.StartIfEnabled(false, dir, _ => null));
            Assert.False(OrbTestHooks.Running);
            Assert.False(Directory.Exists(dir));
        }
        finally { OrbTestHooks.StopForTests(); }
    }

    [AvaloniaFact]
    public void WithTheGateOnItStartsOnceAndAskingAgainStartsNothingMore()
    {
        OrbTestHooks.StopForTests();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        try
        {
            Assert.True(OrbTestHooks.StartIfEnabled(true, dir, _ => null));
            Assert.True(OrbTestHooks.Running);
            Assert.False(OrbTestHooks.StartIfEnabled(true, dir, _ => null));
        }
        finally
        {
            OrbTestHooks.StopForTests();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ---- which orb ---------------------------------------------------------------------------------

    [AvaloniaFact]
    public void AKeyNamesAnOrbExactlyOrByASubstringThatNamesOnlyOne()
    {
        var a = new OrbWindow("rc:.claude:sid:aaa");
        var b = new OrbWindow("rc:.claude:sid:bbb");
        var orbs = new Dictionary<string, OrbWindow> { ["rc:.claude:sid:aaa"] = a, ["rc:.claude:sid:bbb"] = b };

        Assert.Same(a, OrbTestHooks.Resolve("rc:.claude:sid:aaa", orbs).Orb);
        Assert.Same(b, OrbTestHooks.Resolve("bbb", orbs).Orb);

        // Two orbs: refused, with both keys so the harness can see which it meant, never a guess.
        var two = OrbTestHooks.Resolve("sid", orbs);
        Assert.Null(two.Orb);
        Assert.Equal(["rc:.claude:sid:aaa", "rc:.claude:sid:bbb"], two.Candidates);

        Assert.Empty(OrbTestHooks.Resolve("zzz", orbs).Candidates);
        Assert.Null(OrbTestHooks.Resolve("", orbs).Orb);
    }

    // ---- the commands ------------------------------------------------------------------------------

    [AvaloniaFact]
    public void MenuAnswersTheRowsAsTheOpeningHandlerLeftThem()
    {
        var (orb, _, _) = Orb();
        var answer = Run(orb, "menu");

        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("c1", answer.GetProperty("id").GetString());
        var end = Row(answer, "End this session");
        Assert.True(end.GetProperty("visible").GetBoolean());
        Assert.True(end.GetProperty("enabled").GetBoolean());
        Assert.Contains("teammates", end.GetProperty("tip").GetString());
        Assert.True(Row(answer, "Size").GetProperty("submenu").GetBoolean());
    }

    // The control: the same list for an orb whose far desk never said it can end it has no visible End row.
    [AvaloniaFact]
    public void MenuShowsNoVisibleEndRowForAnOrbThatCannotBeEnded()
    {
        var (orb, _, _) = Orb();
        var older = Remote();
        older.RemoteEnd = 0;
        orb.UpdateFrom(older);

        Assert.False(Row(Run(orb, "menu"), "End this session").GetProperty("visible").GetBoolean());
    }

    [AvaloniaFact]
    public async Task ClickGoesThroughTheRealHandlerAndReadWatchesTheRowChange()
    {
        var (orb, calls, answer) = Orb();
        Run(orb, "menu");

        var click = Run(orb, "click", "end");
        Assert.True(click.GetProperty("ok").GetBoolean());
        Assert.Equal(["mini/sid:abc"], calls);

        var working = Run(orb, "read", "end");
        Assert.Equal("Ending on mini…", working.GetProperty("rows")[0].GetProperty("header").GetString());
        Assert.False(working.GetProperty("rows")[0].GetProperty("enabled").GetBoolean());

        // While one is out a second click is refused by the row being disabled, and asks nobody.
        Assert.False(Run(orb, "click", "Ending on mini…").GetProperty("ok").GetBoolean());
        Assert.Single(calls);

        answer.SetResult(PeerEndResult.Fail(PeerEndCodes.NotEndable, "it is a desktop chat."));
        // The orb's continuation runs on this thread; yield until it has written the row, never a sleep.
        for (var i = 0; i < 1000 && Run(orb, "read", "end").GetProperty("rows")[0].GetProperty("header").GetString() == "Ending on mini…"; i++)
            await Task.Yield();

        var refused = Run(orb, "read", "end").GetProperty("rows")[0];
        Assert.Equal("Couldn't end: it is a desktop chat.", refused.GetProperty("header").GetString());
        Assert.Equal("Couldn't end: it is a desktop chat.", refused.GetProperty("tip").GetString());

        // Closing the menu puts the plain words back.
        Assert.True(Run(orb, "close").GetProperty("ok").GetBoolean());
        Assert.Equal("End this session", Run(orb, "read", "end").GetProperty("rows")[0].GetProperty("header").GetString());
    }

    [AvaloniaFact]
    public void ClickRefusesARowThatIsHiddenOrMissing()
    {
        var (orb, calls, _) = Orb();
        var older = Remote();
        older.RemoteEnd = 0;
        orb.UpdateFrom(older);

        Assert.Equal("row is hidden", Run(orb, "click", "end").GetProperty("error").GetString());
        Assert.Equal("no such row", Run(orb, "click", "No such header").GetProperty("error").GetString());
        Assert.Equal("no such row", Run(orb, "read", "No such header").GetProperty("error").GetString());
        Assert.Empty(calls);
    }

    [AvaloniaFact]
    public void AnUnknownSessionAnUnknownOpAndBadJsonAreAnsweredNotThrown()
    {
        var (orb, _, _) = Orb();

        Assert.Equal("no such orb", Run(orb, "menu", key: "rc:nope").GetProperty("error").GetString());
        Assert.Equal("unknown op", Run(orb, "explode").GetProperty("error").GetString());
        Assert.Equal("bad json", JsonDocument.Parse(OrbTestHooks.Handle("{not json", Finder(orb))).RootElement.GetProperty("error").GetString());
        // Valid JSON that is not an object has no op.
        Assert.Equal("unknown op", JsonDocument.Parse(OrbTestHooks.Handle("[1]", Finder(orb))).RootElement.GetProperty("error").GetString());
    }

    [AvaloniaFact]
    public void AnAmbiguousKeyIsRefusedWithItsCandidatesAndNothingIsClicked()
    {
        var (orb, calls, _) = Orb();
        var other = new OrbWindow("rc:.claude:sid:abd");
        OrbMatch Both(string k) => new(null, [Key, "rc:.claude:sid:abd"]);

        var answer = JsonDocument.Parse(OrbTestHooks.Handle(
            JsonSerializer.Serialize(new { id = "c1", op = "click", key = "sid:ab", header = "end" }), Both)).RootElement;

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("ambiguous key", answer.GetProperty("error").GetString());
        Assert.Equal([Key, "rc:.claude:sid:abd"], answer.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()));
        Assert.Empty(calls);
        GC.KeepAlive(orb); GC.KeepAlive(other);
    }

    // ---- watching the End row after a click ------------------------------------------------------

    private static string[] Events(string dir) => File.ReadAllLines(Path.Combine(dir, OrbTestHooks.AnswerFile));

    private static void Command(string dir, string id, string op, string header = "") =>
        File.AppendAllText(Path.Combine(dir, OrbTestHooks.CommandFile),
            JsonSerializer.Serialize(new { id, op, key = Key, header }) + "\n");

    [AvaloniaFact]
    public void ClickOnEndReportsEachChangeOfTheRowUntilItIsFinal()
    {
        OrbTestHooks.ForgetWatchesForTests();
        var (orb, _, answer) = Orb();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var clock = DateTime.UtcNow;
        try
        {
            Command(dir, "c1", "menu");
            Command(dir, "c2", "click", "end");
            OrbTestHooks.Poll(dir, Finder(orb), () => clock);

            // The click's answer, then the first report: working, not final.
            var first = Events(dir).Select(l => JsonDocument.Parse(l).RootElement).Where(r => r.GetProperty("id").GetString() == "c2").ToList();
            Assert.Equal("click", first[0].GetProperty("op").GetString());
            Assert.Equal("row", first[1].GetProperty("op").GetString());
            Assert.Equal("Ending on mini…", first[1].GetProperty("header").GetString());
            Assert.False(first[1].GetProperty("final").GetBoolean());

            // Nothing changed: nothing more is reported.
            var before = Events(dir).Length;
            OrbTestHooks.Poll(dir, Finder(orb), () => clock.AddSeconds(1));
            Assert.Equal(before, Events(dir).Length);

            // The far desk refuses: the next poll reports the sentence as final.
            answer.SetResult(PeerEndResult.Fail(PeerEndCodes.EndFailed, "It is still running."));
            for (var i = 0; i < 1000 && orb.RowForTest("end")!.Header?.ToString() == "Ending on mini…"; i++)
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            OrbTestHooks.Poll(dir, Finder(orb), () => clock.AddSeconds(2));

            var last = JsonDocument.Parse(Events(dir)[^1]).RootElement;
            Assert.Equal("row", last.GetProperty("op").GetString());
            Assert.Equal("Couldn't end: it is still running.", last.GetProperty("header").GetString());
            Assert.True(last.GetProperty("final").GetBoolean());

            // Final ends the watch: a later poll says nothing more.
            var done = Events(dir).Length;
            OrbTestHooks.Poll(dir, Finder(orb), () => clock.AddSeconds(3));
            Assert.Equal(done, Events(dir).Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public void AWatchThatNeverSettlesEndsInATimedOutFinalReport()
    {
        OrbTestHooks.ForgetWatchesForTests();
        var (orb, _, _) = Orb();   // the far desk never answers
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var clock = DateTime.UtcNow;
        try
        {
            Command(dir, "c2", "click", "end");
            OrbTestHooks.Poll(dir, Finder(orb), () => clock);
            OrbTestHooks.Poll(dir, Finder(orb), () => clock + OrbTestHooks.WatchFor + TimeSpan.FromSeconds(1));

            var last = JsonDocument.Parse(Events(dir)[^1]).RootElement;
            Assert.True(last.GetProperty("final").GetBoolean());
            Assert.True(last.GetProperty("timed_out").GetBoolean());
            Assert.Equal("Ending on mini…", last.GetProperty("header").GetString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public void AnOrbThatLeavesWhileWatchedIsReportedGoneAsTheFinalState()
    {
        OrbTestHooks.ForgetWatchesForTests();
        var (orb, _, _) = Orb();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var clock = DateTime.UtcNow;
        try
        {
            Command(dir, "c2", "click", "end");
            OrbTestHooks.Poll(dir, Finder(orb), () => clock);
            OrbTestHooks.Poll(dir, _ => new(null, []), () => clock.AddSeconds(1));   // the roster dropped it: ended

            var last = JsonDocument.Parse(Events(dir)[^1]).RootElement;
            Assert.True(last.GetProperty("final").GetBoolean());
            Assert.True(last.GetProperty("orb_gone").GetBoolean());
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public void AClickOnAnyOtherRowStartsNoWatch()
    {
        OrbTestHooks.ForgetWatchesForTests();
        var (orb, _, _) = Orb();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            Command(dir, "c3", "click", "Hide this orb");
            OrbTestHooks.Poll(dir, Finder(orb));
            Assert.DoesNotContain(Events(dir), l => l.Contains("\"op\":\"row\""));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- the files ---------------------------------------------------------------------------------

    [AvaloniaFact]
    public void ACommandFileIsTakenAnsweredOnceAndAppendedToTheAnswerFile()
    {
        var (orb, _, _) = Orb();
        var dir = Path.Combine(Path.GetTempPath(), "cb437-hooks-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            OrbTestHooks.ForgetWatchesForTests();
            Assert.Equal(0, OrbTestHooks.Poll(dir, Finder(orb)));   // nothing to take

            File.WriteAllLines(Path.Combine(dir, OrbTestHooks.CommandFile),
            [
                JsonSerializer.Serialize(new { id = "a", op = "menu", key = Key }),
                "",
                JsonSerializer.Serialize(new { id = "b", op = "close", key = Key }),
            ]);

            Assert.Equal(2, OrbTestHooks.Poll(dir, Finder(orb)));
            Assert.False(File.Exists(Path.Combine(dir, OrbTestHooks.CommandFile)));
            Assert.False(File.Exists(Path.Combine(dir, OrbTestHooks.CommandFile + ".taken")));

            var answers = File.ReadAllLines(Path.Combine(dir, OrbTestHooks.AnswerFile));
            Assert.Equal(["a", "b"], answers.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetString()));

            // Handled once: polling again answers nothing and adds nothing.
            Assert.Equal(0, OrbTestHooks.Poll(dir, Finder(orb)));
            Assert.Equal(2, File.ReadAllLines(Path.Combine(dir, OrbTestHooks.AnswerFile)).Length);
        }
        finally { Directory.Delete(dir, true); }
    }
}
