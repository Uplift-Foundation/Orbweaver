using Orbweaver;

namespace Orbweaver.UnitTests;

// CB-560 slice C: requests as the hook-fed store hands them out, built the way the
// plan's section 1 describes (option keys "1".."n"; approvals have no cursor).
internal static class AskSliceCFixtures
{
    internal static AskRequest Question(string id = "r1", string session = "s1", string step = "h1", bool multi = false,
        string title = "Which colour?")
    {
        var options = new List<ChatPromptOption>
        {
            new("1", "Red"), new("2", "Blue"), new("3", "Type something.", FreeText: !multi),
        };
        var prompt = new ChatPrompt(title, options);
        var form = new AskForm(prompt, Array.Empty<AskTab>(), -1, multi ? null : "3", null, MultiSelect: multi,
            HasSubmitRow: multi);
        return new AskRequest(id, session, "AskUserQuestion", AskRequest.QuestionKind, form, prompt,
            Array.Empty<string>(), step, null);
    }

    internal static AskRequest Approval(string id = "r1", string session = "s1", string step = "h1",
        IReadOnlyList<string>? preview = null, string? plan = null, string title = "Bash")
    {
        var prompt = new ChatPrompt(title, new List<ChatPromptOption>
        {
            new("1", "Yes"), new("2", "No"), new("3", "No, and tell Claude what to do differently", FreeText: true),
        });
        return new AskRequest(id, session, "Bash", AskRequest.PermissionKind, null, prompt,
            preview ?? new[] { "rm -rf build" }, step, plan);
    }
}
