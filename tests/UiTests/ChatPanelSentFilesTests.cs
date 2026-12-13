using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Orbweaver.Tests;

// CB-545: a click on a file an agent sent with SendUserFile.
//
// The turn is produced by ChatTranscript.Map from a SendUserFile row, so what is clicked is exactly what a session
// would show. Same method as ChatPanelFileLinkTests: a pointer event on the bubble block at the link's own text, the
// opener swapped for a recorder. The click's real application launch is not run (see that class's header); the
// relative-path row here is hand-built, no relative path having been captured from a live session.
[Collection("Settings")]
public class ChatPanelSentFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb545-ui-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _toClean = new();
    private readonly List<string> _opened = new();
    private readonly Func<string, bool> _previousFile = ChatLinks.OpenFile;

    public ChatPanelSentFilesTests()
    {
        Directory.CreateDirectory(_dir);
        ChatLinks.OpenFile = path => { _opened.Add(path); return true; };
    }

    public void Dispose()
    {
        ChatLinks.OpenFile = _previousFile;
        foreach (var id in _toClean) ChatPanel.HideFor(id);
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string File(string name)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, "%PDF");
        return path;
    }

    // The assistant turn ChatTranscript.Map makes from a SendUserFile row written in a session whose cwd is cwd.
    private static ChatTurn SentTurn(string cwd, string caption, params string[] files)
    {
        var row = JsonSerializer.Serialize(new
        {
            type = "assistant",
            uuid = "11111111-1111-4111-8111-1111111111bb",
            timestamp = "2026-11-25T05:32:48.435Z",
            cwd,
            message = new
            {
                role = "assistant",
                content = new object[]
                {
                    new { type = "tool_use", id = "toolu_cb545ui", name = "SendUserFile", input = new { files, caption, status = "normal" } }
                }
            }
        });
        return ChatTranscript.Map(new[] { row }).Single().Turn;
    }

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private (ChatPanel Panel, FakeChatSession Fake) Open(ChatTurn turn, Action<FakeChatSession>? arrange = null)
    {
        var id = "sentfiles-" + Guid.NewGuid();
        _toClean.Add(id);
        var fake = new FakeChatSession(new[] { turn }) { SessionId = id, DisplayName = "Sent Files" };
        arrange?.Invoke(fake);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        Flush();
        return (ChatPanelTestAccess.Instance!, fake);
    }

    private static string Rendered(TextBlock block)
    {
        if (!string.IsNullOrEmpty(block.Text)) return block.Text!;
        if (block.Inlines is null) return "";
        return string.Concat(block.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
    }

    private static SelectableTextBlock BlockSaying(ChatPanel panel, string text) =>
        panel.FindControl<ItemsControl>("Turns")!
            .GetVisualDescendants()
            .OfType<SelectableTextBlock>()
            .First(b => Rendered(b).Contains(text, StringComparison.Ordinal));

    private static void Click(ChatPanel panel, string label)
    {
        var block = BlockSaying(panel, label);
        var index = Rendered(block).IndexOf(label, StringComparison.Ordinal) + 1;
        var rect = block.TextLayout.HitTestTextRange(index, 1).First();
        var local = new Point(block.Padding.Left + rect.X + rect.Width * 0.5, block.Padding.Top + rect.Y + rect.Height / 2);
        var point = block.TranslatePoint(local, panel)!.Value;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);

        block.RaiseEvent(new PointerPressedEventArgs(
            block, pointer, panel, point, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 1));
        Dispatcher.UIThread.RunJobs();
        block.RaiseEvent(new PointerReleasedEventArgs(
            block, pointer, panel, point, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
    }

    [AvaloniaFact]
    public void AClickOnEachSentFileOpensThatFileResolvedAgainstTheSessionsFolder()
    {
        var first = File("first.pdf");
        var second = File("second.md");
        var turn = SentTurn(_dir, "Here you go", "first.pdf", "./second.md");
        var (panel, fake) = Open(turn);

        // The caption and both labels are drawn, and the tool line is not.
        Assert.Contains("Here you go", Rendered(BlockSaying(panel, "Here you go")));
        Assert.DoesNotContain("SendUserFile", Rendered(BlockSaying(panel, "Here you go")));

        Click(panel, "first.pdf");
        Assert.Equal(new[] { first }, _opened);

        Click(panel, "second.md");
        Assert.Equal(new[] { first, second }, _opened);
        Assert.Equal(new[] { first, second }, fake.FetchedFiles);
    }

    [AvaloniaFact]
    public async Task AClickOnASentFileOfAPeerAsksThePeerForTheFarPath()
    {
        var cached = File("cached.pdf");
        var turn = SentTurn("/Users/a/Docs", "From the mini", "brief.pdf");
        var (panel, fake) = Open(turn, f =>
        {
            f.FileHost = ChatFileHost.Peer;
            f.FileHostName = "Mac Mini";
            f.FileAnswer = _ => ChatFileResult.Cached(cached, executable: false);
        });

        Click(panel, "brief.pdf");
        await Until(() => _opened.Count == 1);

        Assert.Equal(new[] { "/Users/a/Docs/brief.pdf" }, fake.FetchedFiles);
        Assert.Equal(new[] { cached }, _opened);
    }

    [AvaloniaFact]
    public void ARefusedPeerFileSaysSoUnderTheBubbleAndOpensNothing()
    {
        var turn = SentTurn("/Users/a/Docs", "Outside", "/private/tmp/outside.pdf");
        var (panel, _) = Open(turn, f =>
        {
            f.FileHost = ChatFileHost.Peer;
            f.FileHostName = "Mac Mini";
            f.FileAnswer = _ => ChatFileResult.Refused("forbidden_path");
        });

        Click(panel, "outside.pdf");
        Flush();

        Assert.Empty(_opened);
        Assert.Equal("Mac Mini doesn't share that folder.", turn.FileNote);
    }

    private sealed class NoFilesSession(ChatTurn turn) : IRemoteChatSession
    {
        public string SessionId { get; } = "nofiles-" + Guid.NewGuid();
        public string DisplayName => "Cloud-ish";
        public RemoteChatState State => RemoteChatState.Connected;
        public IReadOnlyList<ChatTurn> History { get; } = new List<ChatTurn> { turn };

        public event Action<ChatTurn>? TurnAdded { add { } remove { } }
        public event Action<ChatTurn>? TurnUpdated { add { } remove { } }
        public event Action<RemoteChatState>? StateChanged { add { } remove { } }

        public Task<ChatSendOutcome> SendAsync(string text) => Task.FromResult(ChatSendOutcome.Sent);

        public void Cancel() { }
    }

    [AvaloniaFact]
    public void ASentFileInASessionWithNoFilesIsItsLabelAloneAndOpensNothing()
    {
        var session = new NoFilesSession(SentTurn("/Users/a/Docs", "Cloud send", "brief.pdf"));
        _toClean.Add(session.SessionId);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        Flush();
        var panel = ChatPanelTestAccess.Instance!;
        var block = BlockSaying(panel, "brief.pdf");

        Assert.Null(block.Tag);
        Click(panel, "brief.pdf");
        Assert.Empty(_opened);
    }
}
