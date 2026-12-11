using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 surface B: the near chat panel on another machine's Claude Code session, whose reply names ten image
// paths on the far disk. The far side is the real RemoteMirrorServer over a real transcript and real PNGs, with
// the FILE request's own scope rule and the real rendition; the near side is the real client, the real
// RemoteControlChatSession and the real ChatPanel. Only the courier between the two is a method call.
[Collection("Settings")]
public class CliPicturesOverPeerPanelTests : IDisposable
{
    private const string Account = ".claude";
    private const string Far = "claude-buddy-rc--claude-mini";
    private const string Near = "claude-buddy-rc--claude-laptop";
    private const string Name = "painter";

    private readonly bool _peerWas = OrbweaverSettings.PeerLinkEnabled;
    private readonly List<string> _panels = new();
    private readonly string _root;
    private readonly string _home;
    private readonly string _project;
    private RemoteMirrorClient _client = null!;
    private RemoteMirrorServer _server = null!;
    private bool _dropMedia;

    public CliPicturesOverPeerPanelTests()
    {
        OrbweaverSettings.PeerLinkEnabled = true;

        // Under the profile rather than the temp dir on a Mac: /private/var is a system folder, so a tree there
        // would be refused for the right reason and test nothing (MirrorRoundTripTests.Files.cs's note).
        var baseDir = OperatingSystem.IsWindows()
            ? Path.GetTempPath()
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _root = Path.Combine(baseDir, "cb552-ui-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home");
        _project = Path.Combine(_home, "proj");
        Directory.CreateDirectory(_project);
    }

    public void Dispose()
    {
        foreach (var id in _panels) ChatPanel.HideFor(id);
        OrbweaverSettings.PeerLinkEnabled = _peerWas;
        RemoteControlSessions.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static byte[] Png(int w, int h, SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(colour);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string Row(string type, string uuid, string text)
    {
        var at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var content = type == "user" ? JsonSerializer.Serialize(text) : $"[{{\"type\":\"text\",\"text\":{JsonSerializer.Serialize(text)}}}]";
        return $"{{\"type\":\"{type}\",\"uuid\":\"{uuid}\",\"timestamp\":\"{at}\",\"message\":{{\"role\":\"{type}\",\"content\":{content}}}}}";
    }

    // Ten real pictures in the session's folder, and a reply that lists them one per line.
    private List<string> TenPictures()
    {
        var paths = new List<string>();
        for (var i = 1; i <= 10; i++)
        {
            var path = Path.Combine(_project, $"option-{i:00}.png");
            File.WriteAllBytes(path, Png(80 + i, 60, new SKColor((byte)(i * 20), 90, 200)));
            paths.Add(path);
        }
        return paths;
    }

    private void Build(string transcript)
    {
        var fs = new BrowseFileSystem(_home, deniedExact: [], deniedTrees: []);
        PeerFileEnv Files() => new(new BrowseSettings([], Home: false), fs, PeerFileSource.Instance);

        var sessionId = Guid.NewGuid().ToString();
        var status = new SessionStatus
        {
            Source = SessionSource.ClaudeCode, Title = Name, State = "idle",
            TranscriptPath = transcript, Cwd = _project, SessionPid = 4242,
        };

        _server = new RemoteMirrorServer(Account, new RemoteMirrorServer.Seams(
            async (peer, line) => { await _client.OnFrameAsync(Far, MirrorProtocol.TryParseFrame(line)!); return true; },
            () => new List<(string, SessionStatus)> { (sessionId, status) },
            () => new List<AgentRoster.Entry> { new(Name, sessionId, 4242) },
            _ => true, _ => true, (_, _) => Task.FromResult(true),
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            Files: Files,
            ChatPictures: new PeerChatPictures(PeerMuseMedia.Pictures, Files,
                p => new ChatPictureSource().Resolve(p)?.Bytes, b => ChatPictureSource.FromBytes(b)?.Bytes)));

        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(async (peer, line) =>
        {
            var frame = MirrorProtocol.TryParseFrame(line)!;
            if (_dropMedia && frame.Type == MirrorProtocol.Media) return true;   // sent, never answered
            await _server.HandleAsync(Near, frame);
            return true;
        }));
        _client.TimeoutOverrideForTests = TimeSpan.FromSeconds(2);
        RemoteControlSessions.UseMirrorClientForTests(Account, _client);
        PeerSessions.UseClientForTests(_client);
        _client.RosterUpdated += () => RemoteControlSessions.RaiseMirrorChanged(Account);
    }

    private static async Task PumpUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
    }

    private async Task<RemoteControlChatSession> OpenAsync()
    {
        var session = new RemoteControlChatSession($"rc:{Account}:{Name}", Account, Name);
        session.PanelOpened();
        await _client.AskWhatTheyHaveAsync(new[] { Far });
        await PumpUntilAsync(() => session.History.Any(t => t.Text.Contains("option-01.png")));
        return session;
    }

    private ChatPanel Panel(RemoteControlChatSession session)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        _panels.Add(session.SessionId);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return ChatPanelTestAccess.Instance!;
    }

    // A's local-panel helpers, read the same way here so the near panel is held to what the local one draws.
    private static List<string?> Captions(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("pictureCaption") && t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    private static int VisibleBubbleRows(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<Border>()
            .Count(b => b.Name == "BubbleRow" && b.IsVisible);

    private static List<Image> Thumbnails(ChatPanel panel) =>
        panel.GetVisualDescendants().OfType<Image>().Where(im => im.Width == 228 && im.Source != null).ToList();

    [AvaloniaFact]
    public async Task TenPicturesAFarReplyNamesAreDrawnOnTheNearPanelFromBytesTheFarSideSent()
    {
        var paths = TenPictures();
        var transcript = Path.Combine(_root, "t.jsonl");
        File.WriteAllLines(transcript, [Row("user", "u1", "show me the options"),
            Row("assistant", "a1", "Here are the ten:\n" + string.Join("\n", paths))]);
        Build(transcript);

        var session = await OpenAsync();
        // Picture turns are captioned with their file name; the reply that names them holds whole paths.
        var names = paths.Select(Path.GetFileName).ToHashSet();
        var pictures = session.History.Where(t => names.Contains(t.Text)).ToList();
        await PumpUntilAsync(() => pictures.Count == 10 && pictures.All(t => t.ImageBytes is not null));

        Assert.Equal(10, pictures.Count);
        for (var i = 0; i < 10; i++)
            Assert.Equal(ChatPictureSource.FromBytes(File.ReadAllBytes(paths[i]))!.Bytes, pictures[i].ImageBytes);

        // The near side was never handed a path to read: the turns carry bytes, not a PicturePath.
        Assert.All(session.History, t => Assert.Null(t.PicturePath));

        // And the reply's own text, with every path in it, is still there to click.
        Assert.Contains(session.History, t => t.Text.StartsWith("Here are the ten:") && paths.All(t.Text.Contains));

        var panel = Panel(session);
        await PumpUntilAsync(() =>
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return Thumbnails(panel).Count == 10;
        });
        Assert.Equal(10, Thumbnails(panel).Count);

        // Captioned under each picture, as the local panel draws them: the marker crossed with the turn.
        Assert.All(pictures, t => Assert.True(t.IsPicture));
        Assert.Equal(paths.Select(Path.GetFileName), Captions(panel));
    }

    [AvaloniaFact]
    public async Task APictureWhoseMediaRequestFailsLeavesTheReplyTextAndDrawsNothing()
    {
        var paths = TenPictures().Take(1).ToList();
        var transcript = Path.Combine(_root, "t.jsonl");
        File.WriteAllLines(transcript, [Row("assistant", "a1", "Here: " + paths[0])]);
        Build(transcript);
        _dropMedia = true;

        var session = await OpenAsync();
        var picture = Assert.Single(session.History, t => t.Text == Path.GetFileName(paths[0]));
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(picture.ImageBytes);
        Assert.Contains(session.History, t => t.Text.Contains(paths[0]));

        // A picture that never arrived draws no row at all on the near panel, not a caption naming nothing.
        Assert.True(picture.IsPicture);
        var panel = Panel(session);
        Assert.Empty(Captions(panel));
        Assert.Equal(session.History.Count(t => !t.IsPicture), VisibleBubbleRows(panel));   // every row but the picture
    }

    [AvaloniaFact]
    public async Task APictureOutsideTheFarScopeNeverReachesTheNearPanelAsAnEmptyOrCaptionOnlyRow()
    {
        var outside = Path.Combine(_root, "outside.png");
        File.WriteAllBytes(outside, Png(30, 30, SKColors.Red));
        var inside = TenPictures().Take(1).Single();
        var transcript = Path.Combine(_root, "t.jsonl");
        File.WriteAllLines(transcript, [Row("assistant", "a1", "Two:\n" + outside + "\n" + inside)]);
        Build(transcript);

        var session = await OpenAsync();
        var picture = Assert.Single(session.History, t => t.Text == Path.GetFileName(inside));
        Assert.DoesNotContain(session.History, t => t.Text is "" or "outside.png");   // no bubble, no caption-only row
        await PumpUntilAsync(() => picture.ImageBytes is not null);
        Assert.Equal(ChatPictureSource.FromBytes(File.ReadAllBytes(inside))!.Bytes, picture.ImageBytes);
    }

    // The other kind of picture on the same link: one the user pasted into Claude Code with words of their own. It
    // crosses with an id but without the picture flag, so the near panel draws the typed words as the bubble's body
    // with the picture in it, and never as a file-name caption. Beside it, a reply's CLI picture is flagged and
    // captioned, so the one panel shows both kinds the way the local panel does.
    [AvaloniaFact]
    public async Task APastedPictureWithTypedTextKeepsItsTextAsTheBodyBesideACaptionedCliPicture()
    {
        var pasted = Convert.ToBase64String(Png(64, 48, SKColors.SeaGreen));
        const string typed = "this mockup, but warmer";
        var at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var user = $"{{\"type\":\"user\",\"uuid\":\"u1\",\"timestamp\":\"{at}\",\"message\":{{\"role\":\"user\",\"content\":["
                   + $"{{\"type\":\"image\",\"source\":{{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"{pasted}\"}}}},"
                   + $"{{\"type\":\"text\",\"text\":\"[Image #1] {typed}\"}}]}}}}";
        var made = Path.Combine(_project, "option-01.png");
        File.WriteAllBytes(made, Png(90, 60, SKColors.Coral));
        var transcript = Path.Combine(_root, "pasted.jsonl");
        File.WriteAllLines(transcript, [user, Row("assistant", "a1", "Warmer:\n" + made)]);
        Build(transcript);

        var session = await OpenAsync();
        var mine = Assert.Single(session.History, t => t.Text == typed);
        var cli = Assert.Single(session.History, t => t.Text == "option-01.png");
        await PumpUntilAsync(() => mine.ImageBytes is not null && cli.ImageBytes is not null);

        Assert.NotNull(mine.ImageBytes);                 // the pasted picture crossed, by id
        Assert.False(mine.IsPicture);                    // and without the flag
        Assert.True(cli.IsPicture);

        var panel = Panel(session);
        Assert.Equal(["option-01.png"], Captions(panel));   // only the CLI picture is captioned
        Assert.Contains(panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<SelectableTextBlock>(),
            b => b.IsEffectivelyVisible && (b.Text ?? "").Contains(typed));   // the typed words are a body
    }
}
