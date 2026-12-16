using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-568: a key for a dialog read off the lead's screen, where no request holds it to anything. The store's
    // path checks a teammate's approval against its request: the one dialog that is this request's, the teammate
    // still running, the card in front. A dialog answered off the screen had none of that, and the store has no
    // card whenever it closed one the screen still shows, has not opened one yet, missed the mailbox line, or the
    // app was restarted. QA on the mini answered a killed teammate's Yes that way from a linked machine, and the
    // lead wrote `success` into the dead teammate's mailbox.
    //
    // So every screen path (the panel, the phone, a peer) asks here before a Yes of any kind. A dialog whose
    // heading names an agent is refused when the store has a card for this lead (answer that one), when the name
    // cannot be read, when two of the lead's teammates could be it, or when that teammate is seen stopped. A dialog
    // whose heading is not on screen is refused for a lead of a live team, since nothing says whose it is. Anything
    // else goes as it always did, so a request the store has not heard of yet can still be answered.
    //
    // Only a Yes is asked about ("Yes", "Yes, and …"): a No refuses, and refusing a dead teammate's request is the
    // way to clear it. A question form's options are its own words and are not approvals, so they are not asked.
    internal static class TeammateScreen
    {
        // RequestOpen: whether the store has a card for this lead. Members: the names in the live team this
        // session leads, null when it leads none. Stopped: whether that member of that lead's team is seen stopped
        // (its session's process gone or its status file removed); false when no session is known for it.
        internal sealed record Seams(
            Func<string, bool> RequestOpen,
            Func<string, IReadOnlyList<string>?> Members,
            Func<string, string, bool> Stopped);

        // Wired by TeammateSessions.Start. Unset, nothing is refused: the app before the store existed.
        internal static Seams? Shared { get; set; }

        // Null when the key may go; otherwise the AskKeyAnswer reason and the teammate it names, if any.
        internal static (string Why, string? Teammate)? Refusal(string? screen, string leadSessionId, string? label, Seams? seams = null)
        {
            seams ??= Shared;
            if (seams is null || screen is null || !IsYes(label)) return null;

            var (teammate, name) = TeammateDialog.Whose(screen);
            if (teammate == false) return null;
            var members = seams.Members(leadSessionId);
            // A heading cut off says nothing of whose it is. Only an approval is held to that: a question form's own
            // option may happen to be called Yes. This refuses the lead's own tall approval too, on purpose (ruled
            // for CB-568): from the screen it cannot be told from a teammate's, its No still works, and the lead's own
            // are normally answered through the hook's card rather than off the screen.
            if (teammate is null) return members is null || !AsksApproval(screen) ? null : (AskKeyAnswer.Unreadable, null);

            if (seams.RequestOpen(leadSessionId)) return (AskKeyAnswer.NotOnlyRequest, name);
            if (name is null) return (AskKeyAnswer.Unreadable, null);
            if (members is not null && members.Count(m => Could(name, m)) > 1) return (AskKeyAnswer.NotOnlyRequest, name);
            return seams.Stopped(leadSessionId, name) ? (AskKeyAnswer.HasStopped, name) : null;
        }

        // An approval of any kind: "Yes", "Yes, and don't ask again …", "Yes, and switch to auto mode".
        internal static bool IsYes(string? label) => label?.TrimStart().StartsWith("Yes", StringComparison.Ordinal) == true;

        // An approval's question, as every one of them is drawn: "Do you want to proceed?", "… make this edit to …".
        private static bool AsksApproval(string screen) =>
            ChatTranscript.ScreenLines(screen).Any(l => l.StartsWith(" Do you want to", StringComparison.Ordinal));

        // A name the CLI cut short with an ellipsis could be any member it is the start of.
        private static bool Could(string shown, string member) =>
            shown == member || (shown.EndsWith('…') && member.StartsWith(shown[..^1], StringComparison.Ordinal));
    }
}
