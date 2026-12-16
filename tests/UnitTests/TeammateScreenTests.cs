using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: a Yes on a teammate's dialog read off the lead's screen, where the store has no card to hold it to
// (TeammateScreen). QA on the mini answered a killed teammate's Yes that way and the lead wrote `success` into
// the dead teammate's mailbox. Every screen is a real capture (Fixtures/teammate-dialog) or one cut from it.
public class TeammateScreenTests
{
    private const string Lead = "lead-1";
    private static string Screen(string name) => Orbweaver.UnitTests.TeammateDialogTests.Screen(name);

    // tina's dialog, as the lead's pane drew it at 110x50.
    private static string Tinas => Screen("bash-short-110x50");

    private static TeammateScreen.Seams Seams(bool open = false, IReadOnlyList<string>? members = null, Func<string, bool>? stopped = null) =>
        new(lead => lead == Lead && open, lead => lead == Lead ? members : null, (lead, name) => lead == Lead && (stopped?.Invoke(name) ?? false));

    private static readonly string[] Team = ["tina", "omar"];

    [Fact]
    public void AStoppedTeammatesYesIsRefusedByNameWithNoCardAtAll()
    {
        Assert.Equal((AskKeyAnswer.HasStopped, "tina"), TeammateScreen.Refusal(Tinas, Lead, "Yes", Seams(members: Team, stopped: n => n == "tina")));
        // Every Yes, the one that switches mode as well.
        Assert.Equal((AskKeyAnswer.HasStopped, "tina"), TeammateScreen.Refusal(Tinas, Lead, "Yes, and switch to auto mode", Seams(members: Team, stopped: n => n == "tina")));
    }

    [Fact]
    public void ALiveTeammatesYesStillGoesWhenTheStoreHasNoCard()
    {
        // The control: late start and a missed mailbox line are answered as they were.
        Assert.Null(TeammateScreen.Refusal(Tinas, Lead, "Yes", Seams(members: Team, stopped: n => n == "omar")));
        // And from a session that leads no team the app can see.
        Assert.Null(TeammateScreen.Refusal(Tinas, Lead, "Yes", Seams()));
    }

    [Theory]
    [InlineData("No")]
    [InlineData("No, and tell Claude what to do differently")]
    [InlineData(null)]
    public void ANoIsNeverRefused(string? label) =>
        Assert.Null(TeammateScreen.Refusal(Tinas, Lead, label, Seams(open: true, members: Team, stopped: _ => true)));

    [Fact]
    public void AYesOnATeammatesDialogWaitsForTheCardTheStoreHasOpen() =>
        Assert.Equal((AskKeyAnswer.NotOnlyRequest, "tina"), TeammateScreen.Refusal(Tinas, Lead, "Yes", Seams(open: true, members: Team)));

    [Fact]
    public void TheLeadsOwnDialogIsNotAskedAbout()
    {
        var own = Tinas.Replace(" · from the tina agent", "");
        Assert.Null(TeammateScreen.Refusal(own, Lead, "Yes", Seams(open: true, members: Team, stopped: _ => true)));
    }

    [Fact]
    public void AHeadingInTwoColumnsIsReadForItsName()
    {
        // The 22-character name, drawn beside the heading at 45 columns.
        var (teammate, name) = TeammateDialog.Whose(Screen("longname-45x59"));
        Assert.True(teammate);
        Assert.NotNull(name);
        Assert.Equal((AskKeyAnswer.HasStopped, name), TeammateScreen.Refusal(Screen("longname-45x59"), Lead, "Yes", Seams(members: [name!], stopped: _ => true)));
    }

    [Fact]
    public void ANameThatCannotBeReadIsRefused()
    {
        // The same heading with its name column gone: it says "from", and not whom.
        var lines = Screen("longname-45x59").Split('\n').ToList();
        var at = lines.FindIndex(l => l.Contains("· from the"));
        var column = lines[at].IndexOf("· from", StringComparison.Ordinal);
        for (var i = at + 1; i < at + 4; i++) if (lines[i].Length > column) lines[i] = lines[i][..column];
        var cut = string.Join("\n", lines);

        Assert.Equal((true, (string?)null), TeammateDialog.Whose(cut));
        Assert.Equal((AskKeyAnswer.Unreadable, (string?)null), TeammateScreen.Refusal(cut, Lead, "Yes", Seams(members: Team)));
    }

    [Fact]
    public void ADialogWhoseHeadingIsCutOffIsRefusedOnlyForALeadOfALiveTeam()
    {
        var tall = Screen("bash-tall-110x50");
        Assert.Equal((null, (string?)null), TeammateDialog.Whose(tall));
        Assert.Equal((AskKeyAnswer.Unreadable, (string?)null), TeammateScreen.Refusal(tall, Lead, "Yes", Seams(members: Team)));
        Assert.Null(TeammateScreen.Refusal(tall, Lead, "Yes", Seams()));
        // A question form cut the same way is not an approval, whatever its option is called.
        var form = string.Join("\n", "Pick one", " Is this right?", " ❯ 1. Yes", "   2. Something else", " ↑ 3 more lines", "") ;
        Assert.Null(TeammateScreen.Refusal(form, Lead, "Yes", Seams(members: Team)));
        // A screen with no rule on it at all says nothing about whose a dialog is either.
        Assert.Equal((null, (string?)null), TeammateDialog.Whose("nothing here\n"));
        Assert.Equal((null, (string?)null), TeammateDialog.Whose("text\n" + new string('─', 45) + "\n"));
    }

    [Fact]
    public void ANameCutShortThatTwoTeammatesStartWithIsRefused()
    {
        var shortened = Tinas.Replace("from the tina agent", "from the ti… agent");
        Assert.Equal((AskKeyAnswer.NotOnlyRequest, "ti…"), TeammateScreen.Refusal(shortened, Lead, "Yes", Seams(members: ["tina", "tim"])));
        // One teammate it could be is not ambiguous, and that one is live.
        Assert.Null(TeammateScreen.Refusal(shortened, Lead, "Yes", Seams(members: ["tina", "omar"])));
    }

    [Fact]
    public void NothingIsAskedWithoutSeamsOrAScreen()
    {
        var was = TeammateScreen.Shared;
        try
        {
            TeammateScreen.Shared = null;
            Assert.Null(TeammateScreen.Refusal(Tinas, Lead, "Yes"));
            Assert.Null(TeammateScreen.Refusal(null, Lead, "Yes", Seams(members: Team, stopped: _ => true)));
        }
        finally { TeammateScreen.Shared = was; }
    }

    [Fact]
    public void TheAppsSeamsReadTheStoreTheTeamsAndTheMatesSession()
    {
        var store = new InMemoryAskRequests();
        var teams = new List<(string Folder, TeamConfig Config)>
        {
            ("/teams/a", new TeamConfig(Lead, 10, [new("tina", "tmux"), new("omar", "tmux")])),
            ("/teams/b", new TeamConfig("other", 11, [new("zed", "tmux")])),
        };
        var sessions = new Dictionary<string, string> { ["tina"] = "s-tina", ["omar"] = "s-omar", ["gone"] = "s-gone" };
        var facts = new Dictionary<string, AskOverRule.Facts>
        {
            ["s-tina"] = new(false, false, false, null),
            ["s-omar"] = new(false, false, true, null),   // its process is gone
            ["s-gone"] = new(true, false, false, null),   // its status file is gone
        };
        var seams = TeammateSessions.ScreenSeams(store, () => teams, (folder, name) => folder == "/teams/a" && sessions.TryGetValue(name, out var s) ? s : null, s => facts[s]);

        Assert.Equal(["tina", "omar"], seams.Members(Lead));
        Assert.Null(seams.Members("nobody"));
        Assert.False(seams.Stopped(Lead, "tina"));
        Assert.True(seams.Stopped(Lead, "omar"));
        Assert.True(seams.Stopped(Lead, "gone"));
        Assert.False(seams.Stopped(Lead, "unknown"));   // no session known: not seen stopped
        Assert.False(seams.Stopped("nobody", "omar"));

        Assert.False(seams.RequestOpen(Lead));
        store.Open(AskPrompts.BuildTeammate("tm-1", Lead,
            new TeamMailbox.Request("1", "tina", "Bash", "toolu_1", "",
                System.Text.Json.JsonDocument.Parse("{\"command\":\"ls\"}").RootElement.Clone(), null, null), DateTimeOffset.UnixEpoch));
        Assert.True(seams.RequestOpen(Lead));
    }
}
