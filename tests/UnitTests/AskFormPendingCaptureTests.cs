using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-373, the half the single-select pane capture does not cover: while a real AskUserQuestion
/// dialog is pending in a tracked session, what Orbweaver holds for it (the hook-written status
/// file and Claude Code's own session record) and what the narrow team-lead pane gives
/// PromptFromScreen decide whether a peer asks and gets the question back, or skips it as
/// `not-waiting` / gets `no-prompt`.
///
/// The files are a real capture taken on the Mac mini in a detached tmux session 60 columns wide
/// (Captures/cb373/pending-w60), committed as captured except for scrubbing: the home path in
/// status.json's transcript_path and the bridgeSessionId in the session record were replaced, and
/// nothing else was edited. hook-events.jsonl (the hook payloads logged
/// while the dialog was pending), status.json (the Orbweaver status file), session-record.json
/// (~/.claude/sessions/pid.json) and pane.txt (tmux capture-pane -p). Until the capture is
/// committed these tests fail on the missing files, by design.
/// </summary>
public class AskFormPendingCaptureTests
{
    private static string File(string name) =>
        Cb373Captures.PathOf(System.IO.Path.Combine("pending-w60", name));

    private static string Pane => System.IO.File.ReadAllText(File("pane.txt"));

    private static SessionStatus CapturedStatus() =>
        JsonSerializer.Deserialize<SessionStatus>(System.IO.File.ReadAllText(File("status.json")))!;

    private static string? CapturedRecordStatus()
    {
        using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(File("session-record.json")));
        return doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
    }

    private static string PaneWithoutDialog()
    {
        var lines = Pane.Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains('☐'));
        Assert.True(at > 0, "the captured pane holds the dialog's header row");
        return string.Join('\n', lines.Take(at - 1));
    }

    [Fact]
    public void The_hooks_logged_the_ask_user_question_call_while_it_was_pending()
    {
        var log = System.IO.File.ReadAllText(File("hook-events.jsonl"));

        Assert.Contains("PreToolUse", log);
        Assert.Contains("AskUserQuestion", log);
    }

    // The captured status.json already says `waiting`, so the promotion is shown from the states the
    // roster would hold without it: the hook's `generating` or `idle`, plus the captured record.
    [Theory]
    [InlineData("generating")]
    [InlineData("idle")]
    public void The_record_of_the_pending_session_makes_the_roster_say_waiting(string hookState)
    {
        var status = CapturedStatus();
        status.State = hookState;
        Assert.Equal("waiting", CapturedRecordStatus());

        SessionManager.ApplyRecordWaiting(status, "captured", (_, _) => CapturedRecordStatus());

        Assert.Equal("waiting", status.State);
    }

    [Fact]
    public void The_narrow_pane_of_the_pending_session_offers_the_question()
    {
        var prompt = MirrorProtocol.PromptFromScreen(Pane);

        Assert.NotNull(prompt);
        Assert.NotEmpty(prompt!.Options);
    }

    // Negative controls: the same status file with a record that says the session is at its
    // prompt, and the same pane with its dialog rows removed, say not waiting and no prompt.
    [Fact]
    public void Without_a_dialog_the_roster_does_not_say_waiting()
    {
        var status = CapturedStatus();
        status.State = "idle";

        SessionManager.ApplyRecordWaiting(status, "captured", (_, _) => "idle");

        Assert.Equal("idle", status.State);
    }

    [Fact]
    public void Without_the_dialog_rows_the_narrow_pane_offers_no_prompt()
    {
        Assert.Null(MirrorProtocol.PromptFromScreen(PaneWithoutDialog()));
    }
}
