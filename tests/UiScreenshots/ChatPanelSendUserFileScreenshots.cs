using System.Text.Json;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-545: what a SendUserFile call looks like in the chat panel: the agent's own bubble with its caption and one
// file link per file, in place of the grey tool line. The turn is made by ChatTranscript.Map from a SendUserFile row,
// so the capture shows what a session writes. Whether the links read as links, and the bullets as a list, on both
// renderers, is a judgement no assertion can make.
[Collection("Settings")]
public class ChatPanelSendUserFileScreenshots : IDisposable
{
    private readonly List<string> _panelsToClean = new();

    public void Dispose()
    {
        foreach (var id in _panelsToClean) ChatPanel.HideFor(id);
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static ChatTurn Sent()
    {
        var row = JsonSerializer.Serialize(new
        {
            type = "assistant",
            uuid = "11111111-1111-4111-8111-1111111111cc",
            timestamp = T0.AddMinutes(1).ToString("o"),
            cwd = "/Users/dev/Source/Orbweaver",
            message = new
            {
                role = "assistant",
                content = new object[]
                {
                    new
                    {
                        type = "tool_use",
                        id = "toolu_cb545shot",
                        name = "SendUserFile",
                        input = new
                        {
                            files = new[] { "./docs/Quarterly plan.pdf", "/Users/dev/Notes/readme.md" },
                            caption = "The plan and the notes you asked for",
                            status = "normal",
                            display = "attach"
                        }
                    }
                }
            }
        });
        return ChatTranscript.Map(new[] { row }).Single().Turn;
    }

    [AvaloniaFact]
    public void ACaptionAndTwoSentFiles()
    {
        var id = "screenshot-sendfiles-" + Guid.NewGuid();
        _panelsToClean.Add(id);
        var fake = new FakeChatSession(new[]
        {
            new ChatTurn { Role = ChatRole.User, Text = "send me the plan and the notes", IsComplete = true, At = T0 },
            Sent(),
        })
        {
            SessionId = id,
            DisplayName = "orbweaver",
        };
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        ScreenshotHelper.Flush();

        var panel = ChatPanelTestAccess.Instance!;
        panel.Width = 460;
        panel.Height = 360;
        ScreenshotHelper.Flush();

        ScreenshotHelper.CaptureAlreadyShown(panel, "chat-panel-sent-files.png");
    }
}
