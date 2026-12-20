using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;

namespace Orbweaver.Tests;

public class MuseTaskRunsSessionTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private static long Sec(int minutesAgo) => new DateTimeOffset(Now.AddMinutes(-minutesAgo)).ToUnixTimeSeconds();

    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void Runs_become_turns_oldest_first_with_summary_or_error_text()
    {
        var turns = MuseTaskRunsSession.Turns(J($$"""
            {"runs":[
              {"job_id":"j","scheduled_for_utc":{{Sec(10)}},"status":"failed","error_text":"boom"},
              {"job_id":"j","scheduled_for_utc":{{Sec(70)}},"status":"completed","result_summary":"all ⁦good⁩"},
              {"job_id":"j","status":"queued"}
            ]}
            """), Now);
        Assert.Equal(3, turns.Count);
        Assert.Equal("run · queued", turns[0].Text);                       // no time: sorts first
        Assert.Contains("completed", turns[1].Text);
        Assert.EndsWith("\nall good", turns[1].Text);
        Assert.EndsWith("\nboom", turns[2].Text);
        Assert.All(turns, t => Assert.Equal(ChatRole.Assistant, t.Role));
    }

    [Fact]
    public void A_status_less_run_shows_only_its_time_and_a_bad_shape_is_no_turns()
    {
        var one = MuseTaskRunsSession.Turns(J($$"""{"runs":[{"scheduled_for_utc":{{Sec(5)}}}]}"""), Now);
        Assert.DoesNotContain("·", one.Single().Text);
        Assert.Empty(MuseTaskRunsSession.Turns(J("{}"), Now));
        Assert.Empty(MuseTaskRunsSession.Turns(J("{\"runs\":3}"), Now));
    }

    [Fact]
    public async Task Load_asks_for_twenty_runs_of_that_job_and_is_read_only()
    {
        var gw = new ScriptedMuseGateway(_ => Ok($$"""{"runs":[{"scheduled_for_utc":{{Sec(5)}},"status":"completed","result_summary":"ok"}]}"""));
        var s = new MuseTaskRunsSession("muse:task:J9", "Daily", () => gw, () => Now);
        var states = new List<RemoteChatState>();
        var replaced = 0;
        s.StateChanged += states.Add;
        s.HistoryReplaced += () => replaced++;
        await s.LoadAsync(CancellationToken.None);

        Assert.Equal("/tasks/runs?limit=20&job_id=J9", gw.Requests.Single().Path);
        Assert.Single(s.History);
        Assert.Equal([RemoteChatState.Connecting, RemoteChatState.Connected], states);
        Assert.Equal(1, replaced);
        Assert.True(s.IsReadOnly);
        Assert.Null(s.ReplyUrl);
        Assert.Equal("Daily", s.DisplayName);
        Assert.Equal("muse:task:J9", s.SessionId);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("x"));
        s.Cancel();
        s.PanelClosed();
        s.TurnAdded += _ => { }; s.TurnUpdated += _ => { }; s.ReadOnlyChanged += () => { };
    }

    [Fact]
    public async Task No_gateway_failed_read_and_cancellation()
    {
        var none = new MuseTaskRunsSession("muse:task:J", "T", () => null);
        await none.LoadAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Disconnected, none.State);

        var bad = new MuseTaskRunsSession("J", "T", () => new ScriptedMuseGateway(_ => Failed()));
        await bad.LoadAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Error, bad.State);

        var cancelled = new MuseTaskRunsSession("J", "T", () => new ScriptedMuseGateway(_ => Ok("{}")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await cancelled.LoadAsync(cts.Token);
        Assert.Empty(cancelled.History);
    }

    [Fact]
    public async Task Panel_opened_loads_in_the_background()
    {
        var s = new MuseTaskRunsSession("J", "T", () => new ScriptedMuseGateway(_ => Ok("{\"runs\":[]}")));
        var done = new TaskCompletionSource();
        s.HistoryReplaced += () => done.TrySetResult();
        s.PanelOpened();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
