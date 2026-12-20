using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// Every row of the decision table in docs/muse-plan.md, with a scripted
// connector, a scripted IMuseAuth and a delay that only moves the clock.
public class MuseLinkTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private const string Vm = "vm-secret-0123";
    private const string Token = "token-secret-4567";

    // The VM's end of the Noise handshake, as a socket. Message 1 in, message 2
    // out, message 3 in; Tamper corrupts message 2, CloseAfterFirst ends the
    // connection instead of answering.
    private sealed class ResponderSocket : IMuseSocket
    {
        private readonly Channel<byte[]> _in = Channel.CreateUnbounded<byte[]>();
        private readonly MuseNoiseHandshake _noise = new(false, RandomNumberGenerator.GetBytes(32));
        private int _sent;
        public bool Tamper, CloseAfterFirst, Silent;
        public int Disposals;

        public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
        {
            if (Silent) return Task.CompletedTask;
            if (_sent++ == 0)
            {
                _noise.ReadMessage(message.ToArray());
                if (CloseAfterFirst) { _in.Writer.TryComplete(); return Task.CompletedTask; }
                var second = _noise.WriteMessage(new byte[36]);
                if (Tamper) second[^1] ^= 1;
                _in.Writer.TryWrite(second);
            }
            else if (!Tamper)
            {
                _noise.ReadMessage(message.ToArray());
            }
            return Task.CompletedTask;
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            try { return await _in.Reader.ReadAsync(ct); }
            catch (ChannelClosedException e) { throw new MuseSocketClosedException("closed", e); }
        }

        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private sealed class ScriptedAuth : IMuseAuth
    {
        public readonly Queue<(MuseTicket? Ticket, MuseAuthFailure Failure)> Tickets = new();
        public readonly List<string> Calls = [];

        public Task<(MuseTicket? Ticket, MuseAuthFailure Failure)> TicketAsync(bool fresh, CancellationToken ct)
        {
            Calls.Add(fresh ? "ticket:fresh" : "ticket");
            return Task.FromResult(Tickets.Dequeue());
        }

        public Task<bool> WakeAsync(string vmId, CancellationToken ct)
        {
            Calls.Add("wake:" + vmId);
            return Task.FromResult(true);
        }
    }

    private sealed class Rig
    {
        public readonly ScriptedAuth Auth = new();
        public readonly Queue<Func<Uri, Task<IMuseSocket>>> Script = new();
        public readonly List<Uri> Uris = [];
        public readonly List<TimeSpan> Delays = [];
        public readonly List<string> Log = [];
        public DateTime Now = T0;
        public MuseLink Link;

        public Rig(Uri? gatewayBase = null, bool defaultLog = false)
        {
            Link = new MuseLink(Auth, Connect, () => Now,
                (d, _) => { Delays.Add(d); Now += d; return Task.CompletedTask; },
                gatewayBase, defaultLog ? null : Log.Add);
        }

        private Task<IMuseSocket> Connect(Uri uri, CancellationToken ct)
        {
            Uris.Add(uri);
            return Script.Dequeue()(uri);
        }

        public Rig Ticket(DateTime issued) { Auth.Tickets.Enqueue((new MuseTicket(Vm, Token, issued), MuseAuthFailure.None)); return this; }
        public Rig Cached() => Ticket(T0 - TimeSpan.FromMinutes(1));
        public Rig FreshTicket() => Ticket(T0);
        public Rig AuthFails(MuseAuthFailure f) { Auth.Tickets.Enqueue((null, f)); return this; }
        public Rig Refuse(int? status = 502) { Script.Enqueue(_ => throw new MuseUpgradeRefusedException(status)); return this; }
        public Rig Fail(Exception e) { Script.Enqueue(_ => throw e); return this; }
        public Rig Accept(ResponderSocket? s = null) { Script.Enqueue(_ => Task.FromResult<IMuseSocket>(s ?? new ResponderSocket())); return this; }
        public Rig Many(Func<Rig, Rig> add, int n) { for (var i = 0; i < n; i++) add(this); return this; }

        public IEnumerable<string> Everything => Log.Concat(Auth.Calls);
    }

    private static string[] Seconds(Rig r) => r.Delays.Select(d => $"{d.TotalSeconds:0}").ToArray();

    // ── row 1: TicketAsync fails ─────────────────────────────────────────────

    [Theory]
    [InlineData("SignInMissing", "SignInExpired")]
    [InlineData("SignInExpired", "SignInExpired")]
    [InlineData("VmUnassigned", "Waking")]
    [InlineData("Unreachable", "Unreachable")]
    public async Task A_failed_ticket_maps_to_a_link_state_and_never_touches_the_socket(string failureName, string expectedName)
    {
        var (failure, expected) = (Enum.Parse<MuseAuthFailure>(failureName), Enum.Parse<MuseLinkState>(expectedName));
        var r = new Rig().AuthFails(failure);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(expected, state);
        Assert.Empty(r.Uris);
        Assert.Equal(["ticket"], r.Auth.Calls);
    }

    // ── row 2: the happy path ────────────────────────────────────────────────

    [Fact]
    public async Task A_good_ticket_and_handshake_is_Connected_over_the_default_gateway()
    {
        var r = new Rig(defaultLog: true).FreshTicket().Accept();

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;

        Assert.Equal(MuseLinkState.Connected, state);
        Assert.NotNull(gateway);
        var uri = Assert.Single(r.Uris);
        Assert.Equal("wss", uri.Scheme);
        Assert.Equal("hatch.metaaivm.com", uri.Host);
        Assert.Equal("/v1/noise", uri.AbsolutePath);
        Assert.Equal($"?vm_id={Vm}&auth_token={Token}", uri.Query);
        Assert.Equal(["ticket"], r.Auth.Calls);
    }

    [Fact]
    public async Task The_gateway_base_is_overridable_and_the_ticket_is_escaped()
    {
        var r = new Rig(new Uri("ws://127.0.0.1:9000/")).Ticket(T0).Accept();
        r.Auth.Tickets.Clear();
        r.Auth.Tickets.Enqueue((new MuseTicket("a b", "t&k=1", T0), MuseAuthFailure.None));

        var (gateway, _) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;

        var uri = Assert.Single(r.Uris);
        Assert.Equal("127.0.0.1", uri.Host);
        Assert.Equal(9000, uri.Port);
        Assert.Equal("?vm_id=a%20b&auth_token=t%26k%3D1", uri.Query);
    }

    // ── row 3: refused, ticket was cached ────────────────────────────────────

    [Fact]
    public async Task A_refused_upgrade_on_a_cached_ticket_asks_for_a_fresh_one_and_retries_once()
    {
        var r = new Rig().Cached().Refuse().FreshTicket().Accept();

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;

        Assert.Equal(MuseLinkState.Connected, state);
        Assert.Equal(["ticket", "ticket:fresh"], r.Auth.Calls);
        Assert.Equal(2, r.Uris.Count);
        Assert.Empty(r.Delays);
    }

    [Theory]
    [InlineData("SignInExpired", "SignInExpired")]
    [InlineData("Unreachable", "Unreachable")]
    public async Task A_refused_cached_ticket_whose_replacement_fails_ends_as_that_failure(string failureName, string expectedName)
    {
        var (failure, expected) = (Enum.Parse<MuseAuthFailure>(failureName), Enum.Parse<MuseLinkState>(expectedName));
        var r = new Rig().Cached().Refuse().AuthFails(failure);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(expected, state);
        Assert.Equal(["ticket", "ticket:fresh"], r.Auth.Calls);
        Assert.Single(r.Uris);
    }

    [Fact]
    public async Task A_refused_cached_ticket_whose_replacement_also_fails_to_connect_is_Unreachable()
    {
        var r = new Rig().Cached().Refuse().FreshTicket().Fail(new SocketException());

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Unreachable, state);
        Assert.DoesNotContain(r.Auth.Calls, c => c.StartsWith("wake"));
    }

    [Fact]
    public async Task A_refusal_of_the_replacement_ticket_goes_down_the_wake_path()
    {
        var r = new Rig().Cached().Refuse().FreshTicket().Refuse().Refuse().Accept();

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;

        Assert.Equal(MuseLinkState.Connected, state);
        Assert.Equal(["ticket", "ticket:fresh", $"wake:{Vm}"], r.Auth.Calls);
        Assert.Equal(["5", "10"], Seconds(r));
    }

    // ── row 4: refused, ticket is fresh ──────────────────────────────────────

    [Fact]
    public async Task A_refusal_on_a_fresh_ticket_wakes_once_then_retries_after_5_10_20_40_seconds()
    {
        var r = new Rig().FreshTicket().Refuse().Many(x => x.Refuse(), 4);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Waking, state);
        Assert.Equal(["5", "10", "20", "40"], Seconds(r));
        Assert.Equal(1, r.Auth.Calls.Count(c => c.StartsWith("wake")));
        Assert.Equal(["ticket", $"wake:{Vm}"], r.Auth.Calls);
        Assert.Equal(5, r.Uris.Count);
        Assert.Equal(TimeSpan.FromSeconds(75), r.Now - T0);
    }

    [Fact]
    public async Task A_wake_that_works_connects_on_the_retry_that_follows_it()
    {
        var r = new Rig().FreshTicket().Refuse().Refuse().Accept();

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;

        Assert.Equal(MuseLinkState.Connected, state);
        Assert.Equal(["5", "10"], Seconds(r));
        Assert.Equal(1, r.Auth.Calls.Count(c => c.StartsWith("wake")));
    }

    [Fact]
    public async Task A_network_failure_during_the_wake_retries_stops_there_as_Unreachable()
    {
        var r = new Rig().FreshTicket().Refuse().Fail(new HttpRequestException("no route"));

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Unreachable, state);
        Assert.Equal(["5"], Seconds(r));
    }

    // ── a refusal with a status and one without take the same path ───────────

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(502)]
    [InlineData(null)]
    public async Task The_status_of_a_refusal_changes_nothing(int? status)
    {
        var r = new Rig().Cached().Refuse(status).FreshTicket().Refuse(status).Many(x => x.Refuse(status), 4);

        var (_, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Equal(MuseLinkState.Waking, state);
        Assert.Equal(["ticket", "ticket:fresh", $"wake:{Vm}"], r.Auth.Calls);
        Assert.Equal(["5", "10", "20", "40"], Seconds(r));
        Assert.Equal(6, r.Uris.Count);
    }

    // ── row 5: nothing reached the server ────────────────────────────────────

    [Theory]
    [InlineData(typeof(SocketException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TimeoutException))]
    public async Task A_failure_that_never_reached_the_server_is_Unreachable_with_no_wake_and_no_new_ticket(Type exception)
    {
        var r = new Rig().Cached().Fail((Exception)Activator.CreateInstance(exception)!);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Unreachable, state);
        Assert.Equal(["ticket"], r.Auth.Calls);
        Assert.Empty(r.Delays);
    }

    // ── row 6: the handshake does not authenticate ───────────────────────────

    [Fact]
    public async Task A_second_handshake_message_that_does_not_authenticate_is_a_protocol_error_and_Unreachable()
    {
        var socket = new ResponderSocket { Tamper = true };
        var r = new Rig().FreshTicket().Accept(socket);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Unreachable, state);
        Assert.Equal(1, socket.Disposals);
        Assert.Contains(r.Log, l => l.Contains("protocol error"));
        Assert.DoesNotContain(r.Auth.Calls, c => c.StartsWith("wake"));
    }

    [Fact]
    public async Task A_connection_closed_during_the_handshake_is_Unreachable()
    {
        var socket = new ResponderSocket { CloseAfterFirst = true };
        var r = new Rig().FreshTicket().Accept(socket);

        var (gateway, state) = await r.Link.ConnectAsync(CancellationToken.None);

        Assert.Null(gateway);
        Assert.Equal(MuseLinkState.Unreachable, state);
        Assert.Equal(1, socket.Disposals);
        Assert.Contains(r.Log, l => l.Contains("handshake failed"));
    }

    // ── ten minutes of waking ────────────────────────────────────────────────

    [Fact]
    public async Task Waking_for_ten_minutes_of_rounds_becomes_Unreachable_and_stays_so_until_a_connect_succeeds()
    {
        var r = new Rig();
        var states = new List<MuseLinkState>();
        for (var round = 0; round < 9; round++)
        {
            r.Ticket(r.Now).Refuse().Many(x => x.Refuse(), 4);
            states.Add((await r.Link.ConnectAsync(CancellationToken.None)).State);
        }

        // Each round is 75 s of retries; the clock reaches ten minutes in the 8th.
        Assert.Equal(Enumerable.Repeat(MuseLinkState.Waking, 7).Concat([MuseLinkState.Unreachable, MuseLinkState.Unreachable]), states);

        // A success clears the count: the next failure is Waking again.
        r.Ticket(r.Now).Accept();
        var (gateway, connected) = await r.Link.ConnectAsync(CancellationToken.None);
        await using var _g = gateway;
        Assert.Equal(MuseLinkState.Connected, connected);

        r.Ticket(r.Now).Refuse().Many(x => x.Refuse(), 4);
        Assert.Equal(MuseLinkState.Waking, (await r.Link.ConnectAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task A_failure_that_is_not_about_sleeping_starts_the_ten_minutes_over()
    {
        var r = new Rig();
        for (var round = 0; round < 7; round++)
        {
            r.Ticket(r.Now).Refuse().Many(x => x.Refuse(), 4);
            await r.Link.ConnectAsync(CancellationToken.None);
        }

        r.Ticket(r.Now).Fail(new SocketException());
        Assert.Equal(MuseLinkState.Unreachable, (await r.Link.ConnectAsync(CancellationToken.None)).State);

        // 7 rounds of waking would have tipped over on the next; the reset means it does not.
        r.Ticket(r.Now).Refuse().Many(x => x.Refuse(), 4);
        Assert.Equal(MuseLinkState.Waking, (await r.Link.ConnectAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task A_VM_with_none_assigned_counts_toward_the_ten_minutes_too()
    {
        var r = new Rig();
        var states = new List<MuseLinkState>();
        for (var round = 0; round < 3; round++)
        {
            r.AuthFails(MuseAuthFailure.VmUnassigned);
            states.Add((await r.Link.ConnectAsync(CancellationToken.None)).State);
            r.Now += TimeSpan.FromMinutes(6);
        }

        // Rounds start at 0, 6 and 12 minutes; the third is ten minutes past the first.
        Assert.Equal([MuseLinkState.Waking, MuseLinkState.Waking, MuseLinkState.Unreachable], states);
    }

    // ── nothing may carry the token ──────────────────────────────────────────

    [Fact]
    public async Task No_log_line_on_any_failure_path_contains_the_token_or_the_vm_id()
    {
        // Exceptions that carry the whole upgrade URI in their message, as a
        // real WebSocketException might.
        string Leaky(Uri u) => $"failed for {u}";
        var r = new Rig();

        foreach (var make in new Func<Uri, Exception>[]
        {
            u => new SocketException(),
            u => new HttpRequestException(Leaky(u)),
            u => new MuseUpgradeRefusedException(null, new InvalidOperationException(Leaky(u))),
            u => new MuseUpgradeRefusedException(403),
        })
        {
            r.Ticket(r.Now);
            r.Script.Enqueue(u => throw make(u));
            if (make(new Uri("wss://x/")) is MuseUpgradeRefusedException) r.Many(x => x.Refuse(), 4);
            await r.Link.ConnectAsync(CancellationToken.None);
        }

        r.Ticket(r.Now).Accept(new ResponderSocket { Tamper = true });
        await r.Link.ConnectAsync(CancellationToken.None);
        r.Ticket(r.Now).Accept(new ResponderSocket { CloseAfterFirst = true });
        await r.Link.ConnectAsync(CancellationToken.None);

        Assert.NotEmpty(r.Log);
        Assert.All(r.Everything.Where(l => !l.StartsWith("wake:")), line =>
        {
            Assert.DoesNotContain(Token, line);
            Assert.DoesNotContain(Vm, line);
            Assert.DoesNotContain("auth_token", line);
        });
    }

    // ── cancellation ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Cancelling_during_the_connect_propagates_instead_of_being_a_failure_state()
    {
        using var cts = new CancellationTokenSource();
        var r = new Rig().FreshTicket();
        r.Script.Enqueue(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Link.ConnectAsync(cts.Token));
    }

    [Fact]
    public async Task Cancelling_during_the_handshake_disposes_the_socket_and_propagates()
    {
        using var cts = new CancellationTokenSource();
        var socket = new ResponderSocket { Silent = true };
        var r = new Rig().FreshTicket().Accept(socket);

        var connecting = r.Link.ConnectAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, socket.Disposals);
    }
}
