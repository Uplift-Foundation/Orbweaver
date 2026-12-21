using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// CB-583 (the lead's F3): the pictures a send could not take go back in the strip, for a local paste
// as for a remote one. The panel is the real ChatPanel and the session is the fake, so each arm of
// what the panel does with an ImageSendResult is driven on its own; the remote path over a real
// link is PastedPicturesOverPeerTests.
[Collection("Settings")]
public class PastedPicturesPanelTests : IDisposable
{
    private readonly List<string> _sessionIds = new();

    public void Dispose()
    {
        foreach (var id in _sessionIds) ChatPanel.HideFor(id);
    }

    private FakeChatSession NewFake()
    {
        var id = "fake-" + Guid.NewGuid();
        _sessionIds.Add(id);
        return new FakeChatSession { SessionId = id, DisplayName = "Fake", SlashCommands = Array.Empty<SlashCommand>() };
    }

    private static void Flush() => Dispatcher.UIThread.RunJobs();

    private static async Task FlushAsync()
    {
        for (var i = 0; i < 20; i++) { Flush(); await Task.Delay(5); }
    }

    private static async Task PasteABitmap(ChatPanel panel)
    {
        var input = panel.FindControl<TextBox>("Input")!;
        input.Focus();
        var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96));
        await panel.Clipboard!.SetBitmapAsync(bitmap);
        var gesture = TextBox.PasteGesture!;
        input.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = gesture.Key, KeyModifiers = gesture.KeyModifiers
        });
        await FlushAsync();
    }

    private static void TypeAndEnter(ChatPanel panel, string text)
    {
        var input = panel.FindControl<TextBox>("Input")!;
        input.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
        Flush();
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Flush();
    }

    private static async Task SentAsync(ChatPanel panel, int sends)
    {
        for (var i = 0; i < 100 && panel.CompletedSendsForTests < sends; i++) { Flush(); await Task.Delay(10); }
        Assert.True(panel.CompletedSendsForTests >= sends);
    }

    private static List<ChatPanel.PendingImage> Strip(ChatPanel panel) =>
        ((System.Collections.IEnumerable)panel.FindControl<ItemsControl>("Attachments")!.ItemsSource!)
            .Cast<ChatPanel.PendingImage>().ToList();

    private ChatPanel Open(FakeChatSession fake)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        Flush();
        return ChatPanelTestAccess.Instance!;
    }

    [AvaloniaFact]
    public async Task ASendThatWentWithOnlyOneOfTwoPicturesPutsJustTheOtherBackInTheStrip()
    {
        var fake = NewFake();
        var panel = Open(fake);
        await PasteABitmap(panel);
        await PasteABitmap(panel);
        var both = Strip(panel).Select(p => p.Path).ToList();
        Assert.Equal(2, both.Count);
        fake.KeepOnSend = paths => [paths[1]];

        TypeAndEnter(panel, "two pictures");
        await SentAsync(panel, 1);

        // The text went and the box is empty; the picture that did not is back, and it is the same file.
        Assert.Equal("", panel.FindControl<TextBox>("Input")!.Text);
        Assert.True(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);
        Assert.Equal([both[1]], Strip(panel).Select(p => p.Path));
        Assert.Equal(both, fake.SentWithImages.Single().ImagePaths);
    }

    [AvaloniaFact]
    public async Task ASendThatTookEveryPictureLeavesTheStripEmptyAndHidden()
    {
        var fake = NewFake();
        var panel = Open(fake);
        await PasteABitmap(panel);

        TypeAndEnter(panel, "all of it");
        await SentAsync(panel, 1);

        Assert.Empty(Strip(panel));
        Assert.False(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);
    }

    [AvaloniaFact]
    public async Task ASendThatFailedPutsEveryPictureBackAndKeepsTheText()
    {
        var fake = NewFake();
        fake.SendOutcome = ChatSendOutcome.Failed;
        var panel = Open(fake);
        await PasteABitmap(panel);
        await PasteABitmap(panel);
        var both = Strip(panel).Select(p => p.Path).ToList();

        TypeAndEnter(panel, "nobody there");
        await SentAsync(panel, 1);

        Assert.Equal("nobody there", panel.FindControl<TextBox>("Input")!.Text);
        Assert.Equal(both, Strip(panel).Select(p => p.Path));
    }

    // The paste was taken as a picture, and then the session could no longer take one (a link that
    // dropped between the two): the picture was never sent, so it is still the person's.
    [AvaloniaFact]
    public async Task APictureNeverOfferedToASessionThatStoppedTakingThemIsBackInTheStrip()
    {
        var fake = NewFake();
        var panel = Open(fake);
        await PasteABitmap(panel);
        var path = Strip(panel).Single().Path;
        fake.CanSendImages = false;

        TypeAndEnter(panel, "words only now");
        await SentAsync(panel, 1);

        Assert.Equal(["words only now"], fake.SentTexts);
        Assert.Empty(fake.SentWithImages);
        Assert.Equal([path], Strip(panel).Select(p => p.Path));
    }

    [AvaloniaFact]
    public async Task RestoredPicturesGoBeforeWhateverWasPastedWhileTheSendWasInFlight()
    {
        var fake = NewFake();
        var panel = Open(fake);
        await PasteABitmap(panel);
        var held = Strip(panel).ToList();
        panel.FindControl<ItemsControl>("Attachments")!.IsVisible = false;
        ((System.Collections.IList)panel.FindControl<ItemsControl>("Attachments")!.ItemsSource!).Clear();

        await PasteABitmap(panel);     // pasted after Enter, while the send was out
        var newer = Strip(panel).Single();

        panel.RestorePictures(fake, held, [held[0].Path]);

        Assert.Equal([held[0].Path, newer.Path], Strip(panel).Select(p => p.Path));
        Assert.True(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);
    }

    [AvaloniaFact]
    public async Task NothingIsRestoredIntoAnotherConversationsStripOrWhenNothingWasKept()
    {
        var fake = NewFake();
        var panel = Open(fake);
        await PasteABitmap(panel);
        var held = Strip(panel).ToList();
        ((System.Collections.IList)panel.FindControl<ItemsControl>("Attachments")!.ItemsSource!).Clear();
        panel.FindControl<ItemsControl>("Attachments")!.IsVisible = false;

        // The panel has moved to a different session by the time the answer lands.
        panel.RestorePictures(NewFake(), held, [held[0].Path]);
        Assert.Empty(Strip(panel));
        Assert.False(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);

        // And an answer that kept nothing restores nothing.
        panel.RestorePictures(fake, held, []);
        Assert.Empty(Strip(panel));

        // Control: the same call for this session with a picture to keep does restore it.
        panel.RestorePictures(fake, held, [held[0].Path]);
        Assert.Single(Strip(panel));
    }
}
