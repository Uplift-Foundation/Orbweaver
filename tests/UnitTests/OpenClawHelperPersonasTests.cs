using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-591: a helper's persona, read over the gateway, against an in-memory socket
// answering in the shape agents.workspace.get and .list gave live (2026.11.2).
[Collection("Settings")]
public class OpenClawHelperPersonasTests : IDisposable
{
    public void Dispose()
    {
        OpenClawSessions.SetGatewayForTests(null);
        OpenClawHelperPersonas.Clear();
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private const string Identity = "# IDENTITY.md\n\n- **Name:** Mags Delgado\n- **Voice:** af_sky\n";

    private sealed class Workspace
    {
        public string? Identity { get; set; } = OpenClawHelperPersonasTests.Identity;
        public string[] Pictures { get; set; } = ["mags.png"];
        public bool PictureFails { get; set; }
        public bool Refuses { get; set; }
    }

    private static async Task<(FakeGatewaySocket Socket, OpenClawGateway Gateway)> ConnectedAsync(Workspace files)
    {
        var socket = new FakeGatewaySocket();
        socket.PushEvent("connect.challenge", new { nonce = "nonce-1" });

        socket.OnRequest = request =>
        {
            if (request.Method == "connect")
                return FakeGatewaySocket.Ok(request.Id, new
                {
                    protocol = 4,
                    server = new { version = "2026.11.2" },
                    auth = new { scopes = new[] { "operator.read" } },
                    features = new { methods = new[] { "agents.workspace.get", "agents.workspace.list" } },
                    policy = new { tickIntervalMs = 15_000 }
                });

            if (files.Refuses) return FakeGatewaySocket.Error(request.Id, "INVALID_REQUEST", "no", null);

            if (request.Method == "agents.workspace.list")
                return FakeGatewaySocket.Ok(request.Id, new
                {
                    entries = files.Pictures.Select(n => new { name = n, path = "helpers/avatars/" + n, kind = "file" })
                });

            var path = request.Params.GetProperty("path").GetString()!;
            if (path.EndsWith("IDENTITY.md", StringComparison.Ordinal))
                return files.Identity is { } text
                    ? FakeGatewaySocket.Ok(request.Id, new { file = new { encoding = "utf8", content = text } })
                    : FakeGatewaySocket.Error(request.Id, "INVALID_REQUEST", "workspace file not found", null);

            return files.PictureFails
                ? FakeGatewaySocket.Error(request.Id, "INVALID_REQUEST", "no", null)
                : FakeGatewaySocket.Ok(request.Id, new
                {
                    file = new { encoding = "base64", content = Convert.ToBase64String([1, 2, 3]) }
                });
        };

        var gateway = new OpenClawGateway("gw.local", 4443, "gw-token",
            (_, _, _, _) => Task.FromResult(new OpenClawSocket.Connection(socket, Stream.Null, "fp-abc")),
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        var result = await gateway.ConnectAsync(null, CancellationToken.None);
        Assert.Equal(OpenClawGateway.Outcome.Connected, result.Outcome);
        return (socket, gateway);
    }

    private static int Asked(FakeGatewaySocket socket) => socket.Requests.Count(r => r.Method != "connect");

    private static Task Load(OpenClawGateway gateway, long now) =>
        OpenClawHelperPersonas.LoadAsync(gateway, "a", "mags", now, CancellationToken.None);

    [Fact]
    public async Task APersonaAndItsPictureComeFromTheAgentsWorkspaceOnce()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace { Pictures = ["june.png", "mags.png"] });

        await Load(gateway, 0);

        var persona = OpenClawHelperPersonas.Get("a", "mags")!;
        Assert.Equal("Mags Delgado", persona.Name);
        Assert.Equal("af_sky", persona.Voice);
        Assert.Equal(new byte[] { 1, 2, 3 }, persona.Avatar);
        Assert.Equal(["helpers/mags/IDENTITY.md", "helpers/avatars", "helpers/avatars/mags.png"],
            socket.Requests.Where(r => r.Method != "connect").Select(r => r.Params.GetProperty("path").GetString()));

        await Load(gateway, 10 * OpenClawHelperPersonas.RetryAfterMs);
        Assert.Equal(3, Asked(socket));
    }

    [Fact]
    public async Task AnUnnamedPersonaWithNoPictureIsAnAnswerToo()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace { Identity = "# IDENTITY.md\n", Pictures = [] });

        await Load(gateway, 0);

        var persona = OpenClawHelperPersonas.Get("a", "mags")!;
        Assert.Equal("mags", persona.Name);
        Assert.Null(persona.Avatar);
        await Load(gateway, 10 * OpenClawHelperPersonas.RetryAfterMs);
        Assert.Equal(2, Asked(socket));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AFailureIsAskedAgainLaterAFewTimes(bool noIdentity, bool refuses)
    {
        var files = new Workspace { Refuses = refuses };
        if (noIdentity) files.Identity = null;
        var (socket, gateway) = await ConnectedAsync(files);

        await Load(gateway, 0);
        await Load(gateway, OpenClawHelperPersonas.RetryAfterMs - 1);
        Assert.Equal(1, Asked(socket));
        Assert.Null(OpenClawHelperPersonas.Get("a", "mags"));

        for (var i = 1; i <= 8; i++) await Load(gateway, i * OpenClawHelperPersonas.RetryAfterMs);
        Assert.Equal(OpenClawHelperPersonas.MaxAttempts, Asked(socket));
    }

    [Fact]
    public async Task APictureThatFailsKeepsTheNameAndIsAskedAgain()
    {
        var files = new Workspace { PictureFails = true };
        var (_, gateway) = await ConnectedAsync(files);

        await Load(gateway, 0);
        Assert.Equal("Mags Delgado", OpenClawHelperPersonas.Get("a", "mags")!.Name);
        Assert.Null(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);

        files.PictureFails = false;
        await Load(gateway, OpenClawHelperPersonas.RetryAfterMs);
        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
    }

    [Fact]
    public async Task OnlyRunningHelpersThatNameSomeoneAreLookedUp()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace());
        OpenClawSessions.Session Session(string key, string? label, bool helper) =>
            new(key, "t", "", "idle", DateTime.UtcNow, null, SessionKind.Unknown, false,
                Label: label, IsHelper: helper);

        await OpenClawSessions.LoadHelperPersonasAsync(gateway,
        [
            Session("agent:a:subagent:1", "Research attorneys", true),
            Session("agent:a:dashboard:2", "Mags: x", false),
            Session("odd-key", "Mags: x", true),
            Session("agent:a:subagent:3", "Mags: x", true),
        ], 0, CancellationToken.None);

        Assert.Equal(3, Asked(socket));
        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags"));
    }

    // --- the replies ---

    [Theory]
    [InlineData("""{"file":{"encoding":"utf8","content":"hi"}}""", "hi")]
    [InlineData("""{"file":{"content":"hi"}}""", "hi")]
    [InlineData("""{"file":{"encoding":"base64","content":"aGk="}}""", "hi")]
    [InlineData("""{"file":{"encoding":"base64","content":"%%"}}""", null)]
    [InlineData("""{"file":{"content":5}}""", null)]
    [InlineData("""{"file":5}""", null)]
    [InlineData("""{}""", null)]
    [InlineData("""[]""", null)]
    public void AFileReplyIsItsBytes(string reply, string? expected)
    {
        var bytes = OpenClawHelperPersonas.ContentOf(Json(reply));
        Assert.Equal(expected, bytes is null ? null : Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("""{"entries":[{"name":"mags.txt"},{"name":"Mags.JPG"},{"name":7},3]}""", "helpers/avatars/Mags.JPG")]
    [InlineData("""{"entries":[{"name":"mags.webp"},{"name":"mags.gif"}]}""", "helpers/avatars/mags.gif")]
    [InlineData("""{"entries":[{"name":"magsy.png"}]}""", null)]
    [InlineData("""{"entries":5}""", null)]
    [InlineData("""5""", null)]
    public void ThePictureIsTheImageNamedForTheSlug(string listing, string? expected) =>
        Assert.Equal(expected, OpenClawHelperPersonas.PictureIn(Json(listing), "mags"));
}
