using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: the desk panel answering a real teammate's approval on this machine, with nobody at a screen and nothing
// hand-wired. The proof for what QA cannot click: the session is SessionManager.NewLocalChat's (the panel's own,
// with the real key seams), the store is TeammateSessions.Start's over this machine's real status folders and team
// mailboxes, and the key goes into the real lead pane through TerminalFocuser.
//
// Off unless ORBWEAVER_TEAMMATE_LIVE_PROOF=1. Never in a suite: it presses a real key into a real pane. Set up a lead with a
// teammate that is asking (its dialog standing in the lead's tmux pane), then:
//
//   ORBWEAVER_TEAMMATE_LIVE_PROOF=1 ORBWEAVER_TEAMMATE_LIVE_PANE=%3 ORBWEAVER_TEAMMATE_LIVE_ANSWER=yes \
//     dotnet test tests/UiTests -c Release -- --filter-class Orbweaver.Tests.TeammateDeskLiveProofTests
//
// PANE is the lead's tmux pane id as its status file records it; ANSWER is yes or no. It prints a timestamped
// transcript (also to $TMPDIR/cb568-teammate-live.txt): the lead it found, the card the store opened, the option
// pressed, every note the panel wrote, and whether the card closed. For a stopped teammate, kill it first: Yes must
// print the "has stopped" note and leave the card open; No must close it.
//
// It does not run the installed app's own store: a second one, in this process, reads the same mailboxes. Nothing
// here writes a mailbox; the key is the only thing that answers.
[Collection("Settings")]
public class TeammateDeskLiveProofTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable("ORBWEAVER_TEAMMATE_LIVE_" + name);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<string> _log = new();

    private void Say(string line)
    {
        var s = $"[{DateTime.UtcNow:HH:mm:ss.fff}Z +{_clock.Elapsed.TotalSeconds,5:F1}s] {line}";
        _log.Add(s);
        Console.WriteLine(s);
    }

    private static async Task<bool> Until(Func<bool> done, TimeSpan within)
    {
        var end = DateTime.UtcNow + within;
        while (!done() && DateTime.UtcNow < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
        }
        return done();
    }

    [AvaloniaFact]
    public async Task TheDeskPanelAnswersARealTeammatesCard()
    {
        Assert.SkipUnless(Env("PROOF") == "1", "a live proof that presses a real key into a real lead pane; set ORBWEAVER_TEAMMATE_LIVE_PROOF=1 (see the comment at the top of this file)");
        var pane = Env("PANE") ?? throw new InvalidOperationException("set ORBWEAVER_TEAMMATE_LIVE_PANE to the lead's tmux pane id");
        var yes = (Env("ANSWER") ?? "yes").Equals("yes", StringComparison.OrdinalIgnoreCase);
        var reply = OrbweaverSettings.ClaudeCodeReplyEnabled;
        var shared = AskRequests.Shared;
        var screen = TeammateScreen.Shared;
        try
        {
            OrbweaverSettings.ClaudeCodeReplyEnabled = true;
            var (leadId, status) = SessionManager.HeadlessSnapshot(honourOrbLifetime: false).Single(s => s.Status.TmuxPane == pane);
            Say($"lead {leadId} pane={pane} state={status.State}");

            var dirs = new[] { StatusDirectory.Path(), StatusDirectory.LegacyPath() };
            var store = new AskRequestSources([.. TeammateSessions.Start(new InMemoryAskRequests(), dirs, ClaudeDesktopManager.ProcessAlive, l => Say("store " + l))]);
            AskRequests.Shared = store;
            Assert.True(await Until(() => store.OpenFor(leadId) is not null, TimeSpan.FromSeconds(30)), "no teammate card opened for the lead in 30 s");
            var card = store.OpenFor(leadId)!;
            Say($"card {card.Id} teammate={card.Teammate} stopped={store.TeammateStopped(card.Id)}");

            using var chat = SessionManager.NewLocalChat(leadId, status);
            chat.UpdateStatus(status);
            Assert.True(await Until(() => chat.Prompt is not null, TimeSpan.FromSeconds(15)), "the panel showed no buttons");
            Say("options " + string.Join(" | ", chat.Prompt!.Options.Select(o => $"{o.Key}={o.Label}")));
            var option = chat.Prompt.Options.First(o => o.Label == (yes ? "Yes" : "No"));

            var notesBefore = chat.History.Count;
            Say($"press {option.Key} ({option.Label})");
            await chat.AnswerAsync(option);
            await Until(() => store.OpenFor(leadId)?.Id != card.Id, TimeSpan.FromSeconds(10));
            foreach (var t in chat.History.Skip(notesBefore).Where(t => t.Role == ChatRole.System)) Say("note " + t.Text);
            var closed = store.OpenFor(leadId)?.Id != card.Id;
            Say($"result card {(closed ? "closed" : "still open")}");

            Assert.DoesNotContain(chat.History, t => t.Text.Contains("key-unwired", StringComparison.Ordinal));
        }
        finally
        {
            AskRequests.Shared = shared;
            TeammateScreen.Shared = screen;
            OrbweaverSettings.ClaudeCodeReplyEnabled = reply;
            try { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "cb568-teammate-live.txt"), _log); } catch { }
        }
    }
}
