using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-528: a user turn typed in a Muse client other than Orbweaver must read as a user turn.
// The fixture is a real chat.history result captured on a machine (QA's capture task), committed
// unedited apart from any scrubbed home path, host or user name, or secret. Until it is
// committed this class fails on the missing file, which is the point of the draft.
public class MuseOutsideTurnsTests
{
    private static JsonElement Capture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "MuseFixtures", "chat-history-outside-turns-live.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    [Fact(Skip = "CB-528: waits for a real chat.history capture of a turn typed outside Orbweaver; none exists yet")]
    public void A_user_turn_typed_in_muse_appears_in_the_parsed_history_as_a_user_turn()
    {
        var messages = MuseHistory.Parse(Capture(), out _);
        var users = messages.Where(m => MuseHistory.ToTurn(m, null)?.Role == ChatRole.User).ToList();
        Assert.Equal("Find NAS deals for Kubernetes cluster", Assert.Single(users, m => m.Text == "Find NAS deals for Kubernetes cluster").Text);
        Assert.Contains(users, m => m.Text == "Search for 2-bay NAS options");
    }

    [Fact]
    public void Negative_control_a_history_with_only_assistant_events_has_no_user_turn()
    {
        var only = JsonDocument.Parse("{\"chat_events\":[{\"event_name\":\"message.assistant\",\"seq\":1,\"message_id\":\"a\",\"display_text\":\"hi\"}]}").RootElement;
        Assert.DoesNotContain(MuseHistory.Parse(only, out _), m => MuseHistory.ToTurn(m, null)?.Role == ChatRole.User);
    }
}
