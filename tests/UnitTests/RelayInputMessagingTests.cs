using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-546: a phone's input into a session with no pane (a plain SSH login shell)
/// falls back to Claude Code's messaging socket, as the panel and the peer
/// mirror already do. Each positive has its negative control beside it.
/// </summary>
public class RelayInputMessagingTests
{
    private sealed class Rig
    {
        public TerminalTyping.Route Route = TerminalTyping.Route.None;
        public bool Can = true;
        public Func<Task<DeliveryReceipt>> Reply = () => Task.FromResult(new DeliveryReceipt(DeliveryResult.Accepted, null));
        public readonly List<string> Delivered = [];
        public readonly List<string> Typed = [];
        public readonly List<string> Log = [];
        public int Reads;

        public RelayInput Input() => new(new RelayInput.Seams(
            _ => Route,
            _ => { Reads++; return Task.FromResult<string?>(null); },
            (_, t) => { Typed.Add(t); return Task.FromResult(true); },
            _ => Task.CompletedTask,
            null,
            _ => Can,
            (_, t) => { Delivered.Add(t); return Reply(); },
            Log.Add));
    }

    private static SessionStatus Status(string state = "idle", SessionSource source = SessionSource.ClaudeCode, bool desktop = false) =>
        new() { State = state, Source = source, SessionId = "sess-1", Cwd = "/w", Entrypoint = desktop ? SessionStatus.DesktopEntrypoint : "" };

    [Theory]
    [InlineData("None")]
    [InlineData("TerminalApp")]
    public async Task No_silent_route_with_a_socket_delivers_once_and_reads_no_screen(string route)
    {
        var rig = new Rig { Route = Enum.Parse<TerminalTyping.Route>(route) };
        var o = await rig.Input().TypeAsync(Status(), "hello");
        Assert.True(o.Typed);
        Assert.Equal(["hello"], rig.Delivered);
        Assert.Empty(rig.Typed);
        Assert.Equal(0, rig.Reads);
        Assert.Equal(["input n=sess-1 -> ok via=message"], rig.Log);
    }

    [Fact]
    public async Task No_socket_stays_untypeable_and_delivers_nothing()
    {
        var rig = new Rig { Can = false };
        Assert.Equal(RelayReplies.Untypeable, (await rig.Input().TypeAsync(Status(), "hi")).Code);
        Assert.Empty(rig.Delivered);
    }

    [Fact]
    public async Task A_desktop_hosted_session_stays_untypeable_even_with_a_socket()
    {
        var rig = new Rig();
        Assert.Equal(RelayReplies.Untypeable, (await rig.Input().TypeAsync(Status(desktop: true), "hi")).Code);
        Assert.Empty(rig.Delivered);
    }

    [Fact]
    public async Task Seams_without_the_socket_route_behave_as_before()
    {
        var input = new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None,
            _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(true), _ => Task.CompletedTask));
        Assert.Equal(RelayReplies.Untypeable, (await input.TypeAsync(Status(), "hi")).Code);
    }

    [Theory]
    [InlineData("NoRegistryEntry")]
    [InlineData("SocketRefused")]
    [InlineData("UnsupportedProtocol")]
    [InlineData("WriteFailed")]
    public async Task A_refused_delivery_is_typing_failed_with_the_desk_sentence(string name)
    {
        var result = Enum.Parse<DeliveryResult>(name);
        var rig = new Rig { Reply = () => Task.FromResult(new DeliveryReceipt(result, null)) };
        var o = await rig.Input().TypeAsync(Status(), "hi");
        Assert.Equal(RelayReplies.TypingFailed, o.Code);
        Assert.Equal(RelayInput.MessageRefusedWhy, o.Why);
        Assert.Equal([$"input n=sess-1 -> err code={RelayReplies.TypingFailed} result={result} via=message"], rig.Log);
    }

    [Fact]
    public async Task A_throwing_delivery_is_typing_failed_not_an_exception()
    {
        var rig = new Rig { Reply = () => throw new IOException("boom") };
        var o = await rig.Input().TypeAsync(Status(), "hi");
        Assert.Equal(RelayReplies.TypingFailed, o.Code);
    }

    [Theory]
    [InlineData("Codex")]
    [InlineData("Grok")]
    public async Task A_generating_codex_or_grok_record_is_not_at_prompt_even_with_no_pane(string name)
    {
        var source = Enum.Parse<SessionSource>(name);
        var rig = new Rig();
        var o = await rig.Input().TypeAsync(Status(RelayRoster.Generating, source), "hi");
        Assert.Equal((RelayReplies.NotAtPrompt, RelayInput.WorkingWhy), (o.Code, o.Why));
        Assert.Empty(rig.Delivered);
    }

    [Fact]
    public async Task Claude_mid_turn_is_delivered_as_the_mirror_does()
    {
        var rig = new Rig();
        Assert.True((await rig.Input().TypeAsync(Status(RelayRoster.Generating), "hi")).Typed);
    }

    [Fact]
    public async Task A_tmux_route_never_touches_the_socket()
    {
        var rig = new Rig { Route = TerminalTyping.Route.Tmux };
        await rig.Input().TypeAsync(Status(), "hi");
        Assert.Empty(rig.Delivered);
    }

    [Fact]
    public async Task A_launch_first_message_gets_the_same_fallback_and_an_empty_one_types_nothing()
    {
        var rig = new Rig();
        Assert.True((await rig.Input().TypeAsync(Status(), "first", allowEmpty: true)).Typed);
        Assert.True((await rig.Input().TypeAsync(Status(), "", allowEmpty: true)).Typed);
        Assert.Equal(["first"], rig.Delivered);
    }

    [Fact]
    public async Task Title_names_the_session_in_the_log_when_it_has_no_id()
    {
        var rig = new Rig();
        await rig.Input().TypeAsync(new SessionStatus { State = "idle", Cwd = "/w", Title = "Bugs Bunny" }, "hi");
        Assert.Equal(["input n=Bugs Bunny -> ok via=message"], rig.Log);
    }

    // The one-at-a-time lock is held across Deliver: with it removed the second
    // Deliver would start while the first is still waiting on its gate.
    [Fact]
    public async Task A_second_send_waits_for_the_first_deliver_to_finish()
    {
        var gate = new TaskCompletionSource<DeliveryReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var input = new RelayInput(new RelayInput.Seams(
            _ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(true),
            _ => Task.CompletedTask, null, _ => true,
            (_, t) => { lock (started) started.Add(t); return t == "one" ? gate.Task : Task.FromResult(new DeliveryReceipt(DeliveryResult.Accepted, null)); }));

        var first = input.TypeAsync(new SessionStatus { State = "idle" }, "one");
        var second = input.TypeAsync(new SessionStatus { State = "idle" }, "two");
        await Task.Delay(100);
        lock (started) Assert.Equal(["one"], started);   // "two" has not started
        Assert.False(second.IsCompleted);

        gate.SetResult(new DeliveryReceipt(DeliveryResult.Accepted, null));
        Assert.True((await first).Typed);
        Assert.True((await second).Typed);
        lock (started) Assert.Equal(["one", "two"], started);
    }

    [Fact]
    public async Task A_throwing_deliver_still_releases_the_lock_for_the_next_send()
    {
        var calls = 0;
        var input = new RelayInput(new RelayInput.Seams(
            _ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(true),
            _ => Task.CompletedTask, null, _ => true,
            (_, _) => ++calls == 1 ? throw new IOException("boom") : Task.FromResult(new DeliveryReceipt(DeliveryResult.Accepted, null))));
        Assert.Equal(RelayReplies.TypingFailed, (await input.TypeAsync(new SessionStatus { State = "idle" }, "a")).Code);
        var next = input.TypeAsync(new SessionStatus { State = "idle" }, "b");
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(2000)));
        Assert.True((await next).Typed);
    }

    // A real status has neither SessionId nor (on a fresh session) Title; the log
    // must still name the session, from the id the caller looked it up by.
    [Fact]
    public async Task The_log_names_the_callers_session_id_when_the_status_carries_none()
    {
        var rig = new Rig();
        var bare = new SessionStatus { State = "idle", Cwd = "/w" };
        await rig.Input().TypeAsync(bare, "hi", sessionId: "866649fe-real");
        Assert.Equal(["input n=866649fe-real -> ok via=message"], rig.Log);

        rig.Log.Clear();
        rig.Reply = () => Task.FromResult(new DeliveryReceipt(DeliveryResult.SocketRefused, null));
        await rig.Input().TypeAsync(bare, "hi", sessionId: "866649fe-real");
        Assert.Equal([$"input n=866649fe-real -> err code={RelayReplies.TypingFailed} result=SocketRefused via=message"], rig.Log);
    }
}
