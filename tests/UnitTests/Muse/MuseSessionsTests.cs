using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// MuseSessions holds a process-wide snapshot, a Changed event and a nudge
// semaphore, so every test in this class runs alone.
[CollectionDefinition("MuseSessions", DisableParallelization = true)]
public sealed class MuseSessionsCollection { }

[Collection("MuseSessions")]
public sealed class MuseSessionsTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    public MuseSessionsTests()
    {
        MuseSessions.Stop();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        MuseSessions.TakeNudge();
    }

    public void Dispose()
    {
        MuseSessions.Stop();
        MuseSessions.RuntimeFactory = null!;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private const string OneSession =
        "{\"sessions\":[{\"session_id\":\"s1\",\"title\":\"Main\",\"is_primary\":true,\"pinned\":false,\"archived\":false," +
        "\"snippet\":\"hi\",\"unread_count\":2,\"updated_at_ms\":1764331200000}]}";
    private const string OneTask =
        "{\"schedules\":[{\"id\":\"t1\",\"title\":\"Digest\",\"enabled\":true,\"is_heartbeat\":false,\"cadence\":{\"kind\":\"daily\"},\"next_run_at_utc\":1764417600}]}";
    private const string NoRuns = "{\"runs\":[]}";

    private sealed class FakeGateway : IMuseGateway
    {
        public readonly List<string> Paths = [];
        public readonly Channel<JsonElement> Records = Channel.CreateUnbounded<JsonElement>();
        public Func<MuseRequest, MuseReply> Reply = DefaultReply;
        public Exception? FailWith;
        public Exception? DisposeFails;
        public int Disposals, Subscriptions;
        // When set, a subscription that is cancelled does not finish until this completes.
        public TaskCompletionSource? HoldSubscriptionEnd;
        public event Action<Exception?>? Closed;

        public static MuseReply Ok(string result) =>
            new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + result + "}"));

        public static MuseReply DefaultReply(MuseRequest r) => r.Path.Split('?')[0] switch
        {
            "/api/session/list" => Ok(OneSession),
            "/tasks" => Ok(OneTask),
            "/tasks/runs" => Ok(NoRuns),
            _ => new MuseReply(404, [], []),
        };

        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            lock (Paths) Paths.Add(request.Path);
            if (FailWith is { } e) throw e;
            return Task.FromResult(Reply(request));
        }

        public async IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Subscriptions);
            try
            {
                await foreach (var r in Records.Reader.ReadAllAsync(ct)) yield return r;
            }
            finally
            {
                if (HoldSubscriptionEnd is { } hold) await hold.Task;
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return DisposeFails is { } e ? throw e : ValueTask.CompletedTask;
        }

        public void Close(Exception? reason = null) => Closed?.Invoke(reason);
        public string[] Requested() { lock (Paths) return Paths.ToArray(); }
    }

    private sealed class Rig
    {
        public readonly MuseStepState St = new();
        public readonly MuseLiveState Live = new();
        public readonly Queue<(IMuseGateway? Gateway, MuseLinkState State)> Connects = new();
        public int ConnectCalls, StampCalls;
        public string? Stamp = "stamp-1";

        public Task<(IMuseGateway?, MuseLinkState)> Connect(CancellationToken ct)
        {
            ConnectCalls++;
            return Task.FromResult(Connects.Dequeue());
        }

        public Rig Will(IMuseGateway g) { Connects.Enqueue((g, MuseLinkState.Connected)); return this; }
        public Rig Will(MuseLinkState s) { Connects.Enqueue((null, s)); return this; }

        public Task<MuseStepResult> Step(bool enabled = true, CancellationToken ct = default) =>
            MuseSessions.StepAsync(enabled, Connect, () => { StampCalls++; return Stamp; }, St, Live, Now, ct);
    }

    // ── a step ───────────────────────────────────────────────────────────────

    // A Restart that lands while the old loop's last read is still running (a read that does not look at its
    // token) has started the next loop by the time the old one gets to hand over its gateway. The old gateway must
    // not replace the new loop's, and the old loop's cleanup must not clear it. The read is held so the order is forced.
    [Fact]
    public async Task A_loop_cancelled_during_its_last_read_does_not_publish_its_gateway_over_the_next_loops()
    {
        var oldGw = new FakeGateway();
        var newGw = new FakeGateway();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldGw.Reply = r => { entered.TrySetResult(); gate.Task.Wait(Wait); return FakeGateway.DefaultReply(r); };
        IMuseGateway next = oldGw;
        MuseSessions.RuntimeFactory = () =>
        {
            var g = next;
            return new MuseRuntime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((g, MuseLinkState.Connected)), () => "stamp", () => Now);
        };

        var oldLoop = MuseSessions.Restart();
        await entered.Task.WaitAsync(Wait);

        next = newGw;
        var newLoop = MuseSessions.Restart();
        using var cts = new CancellationTokenSource(Wait);
        while (!ReferenceEquals(MuseSessions.CurrentGateway, newGw)) { cts.Token.ThrowIfCancellationRequested(); await Task.Yield(); }

        gate.SetResult();
        await oldLoop.WaitAsync(Wait);

        Assert.Same(newGw, MuseSessions.CurrentGateway);
        Assert.Equal(1, oldGw.Disposals);   // the old gateway was closed with the old loop
        Assert.Equal(0, newGw.Disposals);
        Assert.False(newLoop.IsCompleted);
    }

    [Fact]
    public async Task A_full_step_reads_the_three_lists_publishes_and_waits_five_seconds()
    {
        var gw = new FakeGateway();
        var rig = new Rig().Will(gw);
        var changes = 0;
        void OnChanged() => changes++;
        MuseSessions.Changed += OnChanged;
        try
        {
            var step = await rig.Step();

            Assert.Equal(["/api/session/list", "/tasks", "/tasks/runs?limit=40", "/identity"], gw.Requested());
            Assert.Equal(MuseLinkState.Connected, step.Snapshot.Link);
            Assert.Equal("Connected", step.Snapshot.StatusText);
            Assert.Equal(MuseSessions.ConnectedEvery, step.Wait);
            var chat = Assert.Single(step.Snapshot.Chats);
            Assert.Equal(("s1", "Main", true, "hi", 2), (chat.SessionId, chat.Title, chat.IsPrimary, chat.Snippet, chat.Unread));
            Assert.Equal("idle", chat.State);
            var task = Assert.Single(step.Snapshot.Tasks);
            Assert.Equal(("t1", "Digest", "daily"), (task.Id, task.Title, task.CadenceKind));
            Assert.Same(step.Snapshot, MuseSessions.Snapshot());
            Assert.True(rig.St.GatewayChanged);
            Assert.Equal(1, changes);

            // The second step reuses the gateway and, with nothing different, does not announce a change.
            var again = await rig.Step();
            Assert.Equal(1, rig.ConnectCalls);
            Assert.False(rig.St.GatewayChanged);
            Assert.Equal(1, changes);
            Assert.Equal(7, gw.Requested().Length);   // the identity is read once, not on the second poll
            Assert.Equal(MuseLinkState.Connected, again.Snapshot.Link);
        }
        finally { MuseSessions.Changed -= OnChanged; }
    }

    [Fact]
    public async Task A_session_the_live_state_says_is_working_is_generating_in_the_snapshot()
    {
        var gw = new FakeGateway();
        var rig = new Rig().Will(gw);
        rig.Live.Apply(J("{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"s1\",\"activity_code\":\"working\"}}"), Now, "s1");

        var step = await rig.Step();

        Assert.Equal("generating", step.Snapshot.Chats[0].State);
    }

    [Fact]
    public async Task With_museEnabled_off_a_step_makes_no_call_on_any_seam_and_publishes_the_empty_snapshot()
    {
        var rig = new Rig();
        MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "x", [new MuseChat("a", "A", true, false, false, "idle", "", 0, Now)], []));

        var step = await rig.Step(enabled: false);

        Assert.Equal(0, rig.ConnectCalls);
        Assert.Equal(0, rig.StampCalls);
        Assert.Same(MuseSnapshot.Empty, step.Snapshot);
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());
        Assert.Equal(MuseSessions.IdleEvery, step.Wait);
    }

    [Fact]
    public async Task Switching_off_while_connected_closes_the_gateway_and_makes_no_further_request()
    {
        var gw = new FakeGateway();
        var rig = new Rig().Will(gw);
        await rig.Step();
        var before = gw.Requested().Length;
        var stamps = rig.StampCalls;

        await rig.Step(enabled: false);

        Assert.Equal(1, gw.Disposals);
        Assert.Null(rig.St.Gateway);
        Assert.Equal(before, gw.Requested().Length);
        Assert.Equal(stamps, rig.StampCalls);   // a disabled step reads nothing, not even the stamp
    }

    [Theory]
    [InlineData("Waking", "Waking your Muse…")]
    [InlineData("Unreachable", "Could not reach muse.ai")]
    [InlineData("SignInExpired", "Muse sign-in expired. Sign in again below")]
    [InlineData("Connecting", "Connecting…")]
    public async Task A_link_that_could_not_connect_says_why_keeps_the_last_lists_and_waits_thirty_seconds(string stateName, string text)
    {
        var state = Enum.Parse<MuseLinkState>(stateName);
        var rig = new Rig().Will(new FakeGateway());
        var good = (await rig.Step()).Snapshot;
        // Lose the gateway, then fail to get another.
        rig.St.Closed = true;
        rig.Will(state);

        var step = await rig.Step();

        Assert.Equal(state, step.Snapshot.Link);
        Assert.Equal(text.StartsWith("Waking") ? MuseScan.WakingLine : text, step.Snapshot.StatusText);
        Assert.Equal(good.Chats, step.Snapshot.Chats);
        Assert.Equal(good.Tasks, step.Snapshot.Tasks);
        Assert.Equal(MuseSessions.IdleEvery, step.Wait);
    }

    [Theory]
    [InlineData("Connected", "Connected")]
    [InlineData("Off", "")]
    public void StatusFor_words_each_state(string stateName, string expected) =>
        Assert.Equal(expected, MuseSessions.StatusFor(Enum.Parse<MuseLinkState>(stateName)));

    // ── sign-in expiry ───────────────────────────────────────────────────────

    [Fact]
    public async Task After_SignInExpired_nothing_is_tried_again_until_the_stored_sign_in_changes()
    {
        var rig = new Rig().Will(MuseLinkState.SignInExpired);
        rig.Stamp = "old";

        var first = await rig.Step();
        Assert.Equal(MuseLinkState.SignInExpired, first.Snapshot.Link);
        Assert.Equal(1, rig.ConnectCalls);

        for (var i = 0; i < 5; i++)
        {
            var again = await rig.Step();
            Assert.Equal(MuseLinkState.SignInExpired, again.Snapshot.Link);
            Assert.Equal(MuseSessions.IdleEvery, again.Wait);
        }
        Assert.Equal(1, rig.ConnectCalls);

        // The user imports a new sign-in: the stamp changes and the next step tries.
        rig.Stamp = "new";
        rig.Will(new FakeGateway());
        var recovered = await rig.Step();
        Assert.Equal(2, rig.ConnectCalls);
        Assert.Equal(MuseLinkState.Connected, recovered.Snapshot.Link);
        Assert.Null(rig.St.ExpiredFor);
    }

    [Fact]
    public async Task A_missing_sign_in_is_remembered_the_same_way_as_an_expired_one()
    {
        var rig = new Rig().Will(MuseLinkState.SignInExpired);
        rig.Stamp = null;

        await rig.Step();
        await rig.Step();

        Assert.Equal(1, rig.ConnectCalls);
        Assert.Equal("", rig.St.ExpiredFor);

        // Signing in afterwards is a change.
        rig.Stamp = "fresh";
        rig.Will(new FakeGateway());
        Assert.Equal(MuseLinkState.Connected, (await rig.Step()).Snapshot.Link);
    }

    [Fact]
    public async Task Signing_out_while_connected_drops_the_gateway_and_the_next_connect_finds_no_sign_in()
    {
        var gw = new FakeGateway();
        var rig = new Rig().Will(gw);
        await rig.Step();
        var before = gw.Requested().Length;

        rig.Stamp = null;
        rig.Will(MuseLinkState.SignInExpired);
        var step = await rig.Step();

        Assert.Equal(1, gw.Disposals);
        Assert.Equal(before, gw.Requested().Length);
        Assert.Equal(MuseLinkState.SignInExpired, step.Snapshot.Link);
    }

    // ── a connection that goes wrong ─────────────────────────────────────────

    [Fact]
    public async Task A_gateway_that_has_closed_is_dropped_and_the_next_step_reconnects()
    {
        var first = new FakeGateway();
        var second = new FakeGateway();
        var rig = new Rig().Will(first).Will(second);
        await rig.Step();

        first.Close(new MuseSocketClosedException("gone"));
        var step = await rig.Step();

        Assert.Equal(1, first.Disposals);
        Assert.Same(second, rig.St.Gateway);
        Assert.True(rig.St.GatewayChanged);
        Assert.Equal(MuseLinkState.Connected, step.Snapshot.Link);
        Assert.Equal(2, rig.ConnectCalls);
    }

    [Theory]
    [InlineData("socket")]
    [InlineData("reply")]
    public async Task A_read_that_fails_drops_the_gateway_says_unreachable_and_keeps_the_lists(string how)
    {
        var gw = new FakeGateway();
        var rig = new Rig().Will(gw).Will(new FakeGateway());
        var good = (await rig.Step()).Snapshot;
        var log = new List<string>();

        if (how == "socket") gw.FailWith = new MuseSocketClosedException("gone");
        else gw.Reply = _ => new MuseReply(500, [], Encoding.UTF8.GetBytes("{\"ok\":false}"));
        var step = await MuseSessions.StepAsync(true, rig.Connect, () => rig.Stamp, rig.St, rig.Live, Now, default, log.Add);

        Assert.Equal(MuseLinkState.Unreachable, step.Snapshot.Link);
        Assert.Equal("Could not reach muse.ai", step.Snapshot.StatusText);
        Assert.Equal(good.Chats, step.Snapshot.Chats);
        Assert.Equal(1, gw.Disposals);
        Assert.Null(rig.St.Gateway);
        Assert.Equal(MuseSessions.IdleEvery, step.Wait);
        Assert.Contains(log, l => l.StartsWith("muse: a poll step failed: ") && !l.Contains("gone"));

        // And the step after that reconnects.
        Assert.Equal(MuseLinkState.Connected, (await rig.Step()).Snapshot.Link);
    }

    [Fact]
    public async Task A_cancelled_read_is_not_an_unreachable_link()
    {
        using var cts = new CancellationTokenSource();
        var gw = new FakeGateway { FailWith = new OperationCanceledException(cts.Token) };
        var rig = new Rig().Will(gw);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Step(ct: cts.Token));
        Assert.Equal(0, gw.Disposals);
    }

    [Fact]
    public async Task A_gateway_that_fails_to_dispose_is_still_dropped()
    {
        var gw = new FakeGateway { DisposeFails = new InvalidOperationException("already gone") };
        var rig = new Rig().Will(gw);
        await rig.Step();

        await rig.Step(enabled: false);

        Assert.Equal(1, gw.Disposals);
        Assert.Null(rig.St.Gateway);
    }

    // ── publishing ───────────────────────────────────────────────────────────

    [Fact]
    public void Publish_announces_a_change_once_and_stays_quiet_for_an_identical_snapshot()
    {
        var n = 0;
        void OnChanged() => n++;
        MuseSessions.Changed += OnChanged;
        try
        {
            var chat = new MuseChat("a", "A", true, false, false, "idle", "s", 0, Now);
            var task = new MuseTask("t", "T", true, false, "daily", Now, "ok", "done", Now);
            MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "c", [chat], [task]));
            MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "c", [chat with { }], [task with { }]));
            Assert.Equal(1, n);

            MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "c", [chat with { State = "generating" }], [task]));
            MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "c", [chat with { State = "generating" }], [task with { LastRunSummary = "new" }]));
            Assert.Equal(3, n);
        }
        finally { MuseSessions.Changed -= OnChanged; }
    }

    // ── nudging ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WaitAsync_returns_false_when_the_time_runs_out_and_true_when_nudged()
    {
        Assert.False(await MuseSessions.WaitAsync(TimeSpan.FromMilliseconds(30), CancellationToken.None));

        MuseSessions.PollNow();
        MuseSessions.PollNow();   // a second nudge while one is pending is absorbed
        Assert.True(await MuseSessions.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.False(await MuseSessions.WaitAsync(TimeSpan.FromMilliseconds(30), CancellationToken.None));

        var waiting = MuseSessions.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        await Task.Delay(50);
        MuseSessions.PollNow();
        Assert.True(await waiting.WaitAsync(Wait));
    }

    [Fact]
    public async Task WaitAsync_ends_with_the_cancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MuseSessions.WaitAsync(TimeSpan.FromSeconds(30), cts.Token));
    }

    // ── the subscription ─────────────────────────────────────────────────────

    [Fact]
    public async Task The_subscription_applies_each_record_and_nudges_only_when_something_changed()
    {
        var gw = new FakeGateway();
        var live = new MuseLiveState();
        var nudges = 0;
        using var cts = new CancellationTokenSource();
        var running = MuseSessions.SubscribeAsync(gw, live, () => "s1", () => Now, () => Interlocked.Increment(ref nudges), cts.Token);

        gw.Records.Writer.TryWrite(J("{\"event\":\"nothing.we.know\"}"));
        gw.Records.Writer.TryWrite(J("{\"event\":\"delta.text_append\",\"payload\":{}}"));
        gw.Records.Writer.TryWrite(J("{\"event\":\"sessions.updated\"}"));
        gw.Records.Writer.TryComplete();
        await running.WaitAsync(Wait);

        Assert.Equal(2, nudges);
        Assert.True(live.IsGenerating("s1", Now));
        Assert.Equal(1, gw.Subscriptions);
    }

    [Fact]
    public async Task The_subscription_ends_quietly_on_cancellation_and_on_a_failed_stream()
    {
        var gw = new FakeGateway();
        using var cts = new CancellationTokenSource();
        var running = MuseSessions.SubscribeAsync(gw, new MuseLiveState(), () => null, () => Now, () => { }, cts.Token);
        cts.Cancel();
        await running.WaitAsync(Wait);

        var broken = new ThrowingSubscription();
        await MuseSessions.SubscribeAsync(broken, new MuseLiveState(), () => null, () => Now, () => { }, CancellationToken.None).WaitAsync(Wait);
    }

    private sealed class ThrowingSubscription : IMuseGateway
    {
        public event Action<Exception?>? Closed { add { } remove { } }
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new MuseSocketClosedException("gone");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ── parsing ──────────────────────────────────────────────────────────────

    [Fact]
    public void Chats_are_read_from_the_session_list_and_a_row_without_an_id_is_skipped()
    {
        var chats = MuseSessions.ParseChats(J(
            "{\"sessions\":[" +
            "{\"session_id\":\"a\",\"title\":\"A\",\"is_primary\":true,\"pinned\":true,\"archived\":true,\"snippet\":\"x\",\"unread_count\":3,\"updated_at_ms\":1764331200000}," +
            "{\"title\":\"no id\"}," +
            "{\"session_id\":\"b\",\"unread_count\":99999999999}]}"), new MuseLiveState(), Now);

        Assert.Equal(["a", "b"], chats.Select(c => c.SessionId));
        Assert.Equal((true, true, true, 3), (chats[0].IsPrimary, chats[0].Pinned, chats[0].Archived, chats[0].Unread));
        Assert.Equal(new DateTime(2025, 11, 28, 12, 0, 0, DateTimeKind.Utc), chats[0].LastActivityUtc);
        Assert.Equal(int.MaxValue, chats[1].Unread);
        Assert.Equal(DateTime.MinValue, chats[1].LastActivityUtc);
        Assert.Equal("", chats[1].Title);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"sessions\":3}")]
    public void A_list_that_is_not_a_list_is_empty(string json) =>
        Assert.Empty(MuseSessions.ParseChats(J(json), new MuseLiveState(), Now));

    [Fact]
    public void Tasks_carry_the_newest_run_per_job_and_its_summary_or_error()
    {
        var tasks = MuseSessions.ParseTasks(
            J("{\"schedules\":[" +
              "{\"id\":\"t1\",\"title\":\"One\",\"enabled\":true,\"is_heartbeat\":true,\"cadence\":{\"kind\":\"every\"},\"next_run_at_utc\":1764417600}," +
              "{\"id\":\"t2\",\"title\":\"Two\",\"enabled\":false}," +
              "{\"id\":\"t3\",\"title\":\"Three\"}," +
              "{\"title\":\"no id\"}]}"),
            J("{\"runs\":[" +
              "{\"job_id\":\"t1\",\"scheduled_for_utc\":1764331200,\"status\":\"failed\",\"error_text\":\"old\"}," +
              "{\"job_id\":\"t1\",\"scheduled_for_utc\":1764417600,\"status\":\"completed\",\"result_summary\":\"all good\"}," +
              "{\"job_id\":\"t2\",\"scheduled_for_utc\":1764331200,\"status\":\"\",\"error_text\":\"boom\"}," +
              "{\"scheduled_for_utc\":1,\"status\":\"x\"}]}"));

        Assert.Equal(["t1", "t2", "t3"], tasks.Select(t => t.Id));
        var one = tasks[0];
        Assert.Equal((true, true, "every", "completed", "all good"), (one.Enabled, one.IsHeartbeat, one.CadenceKind, one.LastRunStatus, one.LastRunSummary));
        Assert.Equal(new DateTime(2025, 11, 29, 12, 0, 0, DateTimeKind.Utc), one.NextRunUtc);
        Assert.Equal(new DateTime(2025, 11, 29, 12, 0, 0, DateTimeKind.Utc), one.LastRunUtc);
        Assert.Equal((false, "", null, "boom"), (tasks[1].Enabled, tasks[1].CadenceKind, tasks[1].LastRunStatus, tasks[1].LastRunSummary));
        Assert.Equal((null, null, null), (tasks[2].LastRunStatus, tasks[2].LastRunSummary, tasks[2].NextRunUtc));
    }

    [Fact]
    public void A_run_reply_with_no_runs_key_leaves_the_tasks_without_runs()
    {
        var t = Assert.Single(MuseSessions.ParseTasks(J("{\"schedules\":[{\"id\":\"t\"}]}"), J("{}")));
        Assert.Null(t.LastRunStatus);
    }

    [Theory]
    [InlineData("{}", "{\"runs\":[]}")]
    [InlineData("{\"schedules\":1}", "{}")]
    public void No_schedules_means_no_tasks(string schedules, string runs) =>
        Assert.Empty(MuseSessions.ParseTasks(J(schedules), J(runs)));

    [Fact]
    public void A_run_list_that_is_not_a_list_leaves_the_tasks_without_runs()
    {
        var t = Assert.Single(MuseSessions.ParseTasks(J("{\"schedules\":[{\"id\":\"t\"}]}"), J("{\"runs\":5}")));
        Assert.Null(t.LastRunStatus);
    }

    [Fact]
    public void An_epoch_above_1e11_is_read_as_milliseconds_and_anything_else_as_seconds()
    {
        var expected = new DateTime(2025, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, MuseSessions.FromEpoch(1764331200));
        Assert.Equal(expected, MuseSessions.FromEpoch(1764331200000));
        Assert.Null(MuseSessions.FromEpoch(null));
    }

    // ── the loop ─────────────────────────────────────────────────────────────

    private static MuseRuntime Runtime(Func<bool> enabled, Func<CancellationToken, Task<(IMuseGateway?, MuseLinkState)>> connect,
        Func<string?>? stamp = null) => new(enabled, connect, stamp ?? (() => "stamp"), () => Now);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition never held");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Restart_with_museEnabled_off_starts_no_loop_and_calls_nothing()
    {
        var calls = 0;
        MuseSessions.RuntimeFactory = () => Runtime(() => false, _ => { calls++; throw new InvalidOperationException(); });
        MuseSessions.Publish(new MuseSnapshot(MuseLinkState.Connected, "x", [], []));

        await MuseSessions.Restart().WaitAsync(Wait);

        Assert.Equal(0, calls);
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());
        Assert.Null(MuseSessions.CurrentGateway);
    }

    [Fact]
    public async Task The_loop_connects_publishes_holds_the_gateway_and_subscribes_on_it()
    {
        var gw = new FakeGateway();
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gw, MuseLinkState.Connected)));

        var loop = MuseSessions.Restart();
        await Until(() => MuseSessions.Snapshot().Link == MuseLinkState.Connected && gw.Subscriptions == 1);
        Assert.Same(gw, MuseSessions.CurrentGateway);

        // A record that says the main chat started working nudges the loop, whose
        // next step reads the lists again and shows it generating.
        gw.Records.Writer.TryWrite(J("{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"s1\",\"activity_code\":\"working\"}}"));
        await Until(() => MuseSessions.Snapshot().Chats.FirstOrDefault()?.State == "generating");

        MuseSessions.Stop();
        await loop.WaitAsync(Wait);
        Assert.Equal(1, gw.Disposals);
        Assert.Null(MuseSessions.CurrentGateway);
    }

    [Fact]
    public async Task A_record_arriving_when_the_list_has_no_main_chat_is_still_applied()
    {
        var gw = new FakeGateway
        {
            Reply = r => r.Path.StartsWith("/api/session/list")
                ? FakeGateway.Ok("{\"sessions\":[{\"session_id\":\"s9\",\"title\":\"Side\"}]}")
                : FakeGateway.DefaultReply(r),
        };
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gw, MuseLinkState.Connected)));
        var loop = MuseSessions.Restart();
        await Until(() => MuseSessions.Snapshot().Chats.Count == 1 && gw.Subscriptions == 1);

        // A delta with no session of its own falls back to the main chat's id, and there is none.
        gw.Records.Writer.TryWrite(J("{\"event\":\"delta.text_append\",\"payload\":{}}"));
        gw.Records.Writer.TryWrite(J("{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"s9\",\"activity_code\":\"working\"}}"));
        await Until(() => MuseSessions.Snapshot().Chats[0].State == "generating");

        MuseSessions.Stop();
        await loop.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_subscription_that_ends_on_a_live_gateway_is_started_again_at_the_next_step()
    {
        var gw = new FakeGateway();
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gw, MuseLinkState.Connected)));
        var loop = MuseSessions.Restart();
        await Until(() => gw.Subscriptions == 1);

        // end_body or a reset: the stream finishes, the connection does not.
        gw.Records.Writer.TryComplete();
        await Until(() => gw.Paths.Count > 0);
        var asked = gw.Requested().Length;
        MuseSessions.PollNow();
        await Until(() => gw.Requested().Length > asked && gw.Subscriptions == 2);

        MuseSessions.Stop();
        await loop.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_closed_gateway_is_replaced_and_the_subscription_follows_it()
    {
        var first = new FakeGateway();
        var second = new FakeGateway();
        var gateways = new Queue<FakeGateway>([first, second]);
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gateways.Dequeue(), MuseLinkState.Connected)));
        var loop = MuseSessions.Restart();
        await Until(() => first.Subscriptions == 1);

        first.Close();
        MuseSessions.PollNow();
        await Until(() => second.Subscriptions == 1 && ReferenceEquals(MuseSessions.CurrentGateway, second));
        Assert.Equal(1, first.Disposals);

        MuseSessions.Stop();
        await loop.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_restarted_loop_still_finishing_does_not_clear_the_new_loops_gateway()
    {
        var first = new FakeGateway { HoldSubscriptionEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var second = new FakeGateway();
        var gateways = new Queue<FakeGateway>([first, second]);
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gateways.Dequeue(), MuseLinkState.Connected)));

        var one = MuseSessions.Restart();
        await Until(() => ReferenceEquals(MuseSessions.CurrentGateway, first) && first.Subscriptions == 1);

        // The second loop publishes while the first is held in its finally.
        var two = MuseSessions.Restart();
        await Until(() => ReferenceEquals(MuseSessions.CurrentGateway, second));
        Assert.False(one.IsCompleted);

        first.HoldSubscriptionEnd.SetResult();
        await one.WaitAsync(Wait);

        // The old loop's cleanup ran after the new loop's publish and left it alone.
        Assert.Same(second, MuseSessions.CurrentGateway);
        Assert.Equal(1, first.Disposals);

        MuseSessions.Stop();
        await two.WaitAsync(Wait);
        Assert.Null(MuseSessions.CurrentGateway);
    }

    [Fact]
    public async Task Switching_museEnabled_off_while_running_ends_the_loop_and_closes_the_gateway()
    {
        var gw = new FakeGateway();
        var enabled = true;
        MuseSessions.RuntimeFactory = () => Runtime(() => Volatile.Read(ref enabled), _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gw, MuseLinkState.Connected)));
        var loop = MuseSessions.Restart();
        await Until(() => MuseSessions.Snapshot().Link == MuseLinkState.Connected);

        Volatile.Write(ref enabled, false);
        MuseSessions.PollNow();

        await loop.WaitAsync(Wait);
        Assert.Equal(1, gw.Disposals);
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());
        Assert.Null(MuseSessions.CurrentGateway);
    }

    [Fact]
    public async Task Stopping_the_loop_while_a_step_is_still_connecting_ends_it_cleanly()
    {
        var inStep = new TaskCompletionSource();
        MuseSessions.RuntimeFactory = () => Runtime(() => true, async ct =>
        {
            inStep.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);   // a connect that never answers
            return (null, MuseLinkState.Unreachable);
        });

        var loop = MuseSessions.Restart();
        await inStep.Task.WaitAsync(Wait);
        MuseSessions.Stop();

        await loop.WaitAsync(Wait);
        Assert.Null(MuseSessions.CurrentGateway);
    }

    [Fact]
    public async Task Restarting_stops_the_previous_loop_first()
    {
        var first = new FakeGateway();
        var second = new FakeGateway();
        var gateways = new Queue<FakeGateway>([first, second]);
        MuseSessions.RuntimeFactory = () => Runtime(() => true, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gateways.Dequeue(), MuseLinkState.Connected)));

        var one = MuseSessions.Restart();
        await Until(() => first.Subscriptions == 1);
        var two = MuseSessions.Restart();

        await one.WaitAsync(Wait);
        await Until(() => second.Subscriptions == 1);
        Assert.Equal(1, first.Disposals);

        MuseSessions.Stop();
        await two.WaitAsync(Wait);
    }

    // ── the real wiring ──────────────────────────────────────────────────────

    private sealed class NoHttp : IMuseHttp
    {
        public int Calls;
        public Task<MuseHttpResponse> SendAsync(HttpMethod method, string path, string cookieHeader, string? bearer, byte[]? jsonBody, CancellationToken ct,
            IReadOnlyDictionary<string, string>? extraHeaders = null)
        {
            Calls++;
            throw new InvalidOperationException("no request was expected");
        }
    }

    private sealed class FixedStore(MuseSignIn? signIn) : IMuseCookieStore
    {
        public int Loads;
        public MuseSignIn? Load() { Loads++; return signIn; }
        // What a real store answers from its metadata, without decrypting the value.
        public MuseSignInInfo? Peek() => signIn is { } s ? new MuseSignInInfo(s.ExpiresUtc, s.ImportedUtc, s.Source) : null;
        public MuseSaveOutcome Save(MuseSignIn candidate) => MuseSaveOutcome.Saved;
        public void Clear() { }
    }

    [Fact]
    public async Task Build_wires_auth_and_link_so_a_missing_sign_in_ends_as_SignInExpired_with_no_request()
    {
        var http = new NoHttp();
        var runtime = MuseSessions.Build(http, new FixedStore(null),
            (_, _) => throw new InvalidOperationException("no socket expected"), null, () => Now, (_, _) => Task.CompletedTask, () => true);

        var (gateway, state) = await runtime.Connect(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.SignInExpired, state);
        Assert.Equal(0, http.Calls);
        Assert.Null(runtime.SignInStamp());
        Assert.True(runtime.Enabled());
        Assert.Equal(Now, runtime.Now());
    }

    [Fact]
    public void The_sign_in_stamp_changes_with_the_sign_in_and_does_not_contain_its_value()
    {
        var value = "hatch-sess-VALUE-0123456789";
        var a = MuseSessions.SignInStamp(new FixedStore(new MuseSignIn(value, null, "paste", Now)));
        var same = MuseSessions.SignInStamp(new FixedStore(new MuseSignIn(value, null, "paste", Now)));
        var later = MuseSessions.SignInStamp(new FixedStore(new MuseSignIn(value, null, "paste", Now.AddSeconds(1))));

        Assert.Equal(a, same);
        Assert.NotEqual(a, later);
        Assert.DoesNotContain(value, a!);

        // A change of expiry or source is a change too, and a store with nothing stored has no stamp.
        Assert.NotEqual(a, MuseSessions.SignInStamp(new FixedStore(new MuseSignIn(value, Now.AddDays(1), "paste", Now))));
        Assert.NotEqual(a, MuseSessions.SignInStamp(new FixedStore(new MuseSignIn(value, null, "file", Now))));
        Assert.Null(MuseSessions.SignInStamp(new FixedStore(null)));
    }

    private sealed class LoadOnlyStore(MuseSignIn? signIn) : IMuseCookieStore
    {
        public MuseSignIn? Load() => signIn;
        public MuseSaveOutcome Save(MuseSignIn candidate) => MuseSaveOutcome.Saved;
        public void Clear() { }
    }

    [Fact]
    public void A_store_that_only_implements_Load_gets_HasSignIn_and_Peek_from_it()
    {
        IMuseCookieStore some = new LoadOnlyStore(new MuseSignIn("v", Now.AddDays(1), "paste", Now));
        Assert.True(some.HasSignIn());
        Assert.Equal(new MuseSignInInfo(Now.AddDays(1), Now, "paste"), some.Peek());

        IMuseCookieStore none = new LoadOnlyStore(null);
        Assert.False(none.HasSignIn());
        Assert.Null(none.Peek());
    }

    [Fact]
    public async Task A_wait_of_zero_returns_at_once_without_waiting_on_the_nudge()
    {
        Assert.False(await MuseSessions.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public void Rows_that_are_not_objects_are_skipped_or_read_as_empty()
    {
        var chats = MuseSessions.ParseChats(J("{\"sessions\":[5,\"x\",null,{\"session_id\":\"a\",\"is_primary\":\"yes\",\"unread_count\":\"3\"}]}"), new MuseLiveState(), Now);
        var chat = Assert.Single(chats);
        Assert.Equal((false, 0), (chat.IsPrimary, chat.Unread));   // wrong types read as absent

        var tasks = MuseSessions.ParseTasks(J("{\"schedules\":[7,{\"id\":\"t\",\"cadence\":3}]}"), J("{\"runs\":[9,{\"job_id\":\"t\",\"scheduled_for_utc\":\"soon\"}]}"));
        Assert.Equal("t", Assert.Single(tasks).Id);
    }

    [Fact]
    public void The_signature_covers_tasks_with_and_without_times()
    {
        var bare = new MuseTask("t", "T", true, false, "daily", null, null, null, null);
        var full = bare with { NextRunUtc = Now, LastRunUtc = Now };
        Assert.NotEqual(
            MuseSessions.Signature(new MuseSnapshot(MuseLinkState.Connected, "", [], [bare])),
            MuseSessions.Signature(new MuseSnapshot(MuseLinkState.Connected, "", [], [full])));
    }

    [Fact]
    public void The_sign_in_stamp_never_loads_the_sign_in()
    {
        var store = new FixedStore(new MuseSignIn("hatch-sess-VALUE-0123456789", null, "paste", Now));

        for (var i = 0; i < 5; i++) MuseSessions.SignInStamp(store);

        Assert.Equal(0, store.Loads);
    }
}
