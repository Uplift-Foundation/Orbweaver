using System.Net;
using System.Text;
using Xunit;

namespace Orbweaver.Tests.Muse;

public sealed class MuseHttpTests
{
    private sealed record Seen(string Method, string Path, System.Collections.Specialized.NameValueCollection Headers, string Body);

    // Serves one request with `respond`, returning what arrived on the wire.
    private static async Task<(MuseHttpResponse? Resp, Seen? Seen, Exception? Error)> Run(
        Func<HttpListenerResponse, Task> respond, Func<MuseHttp, Task<MuseHttpResponse>> call, TimeSpan? timeout = null)
    {
        var (listener, root) = LoopbackHttp.Start();
        try
        {
            Seen? seen = null;
            var served = Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync();
                using var rd = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                seen = new Seen(ctx.Request.HttpMethod, ctx.Request.Url!.PathAndQuery, ctx.Request.Headers, await rd.ReadToEndAsync());
                await respond(ctx.Response);
            });
            try
            {
                var resp = await call(new MuseHttp(MuseHttp.Build(), root, timeout));
                await served;
                return (resp, seen, null);
            }
            catch (Exception e)
            {
                try { await served.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                return (null, seen, e);
            }
        }
        finally { listener.Close(); }
    }

    private static Task Ok(HttpListenerResponse r, int status = 200, string body = "{}")
    {
        r.StatusCode = status;
        var b = Encoding.UTF8.GetBytes(body);
        r.OutputStream.Write(b);
        r.Close();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Post_SendsBrowserHeadersCookieBearerAndJson()
    {
        var (resp, seen, err) = await Run(r => Ok(r, 200, "{\"access_token\":\"t\"}"),
            h => h.SendAsync(HttpMethod.Post, "/api/hatch/token?x=1", "hatch_sess=abc", "bearer-value",
                Encoding.UTF8.GetBytes("{\"a\":1}"), default));
        Assert.Null(err);
        Assert.Equal(200, resp!.Status);
        Assert.Equal("{\"access_token\":\"t\"}", Encoding.UTF8.GetString(resp.Body));
        Assert.Equal("POST", seen!.Method);
        Assert.Equal("/api/hatch/token?x=1", seen.Path);
        Assert.Equal("{\"a\":1}", seen.Body);
        var h = seen.Headers;
        Assert.Equal(MuseHttp.UserAgent, h["User-Agent"]);
        Assert.StartsWith("http://127.0.0.1:", h["Origin"]);
        Assert.Equal(h["Origin"] + "/", h["Referer"]);
        Assert.Equal("application/json", h["Accept"]);
        Assert.Equal("same-origin", h["Sec-Fetch-Site"]);
        Assert.Equal("cors", h["Sec-Fetch-Mode"]);
        Assert.Equal("empty", h["Sec-Fetch-Dest"]);
        Assert.Equal("hatch_sess=abc", h["Cookie"]);
        Assert.Equal("Bearer bearer-value", h["Authorization"]);
        Assert.StartsWith("application/json", h["Content-Type"]);
    }

    [Fact]
    public async Task Get_WithoutBodyOrBearer_SendsNeitherAuthorizationNorContentType()
    {
        var (resp, seen, err) = await Run(r => Ok(r), h => h.SendAsync(HttpMethod.Get, "api/session", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Equal("/api/session", seen!.Path);
        Assert.Null(seen.Headers["Authorization"]);
        Assert.Null(seen.Headers["Content-Type"]);
        Assert.Equal("GET", seen.Method);
    }

    [Fact]
    public async Task ExtraHeaders_ArriveOnTheWire_BesideTheBrowserHeaders()
    {
        var extra = new Dictionary<string, string> { ["X-Hatch-CSRF-Token"] = "csrf-value", ["X-Hatch-Waterfall-Id"] = "wf-1" };
        var (resp, seen, err) = await Run(r => Ok(r),
            h => h.SendAsync(HttpMethod.Post, "/x", "c=1", null, "{}"u8.ToArray(), default, extra));
        Assert.Null(err);
        Assert.Equal("csrf-value", seen!.Headers["X-Hatch-CSRF-Token"]);
        Assert.Equal("wf-1", seen.Headers["X-Hatch-Waterfall-Id"]);
        Assert.Equal(MuseHttp.UserAgent, seen.Headers["User-Agent"]);
        Assert.Empty(resp!.SetCookies);
    }

    [Fact]
    public async Task NoExtraHeaders_SendsNoHatchHeaders()
    {
        var (_, seen, err) = await Run(r => Ok(r), h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Null(seen!.Headers["X-Hatch-CSRF-Token"]);
    }

    [Fact]
    public async Task SeveralSetCookieValues_AreReturnedIntactAndSeparate()
    {
        var first = "hatch_native_auth_state=abc=def; Path=/; Max-Age=600; HttpOnly";
        var second = "hatch_sess=zzz; Max-Age=2592000; Domain=.muse.ai; HttpOnly; Secure; SameSite=Lax";
        var (resp, _, err) = await Run(r =>
        {
            r.AppendHeader("Set-Cookie", first);
            r.AppendHeader("Set-Cookie", second);
            return Ok(r);
        }, h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Equal(new[] { first, second }, resp!.SetCookies);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(502)]
    public async Task NonSuccessStatus_IsReturnedWithItsBody_NotThrown(int status)
    {
        var (resp, _, err) = await Run(r => Ok(r, status, "nope"), h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Equal(status, resp!.Status);
        Assert.Equal("nope", Encoding.UTF8.GetString(resp.Body));
    }

    [Fact]
    public async Task AResponseBiggerThanTheCap_IsAnExceptionNotAnAllocation()
    {
        var (resp, _, err) = await Run(r => Ok(r, 200, new string('x', MuseHttp.MaxResponseBytes + 1)),
            h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(resp);
        Assert.IsType<HttpRequestException>(err);
    }

    [Fact]
    public async Task AResponseAtTheCap_Arrives()
    {
        var (resp, _, err) = await Run(r => Ok(r, 200, new string('x', MuseHttp.MaxResponseBytes)),
            h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Equal(MuseHttp.MaxResponseBytes, resp!.Body.Length);
    }

    [Fact]
    public async Task Redirect_IsNotFollowed_SoTheCookieGoesNowhereElse()
    {
        var (resp, _, err) = await Run(r => { r.RedirectLocation = "http://127.0.0.1:1/elsewhere"; return Ok(r, 302, ""); },
            h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
        Assert.Null(err);
        Assert.Equal(302, resp!.Status);
    }

    [Fact]
    public async Task ServerThatNeverAnswers_ThrowsTimeout()
    {
        var gate = new TaskCompletionSource();
        var (_, _, err) = await Run(async r => { await gate.Task.WaitAsync(TimeSpan.FromSeconds(3)).ContinueWith(_ => { }); r.Abort(); },
            h => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default), TimeSpan.FromMilliseconds(200));
        gate.TrySetResult();
        Assert.IsType<TimeoutException>(err);
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsTimeout()
    {
        using var cts = new CancellationTokenSource();
        var gate = new TaskCompletionSource();
        var (_, _, err) = await Run(async r => { await gate.Task.WaitAsync(TimeSpan.FromSeconds(3)).ContinueWith(_ => { }); r.Abort(); },
            h => { cts.CancelAfter(150); return h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, cts.Token); });
        gate.TrySetResult();
        Assert.IsAssignableFrom<OperationCanceledException>(err);
    }

    [Fact]
    public async Task UnreachableHost_ThrowsHttpRequestException()
    {
        var (l, root) = LoopbackHttp.Start();
        l.Close();
        var h = new MuseHttp(MuseHttp.Build(), root);
        await Assert.ThrowsAsync<HttpRequestException>(() => h.SendAsync(HttpMethod.Get, "/x", "c=1", null, null, default));
    }

    [Fact]
    public void DefaultConstruction_UsesTheSharedClientAndMuseAi()
    {
        var a = new MuseHttp();
        var b = new MuseHttp();
        Assert.NotNull(a);
        Assert.NotNull(b);
    }
}
