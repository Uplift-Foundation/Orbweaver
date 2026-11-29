using System.Net;
using System.Text;
using Xunit;

namespace Orbweaver.Tests.Muse;

// The whole sign-in flow through the real MuseHttp against a loopback server that
// plays the three measured replies. What the unit tests cannot show is that the
// extra headers, several Set-Cookie lines and the carried Cookie header survive a
// real HTTP exchange, so this is the test of that seam.
public sealed class MuseSignInLoopbackTests
{
    private const string Csrf = "csrf-0123456789abcdefghijklmnopqrstuvwxyz0123";
    private const string Sess = "hatch-sess-value-abcdefghijklmnopqrstuvwxyz";
    private const string MetaToken = "frl-meta-token-never-read";

    private sealed record Seen(string Path, string Cookie, string? Csrf, string? Waterfall, string? Sec, string Body);

    private sealed class Server : IDisposable
    {
        private readonly HttpListener _listener;
        public string Root { get; }
        public List<Seen> Requests { get; } = new();
        private readonly Func<string, HttpListenerResponse, string> _reply;
        private readonly Task _loop;

        public Server(Func<string, HttpListenerResponse, string> reply)
        {
            (_listener, Root) = LoopbackHttp.Start();
            _reply = reply;
            _loop = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch (Exception) { return; }
                    using var rd = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await rd.ReadToEndAsync();
                    var path = ctx.Request.Url!.AbsolutePath;
                    lock (Requests)
                        Requests.Add(new Seen(path, ctx.Request.Headers["Cookie"] ?? "", ctx.Request.Headers["X-Hatch-CSRF-Token"],
                            ctx.Request.Headers["X-Hatch-Waterfall-Id"], ctx.Request.Headers["Sec-Fetch-Site"], body));
                    var resp = ctx.Response;
                    var json = _reply(path, resp);
                    var bytes = Encoding.UTF8.GetBytes(json);
                    resp.OutputStream.Write(bytes);
                    resp.Close();
                }
            });
        }

        public void Dispose() { _listener.Close(); try { _loop.Wait(2000); } catch { } }
    }

    // The three measured replies, with the cookies the real server sets.
    private static string Measured(string path, HttpListenerResponse r)
    {
        switch (path)
        {
            case "/api/auth/native/restart":
                r.StatusCode = 201;
                r.AppendHeader("Set-Cookie", "hatch_native_auth_state=st1; Path=/; Max-Age=600; HttpOnly; Secure");
                r.AppendHeader("Set-Cookie", "hatch_native_auth_device=dv1; Path=/; HttpOnly; Secure");
                r.AppendHeader("Set-Cookie", "hatch_native_auth_temp=tp1; Path=/; HttpOnly; Secure");
                r.AppendHeader("Set-Cookie", "hatch_native_auth_csrf=cs1; Path=/; HttpOnly; Secure");
                return "{\"flow_state\":\"started\",\"csrf_token\":\"" + Csrf + "\",\"saved_accounts\":[],\"tos\":{}}";
            case "/api/auth/native/send-otp":
                r.StatusCode = 201;
                return "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}";
            case "/api/auth/native/confirm-otp":
                r.StatusCode = 200;
                r.AppendHeader("Set-Cookie", "hatch_sess=" + Sess + "; Max-Age=2592000; Domain=.muse.ai; HttpOnly; Secure; SameSite=Lax");
                return "{\"redirect_to\":\"/\",\"auth_meta_session\":{\"frl_access_token\":\"" + MetaToken + "\",\"frl_account_id\":\"1\"}}";
            default:
                r.StatusCode = 404;
                return "{}";
        }
    }

    private static MuseSignInFlow Flow(Server s, DateTime now) =>
        new(new MuseHttp(MuseHttp.Build(), s.Root), () => now, () => "US", () => Guid.Parse("11111111-2222-3333-4444-555555555555"));

    [Fact]
    public async Task WholeFlow_ThroughTheRealTransport_SignsIn()
    {
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        using var server = new Server(Measured);
        var f = Flow(server, now);

        Assert.Equal(MuseSignInResult.CodeSent, await f.RequestCodeAsync("someone@example.org", default));
        Assert.Equal(MuseSignInResult.SignedIn, await f.ConfirmAsync("482913", default));

        Assert.Equal(Sess, f.SignIn!.HatchSess);
        Assert.Equal(now.AddDays(30), f.SignIn.ExpiresUtc);

        var seen = server.Requests;
        Assert.Equal(new[] { "/api/auth/native/restart", "/api/auth/native/send-otp", "/api/auth/native/confirm-otp" }, seen.Select(x => x.Path));
        Assert.All(seen, x => Assert.Equal("11111111-2222-3333-4444-555555555555", x.Waterfall));
        Assert.All(seen, x => Assert.Equal("same-origin", x.Sec));
        Assert.Null(seen[0].Csrf);
        Assert.Equal(Csrf, seen[1].Csrf);
        Assert.Equal(Csrf, seen[2].Csrf);
        // Four Set-Cookie lines on one reply came back as four cookies and went out again in one header.
        var carried = "hatch_native_auth_state=st1; hatch_native_auth_device=dv1; hatch_native_auth_temp=tp1; hatch_native_auth_csrf=cs1";
        Assert.Equal("", seen[0].Cookie);
        Assert.Equal(carried, seen[1].Cookie);
        Assert.Equal(carried, seen[2].Cookie);
        Assert.Contains("\"contact_point\":\"someone@example.org\"", seen[1].Body);
        Assert.Contains("\"otp_code\":\"482913\"", seen[2].Body);
        Assert.Contains("\"remember_device\":true", seen[2].Body);
    }

    [Fact]
    public async Task WrongCode_ThroughTheRealTransport_IsWrongCode_WithTheServersDetail()
    {
        using var server = new Server((path, r) =>
        {
            if (path != "/api/auth/native/confirm-otp") return Measured(path, r);
            r.StatusCode = 400;
            return "{\"type\":\"invalidOtp\",\"title\":\"Bad code\",\"detail\":\"That code is not right.\"}";
        });
        var f = Flow(server, DateTime.UtcNow);
        await f.RequestCodeAsync("someone@example.org", default);
        Assert.Equal(MuseSignInResult.WrongCode, await f.ConfirmAsync("000000", default));
        Assert.Equal("That code is not right.", f.Detail);
        Assert.Null(f.SignIn);
    }

    [Fact]
    public async Task Checkpoint403_ThroughTheRealTransport_NeedsABrowser()
    {
        using var server = new Server((path, r) =>
        {
            if (path != "/api/auth/native/send-otp") return Measured(path, r);
            r.StatusCode = 403;
            return "{\"type\":\"checkpointRequired\",\"checkpointUrl\":\"https://example.test/cp\"}";
        });
        var f = Flow(server, DateTime.UtcNow);
        Assert.Equal(MuseSignInResult.NeedsBrowser, await f.RequestCodeAsync("someone@example.org", default));
    }

    [Fact]
    public async Task ServerThatIsGone_IsUnreachable()
    {
        var (l, root) = LoopbackHttp.Start();
        l.Close();
        var f = new MuseSignInFlow(new MuseHttp(MuseHttp.Build(), root), () => DateTime.UtcNow, () => "US");
        Assert.Equal(MuseSignInResult.Unreachable, await f.RequestCodeAsync("someone@example.org", default));
    }

    [Fact]
    public async Task ServerThatNeverAnswers_IsUnreachable_ThroughTheRealTimeout()
    {
        var gate = new TaskCompletionSource();
        using var server = new Server((path, r) => { gate.Task.Wait(TimeSpan.FromSeconds(3)); r.Abort(); return ""; });
        var f = new MuseSignInFlow(new MuseHttp(MuseHttp.Build(), server.Root, TimeSpan.FromMilliseconds(200)), () => DateTime.UtcNow, () => "US");
        Assert.Equal(MuseSignInResult.Unreachable, await f.RequestCodeAsync("someone@example.org", default));
        gate.TrySetResult();
    }
}
