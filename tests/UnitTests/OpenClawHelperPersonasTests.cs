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

    private const string Identity = "# IDENTITY.md\n\n- **Name:** Mags Delgado\n- **Voice:** af_sky\n- **Avatar:** avatars/mags.png\n";

    private sealed class Workspace
    {
        public string? Identity { get; set; } = OpenClawHelperPersonasTests.Identity;
        public string[] Pictures { get; set; } = ["mags.png"];
        public bool PictureFails { get; set; }
        public bool Refuses { get; set; }
        public bool Down { get; set; }
        public bool EmptyNamedPicture { get; set; }
        public bool NoAvatarFolder { get; set; }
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

            if (files.Down) return FakeGatewaySocket.Error(request.Id, "UNAVAILABLE", "try again", null);
            if (files.Refuses) return No(request.Id);

            if (request.Method == "agents.workspace.list")
                return files.NoAvatarFolder ? No(request.Id) : FakeGatewaySocket.Ok(request.Id, new
                {
                    entries = files.Pictures.Select(n => new { name = n, path = "helpers/avatars/" + n, kind = "file" })
                });

            var path = request.Params.GetProperty("path").GetString()!;
            if (path.EndsWith("IDENTITY.md", StringComparison.Ordinal))
                return files.Identity is { } text
                    ? FakeGatewaySocket.Ok(request.Id, new { file = new { encoding = "utf8", content = text } })
                    : No(request.Id);

            // Answered, with no content: the first time only, so the listing's read works.
            if (files.EmptyNamedPicture)
            {
                files.EmptyNamedPicture = false;
                return FakeGatewaySocket.Ok(request.Id, new { });
            }

            if (files.PictureFails) return FakeGatewaySocket.Error(request.Id, "UNAVAILABLE", "busy", null);

            return files.Pictures.Any(n => path == "helpers/avatars/" + n)
                ? FakeGatewaySocket.Ok(request.Id, new
                {
                    file = new { encoding = "base64", content = Convert.ToBase64String([1, 2, 3]) }
                })
                : No(request.Id);
        };

        var gateway = new OpenClawGateway("gw.local", 4443, "gw-token",
            (_, _, _, _) => Task.FromResult(new OpenClawSocket.Connection(socket, Stream.Null, "fp-abc")),
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        var result = await gateway.ConnectAsync(null, CancellationToken.None);
        Assert.Equal(OpenClawGateway.Outcome.Connected, result.Outcome);
        return (socket, gateway);
    }

    private static object No(string id) =>
        FakeGatewaySocket.Error(id, "INVALID_REQUEST", "workspace file not found", null);

    private static IEnumerable<string?> Paths(FakeGatewaySocket socket) =>
        socket.Requests.Where(r => r.Method != "connect").Select(r => r.Params.GetProperty("path").GetString());

    private static int Asked(FakeGatewaySocket socket) => socket.Requests.Count(r => r.Method != "connect");

    private static Task Load(OpenClawGateway gateway, long now) =>
        OpenClawHelperPersonas.LoadAsync(gateway, "a", "mags", now, CancellationToken.None);

    [Fact]
    public async Task APersonaAndThePictureItNamesAreReadFromTheWorkspaceOnce()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace());

        await Load(gateway, 0);

        var persona = OpenClawHelperPersonas.Get("a", "mags")!;
        Assert.Equal("af_sky", persona.Voice);
        Assert.Equal(new byte[] { 1, 2, 3 }, persona.Avatar);
        Assert.Equal(["helpers/mags/IDENTITY.md", "helpers/avatars/mags.png"], Paths(socket));

        await Load(gateway, 10 * OpenClawHelperPersonas.MissingRecheckMs);
        Assert.Equal(2, Asked(socket));
    }

    [Theory]
    [InlineData("- **Avatar:** ../../secret.png")]
    [InlineData("- **Avatar:** avatars/gone.png")]
    [InlineData("")]
    public async Task APictureThePersonaCannotNameIsLookedForByItsName(string avatarLine)
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace { Identity = "# IDENTITY.md\n" + avatarLine });

        await Load(gateway, 0);

        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
        Assert.DoesNotContain(Paths(socket), p => p!.Contains("..", StringComparison.Ordinal));
        Assert.Contains("helpers/avatars", Paths(socket));
    }

    [Fact]
    public async Task ANamedPictureThatAnswersWithNothingIsLookedForByItsName()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace { EmptyNamedPicture = true });

        await Load(gateway, 0);

        Assert.Equal(new byte[] { 1, 2, 3 }, OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
        Assert.Contains("helpers/avatars", Paths(socket));
    }

    [Fact]
    public async Task NoPicturesFolderIsAPersonaWithoutAPicture()
    {
        var (socket, gateway) = await ConnectedAsync(
            new Workspace { Identity = "# IDENTITY.md\n", NoAvatarFolder = true });

        await Load(gateway, 0);
        await Load(gateway, 10 * OpenClawHelperPersonas.MissingRecheckMs);

        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags"));
        Assert.Null(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
        Assert.Equal(2, Asked(socket));
    }

    [Fact]
    public async Task APersonaWithNoPictureIsAnAnswerToo()
    {
        var (socket, gateway) = await ConnectedAsync(
            new Workspace { Identity = "# IDENTITY.md\n- **Avatar:** avatars/mags.png\n", Pictures = [] });

        await Load(gateway, 0);

        Assert.Null(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
        await Load(gateway, 10 * OpenClawHelperPersonas.MissingRecheckMs);
        Assert.Equal(3, Asked(socket));
    }

    // No file and a refused (or unknown) method are the same answer: remembered,
    // and looked at again only slowly, without end.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AMissingPersonaIsRememberedAndRecheckedSlowly(bool noIdentity, bool refuses)
    {
        var files = new Workspace { Refuses = refuses };
        if (noIdentity) files.Identity = null;
        var (socket, gateway) = await ConnectedAsync(files);

        await Load(gateway, 0);
        await Load(gateway, OpenClawHelperPersonas.MissingRecheckMs - 1);
        Assert.Equal(1, Asked(socket));
        Assert.Null(OpenClawHelperPersonas.Get("a", "mags"));

        for (var i = 1; i <= 8; i++) await Load(gateway, i * OpenClawHelperPersonas.MissingRecheckMs);
        Assert.Equal(9, Asked(socket));
    }

    [Fact]
    public async Task AFailedRequestIsRetriedSoonAFewTimes()
    {
        var (socket, gateway) = await ConnectedAsync(new Workspace { Down = true });

        await Load(gateway, 0);
        await Load(gateway, OpenClawHelperPersonas.RetryAfterMs - 1);
        Assert.Equal(1, Asked(socket));

        for (var i = 1; i <= 8; i++) await Load(gateway, i * OpenClawHelperPersonas.RetryAfterMs);
        Assert.Equal(OpenClawHelperPersonas.MaxAttempts, Asked(socket));
    }

    [Fact]
    public async Task APictureThatFailsKeepsThePersonaAndIsAskedAgain()
    {
        var files = new Workspace { PictureFails = true };
        var (_, gateway) = await ConnectedAsync(files);

        await Load(gateway, 0);
        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags"));
        Assert.Null(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);

        files.PictureFails = false;
        await Load(gateway, OpenClawHelperPersonas.RetryAfterMs);
        Assert.NotNull(OpenClawHelperPersonas.Get("a", "mags")!.Avatar);
    }

    [Theory]
    [InlineData("avatars/mags.png", "helpers/avatars/mags.png")]
    [InlineData("./avatars\\mags.JPG", "helpers/avatars/mags.JPG")]
    [InlineData("/etc/x.png", null)]
    [InlineData("\\\\host\\x.png", null)]
    [InlineData("C:\\x.png", null)]
    [InlineData("~/x.png", null)]
    [InlineData("avatars/../../x.png", null)]
    [InlineData("avatars/x\u0001.png", null)]
    [InlineData("avatars/notes.md", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void ThePicturePathInIdentityIsUntrusted(string? named, string? expected) =>
        Assert.Equal(expected, OpenClawHelperPersonas.PathFromIdentity(named));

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

        Assert.Equal(2, Asked(socket));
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
