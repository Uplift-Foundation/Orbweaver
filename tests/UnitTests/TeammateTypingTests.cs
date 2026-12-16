using Orbweaver.UnitTests;
using Xunit;

namespace Orbweaver.Tests;

// CB-568 rule 5: a teammate's dialog is on its LEAD's terminal, so typing into the lead is
// refused while one is open, at any pane size and before anything is read. TypingGate has no
// rule of its own for this; the request's session being the lead's is the whole of it, which
// is why it is pinned here. Each case is paired with the one that must still type.
public class TeammateTypingTests
{
    private const string LeadId = "cba65096-0000-4000-8000-000000000001";
    private static readonly string Folder = Path.Combine("cfg", "teams", "session-1");

    private static TeamMailbox.Request Ask(string tool = "Bash", string id = "perm-1") =>
        new(id, "tina", tool, "toolu_" + id, "", System.Text.Json.JsonSerializer.SerializeToElement(new { command = "touch a.txt" }), null,
            new DateTimeOffset(2026, 12, 16, 6, 7, 32, TimeSpan.Zero));

    private static SessionStatus Session(string id) => new() { SessionId = id, Title = "t", State = "idle", SessionPid = Environment.ProcessId };

    // Both stores as the app has them, the hook's with nothing open.
    private static AskRequestSources Both(TeammateAskRequestsTests.Team team) => new(new InMemoryAskRequests(), team.Store);

    // The route that reads the pane and the record, and the one that has neither.
    private static async Task<((bool Seen, bool Blind) Typed, string?[] Why, int Reads)> TypeInto(string session, IAskRequests ask)
    {
        var reads = 0;
        Task<string?> Capture(SessionStatus _) { reads++; return Task.FromResult<string?>(PaneFixtures.MacPromptAfterEsc); }
        var seen = await TypingGate.GuardedTypeAsync(Session(session), "hi", (_, _) => Task.FromResult(true), _ => "idle", Capture, _ => true, ask: ask);
        var blind = await TypingGate.GuardedTypeAsync(Session(session), "hi", (_, _) => Task.FromResult(true), null, null, null, ask: ask);
        return ((seen.Typed, blind.Typed), [seen.Refusal, blind.Refusal], reads);
    }

    [Fact]
    public async Task AnOpenTeammateRequestRefusesTypingIntoTheLeadAndNobodyElse()
    {
        var team = new TeammateAskRequestsTests.Team();
        team.Hear(Ask());
        var ask = Both(team);

        var lead = await TypeInto(LeadId, ask);
        Assert.Equal((false, false), lead.Typed);
        Assert.All(lead.Why, w => Assert.Equal(TypingGate.DialogWhy("Allow Bash for tina?"), w));
        Assert.Equal(0, lead.Reads);

        // The teammate's own session has no dialog on it, and neither has another lead.
        Assert.Equal((true, true), (await TypeInto("tina-session", ask)).Typed);
        Assert.Equal((true, true), (await TypeInto("another-lead", ask)).Typed);

        team.Verdict("perm-1", "toolu_perm-1");
        Assert.Equal((true, true), (await TypeInto(LeadId, ask)).Typed);
    }

    public static TheoryData<string> NotShown => ["question", "plan", "over-the-cap", "unusable"];

    // Not shown, and on the lead's terminal all the same: refused until the lead's own record
    // has had time to say it is waiting, and not for longer.
    [Theory]
    [MemberData(nameof(NotShown))]
    public async Task ARequestThatIsNotShownHoldsTypingIntoItsLeadForAMoment(string what)
    {
        var team = new TeammateAskRequestsTests.Team();
        var mail = new TeamMailbox.Mail([Ask(what == "question" ? "AskUserQuestion" : what == "plan" ? "ExitPlanMode" : "Bash")], [], []);
        if (what == "unusable") mail = new TeamMailbox.Mail([], [], []) { Unusable = true };
        if (what == "over-the-cap")
        {
            team.Hear(Enumerable.Range(0, TeammateAskRequests.MostOpenPerTeam + 1).Select(i => Ask(id: "p" + i)).ToArray());
            foreach (var r in team.Open) team.Store.Withdraw(r);
        }
        else team.Hear(Folder, mail);
        var ask = Both(team);
        Assert.Empty(ask.AllOpenFor(LeadId));

        var lead = await TypeInto(LeadId, ask);
        Assert.Equal((false, false), lead.Typed);
        Assert.All(lead.Why, w => Assert.Equal(TypingGate.LetGoWhy, w));
        Assert.Equal((true, true), (await TypeInto("tina-session", ask)).Typed);

        team.Now += AskRequests.LetGoWindow;
        Assert.Equal((true, true), (await TypeInto(LeadId, ask)).Typed);
    }
}
