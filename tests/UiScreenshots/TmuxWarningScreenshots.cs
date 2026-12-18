using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: a session that cannot find tmux, drawn through real Skia. Two captures,
// one per surface a person reads it on: the chat panel with the amber warning
// above the conversation, and the orb's tooltip with the warning as its first
// line. The hover itself is a native popup the headless renderer does not draw,
// so its content is rendered by the same ThoughtBubble the popup is made of,
// fed the orb's own tip body (the real line, not a copy).
//
// What a reviewer judges: that the warning is readable against the panel, wraps
// inside the 340pt width without pushing the conversation off, and sits above
// the folder in the tip rather than replacing it.
[Collection("Settings")]
public class TmuxWarningScreenshots : IDisposable
{
    private readonly List<string> _sessionIdsToClean = new();

    private static readonly string Project = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Source", "HauntedMansionTerminalTheme");

    // Never closed, as in ChatHeaderFactsScreenshots: closing a headless Window corrupts a process-wide FontManager cache.
    private static OrbWindow UnreachableOrb()
    {
        var orb = new OrbWindow(Guid.NewGuid().ToString());
        orb.UpdateFrom(new SessionStatus
        {
            Source = SessionSource.ClaudeCode,
            State = "idle",
            Title = "haunted-mansion",
            Cwd = Project,
            TmuxPane = "%3",
            TmuxMissing = true,
        });
        return orb;
    }

    public void Dispose()
    {
        foreach (var id in _sessionIdsToClean) ChatPanel.CloseFor(id);
    }

    [AvaloniaFact]
    public void TheChatPanelWarnsThatTeammatesWontStart()
    {
        var id = "tmux-warning-panel-" + Guid.NewGuid();
        _sessionIdsToClean.Add(id);
        var fake = new FakeChatSession(new[]
        {
            new ChatTurn { Role = ChatRole.User, Text = "Start a teammate to review the theme." },
            new ChatTurn
            {
                Role = ChatRole.Assistant,
                Text = "I can't start one from here: tmux is not on my PATH. Start me again from a login shell.",
            },
        })
        {
            SessionId = id,
            DisplayName = "Leota",
        };

        ChatPanel.OpenFor(UnreachableOrb(), fake);
        ScreenshotHelper.Flush();
        ScreenshotHelper.CaptureAlreadyShown(ChatPanelTestAccess.Instance!, "tmux-warning-chat-panel.png");
    }

    [AvaloniaFact]
    public void TheOrbTooltipLeadsWithTheWarning()
    {
        var orb = UnreachableOrb();
        var window = new Window
        {
            Width = 340, Height = 120, SizeToContent = SizeToContent.Manual,
            Content = OrbWindow.ThoughtBubble("Leota · haunted-mansion", orb.TipBody),
        };
        try
        {
            window.Show();
            ScreenshotHelper.Flush();
            ScreenshotHelper.Capture(window, "tmux-warning-orb-tooltip.png");
        }
        finally { window.Close(); }
    }
}
