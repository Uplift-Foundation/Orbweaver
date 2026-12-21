using System;
using System.Linq;

namespace Orbweaver
{
    // CB-560: how a hook-reported request (AskRequest) reaches the two readers that used
    // to get a prompt off the screen — this machine's chat panel and a peer's mirror
    // panel. Pure, so the one reading of a request is shared and the panel and the wire
    // cannot show different things for the same question.
    internal static class AskPromptView
    {
        // What the panel and the wire show: the request's own prompt, and for an approval
        // the tool and its input under the title. Some approvals are permanent actions
        // (a delete, a push), so the person is never asked to answer without seeing what
        // it is. A preview line the title already carries is not repeated.
        internal static ChatPrompt Display(AskRequest request)
        {
            var prompt = request.Prompt;
            if (request.Kind == AskRequest.PermissionKind && request.Preview.Count > 0)
            {
                var extra = request.Preview.Where(l => !string.IsNullOrWhiteSpace(l) && !prompt.Title.Contains(l, StringComparison.Ordinal)).ToList();
                if (extra.Count > 0) prompt = prompt with { Title = prompt.Title + "\n" + string.Join("\n", extra) };
            }
            // CB-585: every card that offers something can be dismissed, last. A card with no options at all is a
            // teammate-wait card (CB-568), which is rebuilt from the mailbox and ends when the teammate does: it
            // has no button on purpose, so nothing is pressed by mistake.
            if (prompt.Options.Count == 0) return prompt;
            return prompt with { Options = [.. prompt.Options, new ChatPromptOption(AskFormView.DismissKey, "Dismiss")] };
        }
    }
}
