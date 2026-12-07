using Xunit;

namespace Orbweaver.Tests;

// CB-373: the host's transcript path, read on real output. RemoteMirrorServer.ReadPromptAsync
// calls AskFormTranscript.CallForWhy(screen, status.TranscriptPath); #495 and #519 pinned the
// pane side, but the session transcript they used was a single row. Here the host holds the
// real 60-column pane and the real, whole session transcript JSONL of a single-select
// AskUserQuestion left pending on the Mac mini (Captures/cb373/real-w60, made by the machines
// runner), and the real peer asks for the prompt over the protocol.
// Scrub: the pane is byte-identical to the capture. The two transcripts had one mechanical sed
// pass and no other edit: the home path (the user's account folder under /Users) became
// /Users/user, the account name became user, the user's first name became User, and the two
// personal e-mail addresses in the loaded memory text became user@example.invalid. Every row
// is still valid JSON (36 and 51 rows).
// Observation: the peer gets the question and its options back with call=found, not no-prompt.
public partial class MirrorRoundTripTests
{
    private const string RealDir = "real-w60";

    private static string RealPane() => Cb373Captures.Screen(RealDir + "/pane");

    private static string RealTranscript() => Cb373Captures.PathOf(RealDir + "/session-transcript.jsonl");

    [Fact]
    public async Task APeerIsOfferedTheQuestionFromTheRealPaneAndTheRealSessionTranscript()
    {
        var harness = new Harness(_dir) { Screen = RealPane() };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("ask", RealTranscript(), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        var call = AskFormTranscript.PendingCall(File.ReadLines(RealTranscript()));
        Assert.NotNull(call);
        var asked = Assert.Single(call!.Questions);
        Assert.Equal(3, asked.Options.Count);
        Assert.False(asked.MultiSelect);

        var (prompt, error) = await harness.Client.FetchPromptAsync("ask");

        Assert.Null(error);
        Assert.Contains(asked.Question, prompt!.Title);
        Assert.False(prompt.MultiSelect);
        // The wire prompt is the whole dialog as the pane shows it: the three described options,
        // then the dialog's own "Type something." and "Chat about this" rows.
        Assert.Equal(5, prompt.Options.Count);
        for (var i = 0; i < asked.Options.Count; i++)
            Assert.Contains(asked.Options[i], prompt.Options[i].Label);
        Assert.Contains("Type something", prompt.Options[3].Label);
        Assert.Contains("Chat about this", prompt.Options[4].Label);
        Assert.Contains(log, l => l.Contains("-> ok") && l.EndsWith("call=found"));
    }

    // Negative control (a): the same pane, but the transcript is the session once the dialog was
    // answered, so its tool_result names the call and the transcript offers no form.
    [Fact]
    public async Task ARealTranscriptWithTheAnsweringToolResultOffersNoFormFromTheTranscript()
    {
        var answered = Cb373Captures.PathOf(RealDir + "/session-transcript-answered.jsonl");
        Assert.Null(AskFormTranscript.PendingCall(File.ReadLines(answered)));

        var harness = new Harness(_dir) { Screen = RealPane() };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("ask", answered, s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        await harness.Client.FetchPromptAsync("ask");

        var line = Assert.Single(log, l => l.Contains("-> ok") || l.Contains("-> err"));
        Assert.EndsWith("call=no:" + AskFormTranscript.NoPendingCall, line);
    }

    // Negative control (b): the real transcript still holds the pending call, but the pane is the
    // capture with its dialog rows removed, so the peer is answered no-prompt.
    [Fact]
    public async Task TheRealTranscriptWithNoDialogOnScreenIsAnsweredNoPrompt()
    {
        var call = AskFormTranscript.PendingCall(File.ReadLines(RealTranscript()));
        Assert.NotNull(call);
        var first = call!.Questions[0].Options[0];
        var lines = RealPane().Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains(first));
        Assert.True(at > 0);
        var screen = string.Join('\n', lines.Take(at));
        Assert.DoesNotContain(AskFormTranscript.FormFooter, screen);

        var harness = new Harness(_dir) { Screen = screen };
        harness.AddSession("ask", RealTranscript(), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        Assert.Equal(new RemoteMirrorClient.PromptOutcome(null, MirrorProtocol.ErrNoPrompt),
            await harness.Client.FetchPromptAsync("ask"));
    }
}
