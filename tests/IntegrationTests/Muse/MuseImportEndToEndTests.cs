using System.Net;
using System.Text;
using Xunit;

namespace Orbweaver.Tests.Muse;

// The real pieces together: a cookies file on disk, MuseCookieSources, MuseImport,
// the real MuseHttp over loopback, the real MuseCookieStore on disk, then MuseAuth
// reading what was stored. Only muse.ai is a stand-in.
public sealed class MuseImportEndToEndTests : IDisposable
{
    private static readonly string Value = new string('a', 60) + new string('B', 60);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "muse-import-" + Guid.NewGuid().ToString("N"));
    public MuseImportEndToEndTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static async Task<T> WithServer<T>(Func<HttpListenerRequest, (int, string)> answer, Func<string, Task<T>> run)
    {
        var (listener, root) = LoopbackHttp.Start();
        var loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var (status, body) = answer(ctx.Request);
                ctx.Response.StatusCode = status;
                ctx.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
                ctx.Response.Close();
            }
        });
        try { return await run(root); }
        finally { listener.Close(); await loop; }
    }

    private string JarFile(string cookie = "hatch_sess")
    {
        var p = Path.Combine(_dir, "cookies.txt");
        File.WriteAllText(p, "# Netscape HTTP Cookie File\n#HttpOnly_.muse.ai\tTRUE\t/\tTRUE\t"
            + DateTimeOffset.UtcNow.AddDays(29).ToUnixTimeSeconds() + "\t" + cookie + "\t" + Value + "\n");
        return p;
    }

    [Fact]
    public async Task File_ToStoreToAuth_ThroughTheRealHttpAndStore()
    {
        var store = new MuseCookieStore(_dir, new MusePlainWrap(), () => DateTime.UtcNow);
        var seenCookies = new List<string?>();
        var result = await WithServer(
            req =>
            {
                seenCookies.Add(req.Headers["Cookie"]);
                return req.Url!.AbsolutePath switch
                {
                    "/api/auth/check" => (200, "{\"access_token\":\"acc\"}"),
                    "/api/session" => (200, "{\"vm_id\":\"vm9\"}"),
                    "/api/hatch/token" => (200, "{\"token\":\"tok\"}"),
                    _ => (404, "{}"),
                };
            },
            async root =>
            {
                var http = new MuseHttp(MuseHttp.Build(), root);
                var imp = await MuseImport.RunAsync(MuseCookieSources.FromFile(JarFile(), DateTime.UtcNow), http, store, () => DateTime.UtcNow, default);
                Assert.Equal(MuseImportOutcome.SignedIn, imp.Outcome);
                var (ticket, failure) = await new MuseAuth(http, store, () => DateTime.UtcNow).TicketAsync(false, default);
                return (ticket, failure);
            });

        Assert.Equal(MuseAuthFailure.None, result.failure);
        Assert.Equal(new MuseTicket("vm9", "tok", result.ticket!.IssuedUtc), result.ticket);
        Assert.All(seenCookies, c => Assert.Equal("hatch_sess=" + Value, c));
        Assert.Equal("cookies file", store.Load()!.Source);
        Assert.NotNull(store.Load()!.ExpiresUtc);
    }

    [Fact]
    public async Task RefusedCookie_LeavesTheFileOnDiskUntouched()
    {
        var store = new MuseCookieStore(_dir, new MusePlainWrap(), () => DateTime.UtcNow);
        store.Save(new MuseSignIn("WORKING", null, "paste", DateTime.UtcNow));
        var before = File.ReadAllText(Path.Combine(_dir, "muse-signin.json"));

        var r = await WithServer(_ => (401, "{}"), async root =>
            await MuseImport.RunAsync(MuseCookieSources.FromFile(JarFile(), DateTime.UtcNow),
                new MuseHttp(MuseHttp.Build(), root), store, () => DateTime.UtcNow, default));

        Assert.Equal(MuseImportOutcome.NotAccepted, r.Outcome);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_dir, "muse-signin.json")));
    }

    [Fact]
    public void RealFileSource_MissingOversizedAndWrongCookie()
    {
        Assert.Equal("That file does not exist.", MuseCookieSources.FromFile(Path.Combine(_dir, "nope.txt"), DateTime.UtcNow).Problem);

        var big = Path.Combine(_dir, "big.txt");
        File.WriteAllBytes(big, new byte[MuseCookieSources.MaxFileBytes + 1]);
        Assert.Contains("too large", MuseCookieSources.FromFile(big, DateTime.UtcNow).Problem);

        Assert.Contains("No hatch_sess", MuseCookieSources.FromFile(JarFile("datr"), DateTime.UtcNow).Problem);
    }

    [Fact]
    public void RealFileSource_UnreadableFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var p = JarFile();
        File.SetUnixFileMode(p, UnixFileMode.None);
        try { Assert.Equal("That file could not be read.", MuseCookieSources.FromFile(p, DateTime.UtcNow).Problem); }
        finally { File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }
}
