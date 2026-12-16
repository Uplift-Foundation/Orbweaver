using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: the mailbox an agent team passes its approvals through. The recording is
// a real one (Claude Code 2.1.348, a haiku lead with two teammates in tmux panes,
// 2026-12-15): every change to the team's files in the order it happened, with the
// lead's signature fields removed and the team folders renamed.
public class TeamMailboxTests
{
    internal sealed record Recorded(string File, string Text);

    internal static IReadOnlyList<Recorded> Recording(string name = "recorded-2.1.348") =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "team-mailbox", name + ".jsonl"))
            .Where(l => l.Length > 0)
            .Select(l =>
            {
                using var doc = JsonDocument.Parse(l);
                return new Recorded(doc.RootElement.GetProperty("file").GetString()!, doc.RootElement.GetProperty("rows").GetRawText());
            }).ToList();

    private static string Rows(params (string From, object Body)[] rows) =>
        JsonSerializer.Serialize(rows.Select(r => new { from = r.From, text = r.Body as string ?? JsonSerializer.Serialize(r.Body), read = false }));

    private static Dictionary<string, object?> Asking(string id = "perm-1", string agent = "tina") => new()
    {
        ["type"] = "permission_request", ["request_id"] = id, ["agent_id"] = agent, ["tool_name"] = "Bash",
        ["tool_use_id"] = "toolu_1", ["description"] = "Make a file", ["input"] = new { command = "touch a.txt" },
        ["permission_suggestions"] = new[] { new { type = "setMode" } },
    };

    private static Dictionary<string, object?> Verdict(string subtype = "success") => new()
    {
        ["type"] = "permission_response", ["request_id"] = "perm-1", ["subtype"] = subtype, ["tool_use_id"] = "toolu_1",
    };

    [Fact]
    public void EveryRequestInTheRecordingIsReadWhole()
    {
        var all = Recording().SelectMany(r => TeamMailbox.Parse(r.Text)!.Requests.Select(q => (r.File, q))).ToList();

        Assert.Equal(6, all.Count);
        Assert.All(all, a => Assert.EndsWith("/inboxes/team-lead.json", a.File));
        Assert.All(all, a => Assert.NotEqual("", a.q.Description + a.q.Tool));

        var first = all[0].q;
        Assert.Equal("perm-1797401252183-kobumkm", first.RequestId);
        Assert.Equal("tina", first.Teammate);
        Assert.Equal("Bash", first.Tool);
        Assert.Equal("toolu_01U7qJeZzdHLWnF2qmWoqTaB", first.ToolUseId);
        Assert.Equal("Create empty file made-by-tina.txt in the project directory", first.Description);
        Assert.Equal("touch /private/tmp/cb568/proj/made-by-tina.txt", first.Input.GetProperty("command").GetString());
        Assert.Equal(2, first.Suggestions!.Value.GetArrayLength());
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 6, 7, 32, 183, TimeSpan.Zero), first.At);

        // A teammate's question arrives the same way. It is read here and left to its
        // own ticket (CB-562) by whoever consumes it.
        var question = Assert.Single(all, a => a.q.Tool == AskFormTranscript.ToolName).q;
        Assert.Equal("Which color should the button be?", question.Input.GetProperty("questions")[0].GetProperty("question").GetString());
    }

    [Fact]
    public void EveryVerdictInTheRecordingNamesARequestItAnswers()
    {
        var mail = Recording().Select(r => (r.File, Mail: TeamMailbox.Parse(r.Text)!)).ToList();
        var asked = mail.SelectMany(m => m.Mail.Requests).ToDictionary(q => q.RequestId);
        var said = mail.SelectMany(m => m.Mail.Responses.Select(v => (m.File, v))).ToList();

        Assert.Equal(5, said.Count);
        Assert.Equal(3, said.Count(s => s.v.Allowed));
        Assert.All(said, s =>
        {
            var q = asked[s.v.RequestId];
            Assert.Equal(q.ToolUseId, s.v.ToolUseId);
            Assert.EndsWith($"/inboxes/{q.Teammate}.json", s.File);
        });
    }

    // The emptied file is a mailbox with nothing in it; the rest are not mailboxes.
    [Fact]
    public void AnEmptiedMailboxIsReadAndAHalfWrittenOneIsNot()
    {
        var empty = TeamMailbox.Parse("[]")!;
        Assert.Empty(empty.Requests);
        Assert.Empty(empty.Responses);

        var whole = Rows(("tina", Asking()));
        Assert.Single(TeamMailbox.Parse(whole)!.Requests);
        foreach (var bad in new[] { null, "", "  \n", whole[..(whole.Length / 2)], "{\"from\":\"tina\"}", "nonsense" })
            Assert.Null(TeamMailbox.Parse(bad));
    }

    [Fact]
    public void OtherRowsInTheSameFileDoNotHideARequestOrAVerdict()
    {
        var text = "[7, null, \"x\", {\"from\":3,\"text\":\"{}\"}, {\"from\":\"omar\"}," +
            Rows(("omar", "ready"), ("omar", "{not json after all"), ("omar", new { type = "idle_notification" }),
                ("omar", new { type = "something_new", request_id = "perm-9" }), ("omar", new { type = 4 }),
                ("tina", Asking()), ("team-lead", Verdict()), ("omar", Asking("perm-2", "omar")))[1..];

        var mail = TeamMailbox.Parse(text)!;

        Assert.Equal(["perm-1", "perm-2"], mail.Requests.Select(r => r.RequestId));
        Assert.Equal("perm-1", Assert.Single(mail.Responses).RequestId);
        Assert.False(mail.Unusable);
        Assert.All(Recording(), r => Assert.False(TeamMailbox.Parse(r.Text)!.Unusable));
    }

    [Theory]
    [InlineData("request_id")]
    [InlineData("tool_name")]
    [InlineData("tool_use_id")]
    [InlineData("agent_id")]
    [InlineData("input")]
    public void ARequestMissingWhatACardNeedsIsSkipped(string field)
    {
        var missing = Asking();
        missing.Remove(field);
        var wrongKind = Asking();
        wrongKind[field] = new[] { 1 };

        foreach (var body in new[] { missing, wrongKind })
        {
            var mail = TeamMailbox.Parse(Rows(("tina", body), ("omar", Asking("perm-2", "omar"))))!;
            Assert.Equal("perm-2", Assert.Single(mail.Requests).RequestId);
            Assert.True(mail.Unusable);
        }
    }

    [Fact]
    public void ADescriptionSuggestionsAndATimeAreOptional()
    {
        var bare = Asking();
        bare.Remove("description");
        bare["permission_suggestions"] = "none";

        var request = Assert.Single(TeamMailbox.Parse(Rows(("tina", bare)))!.Requests);

        Assert.Equal("", request.Description);
        Assert.Null(request.Suggestions);
        Assert.Null(request.At);
    }

    // A message can hold any text its sender likes, so who sent it decides: a
    // teammate asks only for itself, and only the lead answers.
    [Fact]
    public void ARowSpeaksOnlyForItsOwnSender()
    {
        Assert.Empty(TeamMailbox.Parse(Rows(("omar", Asking(agent: "tina"))))!.Requests);
        Assert.Empty(TeamMailbox.Parse(Rows(("omar", Verdict())))!.Responses);
        Assert.Single(TeamMailbox.Parse(Rows(("team-lead", Verdict())))!.Responses);
    }

    // Believed only about its own sender, and only with a time to compare.
    [Fact]
    public void AnIdleNoticeNamesItsSenderAndItsTime()
    {
        object Idle(string who, string? at) => new { type = "idle_notification", from = who, timestamp = at };

        Assert.Equal(6, Recording().Sum(r => TeamMailbox.Parse(r.Text)!.Idles.Count));
        Assert.Equal(new TeamMailbox.Idle("tina", new DateTimeOffset(2026, 12, 16, 6, 8, 9, 384, TimeSpan.Zero)),
            Assert.Single(TeamMailbox.Parse(Rows(("tina", Idle("tina", "2026-12-16T06:08:09.384Z"))))!.Idles));
        Assert.Empty(TeamMailbox.Parse(Rows(("omar", Idle("tina", "2026-12-16T06:08:09.384Z")), ("tina", Idle("tina", null)), ("tina", Idle("tina", "soon"))))!.Idles);
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("error", false)]
    [InlineData("later", false)]
    public void OnlySuccessIsAYes(string subtype, bool allowed) =>
        Assert.Equal(allowed, Assert.Single(TeamMailbox.Parse(Rows(("team-lead", Verdict(subtype))))!.Responses).Allowed);

    [Theory]
    [InlineData("request_id")]
    [InlineData("tool_use_id")]
    public void AVerdictThatNamesNoRequestIsSkipped(string field)
    {
        var missing = Verdict();
        missing.Remove(field);
        Assert.Empty(TeamMailbox.Parse(Rows(("team-lead", missing)))!.Responses);
    }

    // Text cut in the middle of an emoji: System.Text.Json parses the row and throws
    // only when the string is asked for.
    [Fact]
    public void ATextCutInsideAnEmojiCostsThatRowAndNoOther()
    {
        var text = "[{\"from\":\"omar\",\"text\":\"done \\ud83d\"}," + Rows(("tina", Asking()))[1..];
        Assert.Equal("perm-1", Assert.Single(TeamMailbox.Parse(text)!.Requests).RequestId);
    }
}
