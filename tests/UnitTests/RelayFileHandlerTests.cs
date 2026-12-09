using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-363 (frames-v24): RelayRemote answering a file_request. Steps 1 to 4 are the handler's (rate, shape, a local
/// session, one batch per phone), the rest RelayFileServe's; one answer per request, the windows or exactly one
/// reply. Every refusal has its control beside it.
/// </summary>
public class RelayFileHandlerTests
{
    private const string App = "/Users/dev/Source/app";
    private const string Pdf = App + "/report.pdf";

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, JsonElement Body)> Replies = [];
        public readonly List<(string Phone, string Ref, JsonElement Body)> Files = [];
        public Func<int, bool>? OnFile;
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, JsonDocument.Parse(plaintext).RootElement)); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool FileWindow(string phoneId, string reference, string plaintext)
        {
            int n;
            lock (this) { Files.Add((phoneId, reference, JsonDocument.Parse(plaintext).RootElement)); n = Files.Count; }
            return OnFile?.Invoke(n) ?? true;
        }
    }

    private sealed class Harness
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1794111792);
        public readonly Sent Sent = new();
        public readonly List<string> Log = [];
        public readonly RelayV24Tests.Reader Reader;
        public RelayRemote Remote;

        public Harness(bool browse = true, TimeSpan? timeout = null, byte[]? pdf = null)
        {
            var (env, reader) = RelayV24Tests.Env(pdf: pdf);
            Reader = reader;
            var seams = new RelayRemote.Seams(
                () => Now, _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null),
                    (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                Log.Add)
            {
                Browse = browse
                    ? new RelayRemote.BrowseSeams(env.Fs, () => env.Settings, timeout ?? TimeSpan.FromSeconds(5)) { Files = reader }
                    : null,
            };
            Remote = new RelayRemote(seams, Sent, new NonceWindow());
            Remote.OnStatuses([("s1", new SessionStatus { Source = SessionSource.ClaudeCode, Cwd = App, SessionPid = 7 }),
                ("paperclip:a", new SessionStatus { Source = SessionSource.Paperclip, Title = "Atlas" })]);
        }

        public Task Ask(string reference, string path = Pdf, string session = "s1", long from = 0, string? stamp = null, string phone = "ph") =>
            Remote.HandleAsync(phone, [], new FileRequest(reference, session, path, from, stamp, true));

        public string Code(int i) => Sent.Replies[i].Body.GetProperty("code").GetString()!;
    }

    [Fact]
    public void The_local_session_fixture_is_a_local_cli_session()
    {
        // Guards the harness: if this were not local, every refusal below would be unknown_session for the wrong reason.
        Assert.NotNull(new Harness().Remote.Local("s1"));
    }

    [Fact]
    public async Task A_pdf_goes_out_as_file_windows_under_the_requests_ref_and_the_log_names_no_path()
    {
        var h = new Harness();
        await h.Ask("R1");

        Assert.Empty(h.Sent.Replies);
        var (phone, reference, body) = Assert.Single(h.Sent.Files);
        Assert.Equal(("ph", "R1", "file", "R1", 14L, 0L),
            (phone, reference, body.GetProperty("t").GetString(), body.GetProperty("ref").GetString(),
             body.GetProperty("bytes_total").GetInt64(), body.GetProperty("from_byte").GetInt64()));
        Assert.Equal("%PDF-1.7 hello"u8.ToArray(), PhoneFileTransfer.Decode(body.GetProperty("data").GetString()!));
        Assert.Equal("file R1 bytes 0..14/14 in 1", Assert.Single(h.Log));
        Assert.DoesNotContain(h.Log, l => l.Contains("report") || l.Contains("Source"));
    }

    [Fact]
    public async Task A_large_file_is_eight_windows_a_request_and_the_next_batch_continues_it()
    {
        var h = new Harness(pdf: new byte[700_000]);
        await h.Ask("R1");
        Assert.Equal(FileFrames.MaxWindowsPerRequest, h.Sent.Files.Count);
        var last = h.Sent.Files[^1].Body;
        var next = last.GetProperty("from_byte").GetInt64() + PhoneFileTransfer.Decode(last.GetProperty("data").GetString()!)!.Length;
        var stamp = last.GetProperty("stamp").GetString()!;

        await h.Ask("R2", from: next, stamp: stamp);
        Assert.Empty(h.Sent.Replies);
        Assert.Equal(next, h.Sent.Files[8].Body.GetProperty("from_byte").GetInt64());
    }

    [Fact]
    public async Task The_ninth_request_in_a_burst_is_rate_limited_and_a_shape_fault_still_costs_one()
    {
        var h = new Harness();
        for (var i = 0; i < 8; i++)
            await h.Remote.HandleAsync("ph", [], new FileRequest("B" + i, "s1", null, 0, null, false));
        Assert.All(h.Sent.Replies, r => Assert.Equal(RelayReplies.BadFrame, r.Body.GetProperty("code").GetString()));
        await h.Ask("R9");
        Assert.Equal(RelayReplies.RateLimited, h.Code(8));
        Assert.Empty(h.Sent.Files);

        await h.Ask("R10", phone: "other");                         // its own bucket
        Assert.Single(h.Sent.Files);
        h.Now += TimeSpan.FromMilliseconds(BrowseLimits.RateIntervalMs);
        await h.Ask("R11");                                          // the bucket refills
        Assert.Equal(2, h.Sent.Files.Count);
    }

    [Fact]
    public async Task A_shape_fault_is_bad_frame_carrying_the_session_it_named()
    {
        var h = new Harness();
        await h.Remote.HandleAsync("ph", [], new FileRequest("R1", "s1", null, 0, null, false));
        await h.Remote.HandleAsync("ph", [], new FileRequest("R2", null, null, 0, null, false));
        Assert.Equal((RelayReplies.BadFrame, "s1"), (h.Code(0), h.Sent.Replies[0].Body.GetProperty("session_id").GetString()));
        Assert.False(h.Sent.Replies[1].Body.TryGetProperty("session_id", out _));
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("paperclip:a")]
    public async Task A_session_that_is_not_a_local_cli_session_of_this_desk_is_unknown(string session)
    {
        var h = new Harness();
        await h.Ask("R1", session: session);
        Assert.Equal(RelayReplies.UnknownSession, h.Code(0));
        Assert.Empty(h.Sent.Files);
    }

    [Fact]
    public async Task A_desk_with_nothing_to_share_answers_forbidden_path()
    {
        var h = new Harness(browse: false);
        await h.Ask("R1");
        Assert.Equal(RelayReplies.ForbiddenPath, h.Code(0));
    }

    [Fact]
    public async Task A_refusal_carries_the_session_and_not_openable_its_why()
    {
        var h = new Harness();
        await h.Ask("R1", App + "/run.sh");
        var body = Assert.Single(h.Sent.Replies).Body;
        Assert.Equal((FileFrames.NotOpenable, "s1", FileFrames.KindWhy),
            (body.GetProperty("code").GetString(), body.GetProperty("session_id").GetString(), body.GetProperty("why").GetString()));
        Assert.Equal("file R1 -> err code=not_openable", Assert.Single(h.Log));
    }

    // CB-544: exactly one log line per outcome, in the peer path's shape, and never the path.
    private const string Token = "zq7distinct";


    [Theory]
    [InlineData("bad_frame")]
    [InlineData("unknown_session")]
    [InlineData("forbidden_path")]
    [InlineData("no_browse")]
    [InlineData("not_found")]
    [InlineData("not_openable")]
    [InlineData("same")]
    public async Task Every_refusal_and_same_logs_one_line_with_the_ref_and_the_code_and_never_the_path(string arm)
    {
        var h = new Harness(browse: arm != "no_browse");
        var path = arm switch
        {
            "forbidden_path" => "/etc/" + Token,
            "not_found" => App + "/" + Token + ".pdf",
            "not_openable" => App + "/run.sh",   // the one non-document kind the browse fixture lists; an unlisted .sh is not_found
            _ => Pdf,
        };
        if (arm == "bad_frame") await h.Remote.HandleAsync("ph", [], new FileRequest("R1", "s1", path, 0, null, false));
        else await h.Ask("R1", path, session: arm == "unknown_session" ? "gone" : "s1", stamp: arm == "same" ? $"{h.Reader.MtimeMs}-14" : null);

        var expected = arm switch
        {
            "bad_frame" => "file R1 -> err code=bad_frame",
            "unknown_session" => "file R1 -> err code=unknown_session",
            "no_browse" or "forbidden_path" => "file R1 -> err code=forbidden_path",
            "same" => "file R1 -> same",
            _ => $"file R1 -> err code={arm}",
        };
        Assert.Equal(expected, Assert.Single(h.Log));
        Assert.DoesNotContain(h.Log, l => l.Contains(Token) || l.Contains("run.sh") || l.Contains("Source") || l.Contains("/etc"));
    }

    [Fact]
    public async Task A_file_over_the_cap_logs_one_too_large_line_and_never_the_path()
    {
        var h = new Harness();
        h.Reader.StatSize = FileFrames.MaxBytes + 1;
        await h.Ask("R1");
        Assert.Equal(FileFrames.TooLarge, h.Code(0));
        Assert.Equal("file R1 -> err code=too_large", Assert.Single(h.Log));
        Assert.DoesNotContain(h.Log, l => l.Contains(Pdf));
    }

    [Fact]
    public async Task A_rate_limited_request_and_a_busy_one_each_log_one_line()
    {
        var h = new Harness();
        for (var i = 0; i < 8; i++)
            await h.Remote.HandleAsync("ph", [], new FileRequest("B" + i, "s1", null, 0, null, false));
        h.Log.Clear();
        await h.Ask("R9", "/etc/" + Token);
        Assert.Equal("file R9 -> err code=rate_limited", Assert.Single(h.Log));

        var busy = new Harness();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource();
        busy.Reader.OpenOverride = _ => { entered.TrySetResult(); release.Wait(); return new MemoryStream("%PDF-1.7 hello"u8.ToArray()); };
        var first = busy.Ask("R1");
        await entered.Task;
        await busy.Ask("R2", "/etc/" + Token);
        Assert.Equal("file R2 -> err code=busy", Assert.Single(busy.Log));
        release.Set();
        await first;
    }

    [Fact]
    public async Task A_matching_stamp_is_ok_file_same_and_sends_no_bytes()
    {
        var h = new Harness();
        await h.Ask("R1", stamp: $"{h.Reader.MtimeMs}-14");
        var body = Assert.Single(h.Sent.Replies).Body;
        Assert.Equal(("ok", FileFrames.Same, "s1"),
            (body.GetProperty("t").GetString(), body.GetProperty("code").GetString(), body.GetProperty("session_id").GetString()));
        Assert.Empty(h.Sent.Files);
    }

    [Fact]
    public async Task A_second_request_while_a_batch_is_being_read_is_busy_and_the_slot_comes_back()
    {
        var h = new Harness();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource();
        var opens = 0;
        h.Reader.OpenOverride = _ =>
        {
            if (Interlocked.Increment(ref opens) == 1) { entered.TrySetResult(); release.Wait(); }
            return new MemoryStream("%PDF-1.7 hello"u8.ToArray());
        };

        var first = h.Ask("R1");
        await entered.Task;
        await h.Ask("R2");
        Assert.Equal(FileFrames.Busy, h.Code(0));
        await h.Ask("R3", phone: "other");                         // one slot per phone, not per desk
        Assert.Single(h.Sent.Files);

        release.Set();
        await first;
        await h.Ask("R4");
        Assert.Equal(3, h.Sent.Files.Count);
        Assert.Single(h.Sent.Replies);
    }

    [Fact]
    public async Task A_read_that_outlives_the_deadline_is_unreadable_and_frees_the_slot()
    {
        var h = new Harness(timeout: TimeSpan.FromMilliseconds(50));
        using var release = new ManualResetEventSlim();
        h.Reader.OpenOverride = _ => { release.Wait(); return null; };
        await h.Ask("R1");
        Assert.Equal(RelayReplies.Unreadable, h.Code(0));
        Assert.Equal("file R1 TimeoutException", Assert.Single(h.Log));

        h.Reader.OpenOverride = null;
        release.Set();
        await h.Ask("R2");
        Assert.Single(h.Sent.Files);
    }

    [Fact]
    public async Task The_slot_is_free_before_the_last_window_goes_so_an_instant_next_pull_is_not_busy()
    {
        var h = new Harness(pdf: new byte[100_000]);
        Task? next = null;
        h.Sent.OnFile = n =>
        {
            if (n == 3) next = h.Ask("R2", from: 0);
            return true;
        };
        await h.Ask("R1");
        await next!;
        Assert.Empty(h.Sent.Replies);
        Assert.Equal(6, h.Sent.Files.Count);
    }

    [Fact]
    public async Task A_phone_that_goes_offline_mid_batch_stops_the_windows()
    {
        var h = new Harness(pdf: new byte[700_000]);
        h.Sent.OnFile = n =>
        {
            if (n == 2) h.Remote.PhoneOffline("ph");
            return true;
        };
        await h.Ask("R1");
        Assert.Equal(2, h.Sent.Files.Count);
        Assert.Contains(h.Log, l => l.StartsWith("file R1 abandoned at byte ", StringComparison.Ordinal) && l.EndsWith(": phone offline", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_window_the_link_could_not_send_ends_the_batch()
    {
        var h = new Harness(pdf: new byte[700_000]);
        h.Sent.OnFile = n => n < 3;
        await h.Ask("R1");
        Assert.Equal(3, h.Sent.Files.Count);
        Assert.Contains(h.Log, l => l.EndsWith(": not sent", StringComparison.Ordinal));

        // The interface's default, for a sender that predates frames-v24, produces nothing.
        IRemoteSender old = new OldSender();
        Assert.False(old.FileWindow("ph", "R", "{}"));
    }

    private sealed class OldSender : IRemoteSender
    {
        public void Reply(string phoneId, string? sessionId, string plaintext) { }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
    }
}
