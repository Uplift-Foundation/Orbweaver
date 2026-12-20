using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 on the local panel: a real LocalCliChatSession over a real transcript naming real picture files, and the
// panel drawing what it resolves. In UiTests because the session's reads land on the Avalonia dispatcher.
[Collection("Settings")]
public class CliPicturesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb552-ui-").FullName;
    private readonly List<string> _toClean = new();
    private readonly Func<string, bool> _previousFile = ChatLinks.OpenFile;
    private readonly List<string> _opened = new();

    public CliPicturesTests() => ChatLinks.OpenFile = path => { _opened.Add(path); return true; };

    public void Dispose()
    {
        ChatLinks.OpenFile = _previousFile;
        foreach (var id in _toClean) ChatPanel.CloseFor(id);
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    internal static byte[] Png(int w, int h, SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(colour);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private static string Reply(string uuid, string text) =>
        "{\"type\":\"assistant\",\"uuid\":\"" + uuid + "\",\"timestamp\":\"2026-12-11T18:09:00Z\","
        + "\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":" + Json(text) + "}]}}";

    private static string ReadResult(string uuid, byte[] png) =>
        "{\"type\":\"user\",\"uuid\":\"" + uuid + "\",\"timestamp\":\"2026-12-11T18:08:41Z\",\"message\":{\"role\":\"user\",\"content\":"
        + "[{\"type\":\"tool_result\",\"tool_use_id\":\"" + "toolu_noname_" + Guid.NewGuid().ToString("N") + "\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"base64\","
        + "\"media_type\":\"image/png\",\"data\":\"" + Convert.ToBase64String(png) + "\"}}]}]}}";

    private List<string> Pictures(int n)
    {
        var paths = new List<string>();
        for (var i = 1; i <= n; i++)
        {
            var path = Path.Combine(_root, $"option-{i:D2}.png");
            File.WriteAllBytes(path, Png(40 + i, 30, new SKColor((byte)(i * 20), 80, 160)));
            paths.Add(path);
        }
        return paths;
    }

    private string Transcript(params string[] rows)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, string.Join('\n', rows) + "\n");
        return path;
    }

    private static void PumpUntil(Func<bool> done, string what)
    {
        for (var i = 0; i < 600 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done(), $"timed out waiting for {what}");
    }

    private static LocalCliChatSession Started(string transcript, ChatPictureSource? source = null)
    {
        var session = new LocalCliChatSession("cb552-" + Guid.NewGuid().ToString("N"), new SessionStatus
        {
            Source = SessionSource.ClaudeCode, TranscriptPath = transcript, State = "idle", Title = "",
        }) { Pictures = source ?? new ChatPictureSource() };
        session.Start();
        PumpUntil(() => session.State == RemoteChatState.Connected, "the initial load");
        return session;
    }

    private static List<ChatTurn> PathPictures(LocalCliChatSession s) => s.History.Where(t => t.PicturePath is not null).ToList();

    // Ten paths in one reply and a Read result: eleven picture turns, every path picture resolved once shown. The
    // ten share the reply's uuid, so this is also the proof that the session's seen-set does not drop them.
    [AvaloniaFact]
    public void A_reply_naming_ten_files_and_a_read_result_resolve_to_eleven_pictures()
    {
        var paths = Pictures(10);
        var session = Started(Transcript(
            ReadResult("r1", Png(8, 8, SKColors.Red)),
            Reply("a1", "Here are all ten:\n" + string.Join("\n", paths))));

        Assert.Equal(10, PathPictures(session).Count);
        Assert.All(PathPictures(session), t => Assert.Null(t.ImageBytes));   // nothing read before a panel shows them

        session.PicturesShown();
        PumpUntil(() => PathPictures(session).All(t => t.ImageBytes is not null), "ten pictures");

        Assert.Equal(paths, PathPictures(session).Select(t => t.PicturePath));
        Assert.Equal(11, session.History.Count(t => t.ImageBytes is not null));
        foreach (var t in PathPictures(session))
        {
            using var back = SKBitmap.Decode(t.ImageBytes);
            Assert.NotNull(back);
        }
        // The reply keeps every path as text.
        Assert.All(paths, p => Assert.Contains(p, session.History.Single(t => t.Text.StartsWith("Here are")).Text));
        session.Dispose();
    }

    // The paired negative: a file that is gone draws nothing, and its turn and its link stay.
    [AvaloniaFact]
    public void A_vanished_file_draws_nothing_and_the_rest_still_draw()
    {
        var paths = Pictures(3);
        File.Move(paths[1], paths[1] + ".gone");
        var session = Started(Transcript(Reply("a1", "Pictures:\n" + string.Join("\n", paths))));
        session.PicturesShown();
        PumpUntil(() => PathPictures(session)[0].ImageBytes is not null && PathPictures(session)[2].ImageBytes is not null, "the two that exist");
        // Give the missing one every chance to arrive before asserting it did not.
        for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Assert.Null(PathPictures(session)[1].ImageBytes);
        Assert.Contains(paths[1], session.History[0].Text);
        session.Dispose();
    }

    [AvaloniaFact]
    public void Hiding_releases_path_pictures_keeps_inline_ones_and_showing_again_reads_the_current_file()
    {
        var paths = Pictures(1);
        var session = Started(Transcript(ReadResult("r1", Png(8, 8, SKColors.Red)), Reply("a1", "Done: " + paths[0])));
        session.PicturesShown();
        var picture = PathPictures(session).Single();
        PumpUntil(() => picture.ImageBytes is not null, "the picture");
        var first = picture.ImageBytes!;
        var inline = session.History.Single(t => t.Role == ChatRole.System && t.ImageBytes is not null);

        Assert.Equal(first.Length, session.ReleasePictures());
        Assert.Null(picture.ImageBytes);
        Assert.NotNull(inline.ImageBytes);

        // Replaced under the same name while hidden: the next show draws the new contents.
        File.WriteAllBytes(paths[0], Png(300, 120, SKColors.Green));
        File.SetLastWriteTimeUtc(paths[0], DateTime.UtcNow.AddMinutes(1));
        session.PicturesShown();
        PumpUntil(() => picture.ImageBytes is not null, "the replaced picture");
        using var back = SKBitmap.Decode(picture.ImageBytes);
        Assert.Equal(300, back.Width);

        session.PicturesHidden();
        Assert.Null(picture.ImageBytes);
        session.Dispose();
    }

    [AvaloniaFact]
    public void A_picture_arriving_on_the_live_tail_resolves_while_shown_and_not_while_hidden()
    {
        var paths = Pictures(2);
        var transcript = Transcript(Reply("a0", "starting"));
        var session = Started(transcript);
        session.PicturesShown();

        File.AppendAllText(transcript, Reply("a1", "first " + paths[0]) + "\n");
        typeof(LocalCliChatSession).GetMethod("Pump", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(session, null);
        PumpUntil(() => PathPictures(session).Count == 1 && PathPictures(session)[0].ImageBytes is not null, "the live picture");

        session.PicturesHidden();
        File.AppendAllText(transcript, Reply("a2", "second " + paths[1]) + "\n");
        typeof(LocalCliChatSession).GetMethod("Pump", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(session, null);
        PumpUntil(() => PathPictures(session).Count == 2, "the second row");
        for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Assert.All(PathPictures(session), t => Assert.Null(t.ImageBytes));
        session.Dispose();
    }

    // A reply older than the first window: paging it in resolves its picture too.
    [AvaloniaFact]
    public void A_picture_paged_in_from_the_backlog_resolves()
    {
        var paths = Pictures(1);
        var filler = Enumerable.Range(0, 700).Select(i => Reply("f" + i, new string('x', 1000))).ToArray();
        var session = Started(Transcript([Reply("old", "long ago " + paths[0]), .. filler]));
        session.PicturesShown();
        Assert.Empty(PathPictures(session));
        Assert.True(session.HasMore);

        while (session.HasMore && PathPictures(session).Count == 0)
        {
            var load = session.LoadOlderAsync(CancellationToken.None);
            PumpUntil(() => load.IsCompleted, "a backlog page");
        }
        var picture = PathPictures(session).Single();
        PumpUntil(() => picture.ImageBytes is not null, "the paged-in picture");
        session.Dispose();
    }

    // QA-mac round 1: a row longer than a page, where a page ends exactly on its newline (every Codex image view
    // writes one), stalled paging for good: the window's only newline was its last byte, so it reported no progress.
    // Paged to the top now, the turns before that row are reached, an earlier picture included. Old code: a stall.
    [AvaloniaFact]
    public void Paging_steps_over_a_row_longer_than_a_page_and_reaches_the_first_turn()
    {
        var earlier = Pictures(1)[0];
        var rows = new List<string> { Reply("first", "the very first turn, with " + earlier) };
        rows.Add(Reply("big", "x" + new string('y', 1600 * 1024)));
        for (var i = 0; i < 45; i++) rows.Add(Reply($"after-{i}", $"turn {i} after the big row"));
        var session = Started(Transcript([.. rows]));
        Assert.DoesNotContain(session.History, t => t.PicturePath == earlier);
        session.PicturesShown();

        var pages = 0;
        while (session.HasMore && pages < 20)
        {
            var load = session.LoadOlderAsync(CancellationToken.None);
            PumpUntil(() => load.IsCompleted, "a page");
            pages++;
            Assert.True(load.Result, $"page {pages} made no progress");
        }
        Assert.False(session.HasMore);
        Assert.StartsWith("the very first turn", session.History[0].Text);
        // The picture before the long row is reached, and it resolves.
        var picture = Assert.Single(session.History, t => t.PicturePath == earlier);
        PumpUntil(() => picture.ImageBytes is not null, "the earlier picture");
        session.Dispose();
    }

    // ---- the panel ----

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static List<Image> Thumbnails(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<Image>()
            .Where(im => im.Width == 228 && im.Source is not null).ToList();

    private (ChatPanel Panel, FakeChatSession Fake) Open(IEnumerable<ChatTurn> turns)
    {
        var id = "cb552-panel-" + Guid.NewGuid();
        _toClean.Add(id);
        var fake = new FakeChatSession(turns) { SessionId = id, DisplayName = "Pictures" };
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        Flush();
        return (ChatPanelTestAccess.Instance!, fake);
    }

    [AvaloniaFact]
    public async Task The_panel_draws_ten_picture_turns_under_the_reply_with_no_empty_bubbles()
    {
        var paths = Pictures(10);
        var reply = new ChatTurn { Role = ChatRole.Assistant, Text = "Ten:\n" + string.Join("\n", paths), IsComplete = true };
        var pictures = ChatPicturePaths.PictureTurns(reply.Text, reply.At);
        var (panel, fake) = Open([reply, .. pictures]);
        Assert.Equal(1, fake.PicturesShownCount);

        // Bytes arrive late, as the session delivers them.
        var source = new ChatPictureSource();
        foreach (var p in pictures) p.ImageBytes = source.Resolve(p.PicturePath)!.Bytes;
        for (var i = 0; i < 60 && Thumbnails(panel).Count < 10; i++) { Flush(); await Task.Delay(10); }
        Assert.Equal(10, Thumbnails(panel).Count);

        // A picture-only row carries no text of its own: the transcript has exactly as many non-empty text blocks
        // as the same reply drawn without its picture rows.
        // Each picture is captioned with its file name, small, under it, in order.
        Assert.Equal(paths.Select(Path.GetFileName), Captions(panel));

        var withPictures = NonEmptyTexts(panel);
        var (alone, _) = Open([new ChatTurn { Role = ChatRole.Assistant, Text = reply.Text, IsComplete = true }]);
        Assert.Equal(NonEmptyTexts(alone), withPictures);

    }

    private static List<string?> Captions(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("pictureCaption") && t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    private static int VisibleBubbleRows(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<Border>()
            .Count(b => b.Name == "BubbleRow" && b.IsVisible);

    // A picture turn draws nothing until its picture lands, and nothing at all if it never does: no empty bubble,
    // and no caption naming a picture that is not there.
    [AvaloniaFact]
    public async Task A_picture_that_never_arrives_draws_no_row_and_no_caption()
    {
        var reply = new ChatTurn { Role = ChatRole.Assistant, Text = "Two:\n/Users/w/gone.png\n/Users/w/here.png", IsComplete = true };
        var pictures = ChatPicturePaths.PictureTurns(reply.Text, reply.At);
        Assert.All(pictures, p => Assert.True(p.IsPicture));
        var (panel, _) = Open([reply, .. pictures]);
        Assert.Equal(1, VisibleBubbleRows(panel));
        Assert.Empty(Captions(panel));

        pictures[1].ImageBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR4nGM4oaEBRwzEcQDRQxGBSNLB6wAAAABJRU5ErkJggg==");
        // The picture decodes on a worker and reaches the UI by a posted job, so wait for its caption to draw
        // (as the sibling tests do) rather than asserting after one flush.
        for (var i = 0; i < 100 && Captions(panel).Count < 1; i++) { Flush(); await Task.Delay(10); }
        Flush();
        Assert.Equal(2, VisibleBubbleRows(panel));
        Assert.Equal(["here.png"], Captions(panel));
    }

    // W-1: locally a picture row shows only once its picture resolves and decodes. A missing file, a text file named
    // .png and a file over the size cap produce no row and no orphan caption; the real one does. A missing file that
    // appears later shows the next time the panel shows its pictures.
    [AvaloniaFact]
    public async Task Missing_fake_and_oversized_files_draw_no_row_and_a_real_one_does()
    {
        var real = Pictures(1)[0];
        var missing = Path.Combine(_root, "missing.png");
        var fake = Path.Combine(_root, "textfile.png");
        File.WriteAllText(fake, "not a picture at all");
        var huge = Path.Combine(_root, "huge.png");
        using (var fs = File.Create(huge)) fs.SetLength(21L * 1024 * 1024);   // sparse: over the 20 MiB cap

        var session = Started(Transcript(Reply("a1", "Four:\n" + string.Join("\n", missing, fake, huge, real))));
        Assert.Equal(4, PathPictures(session).Count);
        Assert.All(PathPictures(session), t => Assert.True(t.IsPicture));
        _toClean.Add(session.SessionId);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        var panel = ChatPanelTestAccess.Instance!;

        for (var i = 0; i < 100 && Captions(panel).Count < 1; i++) { Flush(); await Task.Delay(10); }
        for (var i = 0; i < 20; i++) { Flush(); await Task.Delay(5); }   // every chance for the others to arrive
        Assert.Equal(["option-01.png"], Captions(panel));
        Assert.Equal(2, VisibleBubbleRows(panel));   // the reply and the one real picture
        Assert.Single(Thumbnails(panel));
        Assert.Contains(missing, session.History[0].Text);   // the reply still names every path

        File.WriteAllBytes(missing, Png(20, 20, new SKColor(10, 200, 10)));
        session.PicturesHidden();
        session.PicturesShown();
        for (var i = 0; i < 100 && Captions(panel).Count < 2; i++) { Flush(); await Task.Delay(10); }
        Assert.Equal(["missing.png", "option-01.png"], Captions(panel));
        Assert.Equal(3, VisibleBubbleRows(panel));
    }

    // A turn that is not a picture turn draws its text as a body even when it carries bytes (a pasted picture).
    [AvaloniaFact]
    public void Only_the_marker_makes_text_a_caption()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR4nGM4oaEBRwzEcQDRQxGBSNLB6wAAAABJRU5ErkJggg==");
        var (panel, _) = Open([new ChatTurn { Role = ChatRole.User, Text = "look at this", ImageBytes = png, IsComplete = true }]);
        Assert.Empty(Captions(panel));
        Assert.Contains("look at this", NonEmptyTexts(panel));
    }

    private static List<string> NonEmptyTexts(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(Rendered).Where(t => t.Length > 0).ToList();

    // A path the agent wrote as a markdown link stays a file link with its picture under it. (A bare path in prose
    // is text, by ChatMarkdown's own rule, before and after this ticket.)
    [AvaloniaFact]
    public void A_path_written_as_a_link_is_still_a_file_link_that_opens()
    {
        var paths = Pictures(1);
        var reply = new ChatTurn { Role = ChatRole.Assistant, Text = $"Saved it: [option-01.png]({paths[0]})", IsComplete = true };
        Assert.Single(ChatPicturePaths.PictureTurns(reply.Text, reply.At));
        var (panel, _) = Open([reply, .. ChatPicturePaths.PictureTurns(reply.Text, reply.At)]);

        var block = panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<SelectableTextBlock>()
            .First(b => Rendered(b).Contains("option-01", StringComparison.Ordinal));
        var index = Rendered(block).IndexOf("option-01", StringComparison.Ordinal) + 1;
        var rect = block.TextLayout.HitTestTextRange(index, 1).First();
        var at = block.TranslatePoint(new Point(block.Padding.Left + rect.X + rect.Width / 2, block.Padding.Top + rect.Y + rect.Height / 2), panel)!.Value;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        block.RaiseEvent(new PointerPressedEventArgs(block, pointer, panel, at, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        Dispatcher.UIThread.RunJobs();
        block.RaiseEvent(new PointerReleasedEventArgs(block, pointer, panel, at, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        for (var i = 0; i < 50 && _opened.Count == 0; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }

        Assert.Equal([paths[0]], _opened);
    }

    [AvaloniaFact]
    public void Closing_the_panel_tells_the_session_to_let_its_pictures_go()
    {
        var (_, fake) = Open([new ChatTurn { Role = ChatRole.Assistant, Text = "hi", IsComplete = true }]);
        Assert.Equal((1, 0), (fake.PicturesShownCount, fake.PicturesHiddenCount));
        ChatPanel.HideFor(fake.SessionId);
        Flush();
        // At least once: unbinding more than once is harmless, since letting bytes go twice frees nothing more.
        Assert.True(fake.PicturesHiddenCount >= 1);
    }

    private static string Rendered(TextBlock block)
    {
        if (!string.IsNullOrEmpty(block.Text)) return block.Text!;
        if (block.Inlines is null) return "";
        return string.Concat(block.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
    }
}
