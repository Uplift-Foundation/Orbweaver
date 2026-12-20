namespace Orbweaver
{
    // CB-359: Claude Code draws the approval for an MCP tool with unnumbered options,
    // "Do you want to proceed?" over `❯ No` / `Yes` (the selector rests on No), under a
    // `─` rule and over "Esc to cancel · Tab to amend". It has no digit to press, so
    // ParseDialogCore cannot read it and it was shown as an overlay with only Close
    // (PR 437). It is a dialog that is answered, so it reads as one: Yes and No.
    //
    // Pure, like OverlayScreen. Accepted only when that exact question and a run of
    // unnumbered options, the selector on one of them, sit between a `─` rule above and
    // the Esc-to-cancel footer, with no input box below the footer (prose that quotes
    // the dialog has one). No is Escape, the footer's own cancel. Yes is the keys that
    // move the selector onto it and Enter, never a bare Enter: with the selector on No
    // that would refuse, and one that lands short must refuse rather than approve.
    internal static class ConfirmDialog
    {
        internal const string Question = "Do you want to proceed?", CancelFooter = "Esc to cancel";
        internal const string NoKey = "Escape";

        internal sealed record Read(IReadOnlyList<string> Preview, ChatPrompt Prompt);

        internal static Read? Of(string? screen)
        {
            if (string.IsNullOrEmpty(screen)) return null;
            if (ChatTranscript.ParseDialogCore(screen, out _, out _) is not null) return null;
            var lines = ChatTranscript.ScreenLines(screen);

            var footer = -1;
            for (var i = lines.Length - 1; i >= 0 && footer < 0; i--)
                if (lines[i].Trim().Split(" · ").Any(s => s.Trim() == CancelFooter)) footer = i;
            if (footer < 0) return null;
            for (var i = footer + 1; i < lines.Length; i++)
                if (ChatTranscript.IsHorizontalRule(lines[i].Trim())) return null;

            var q = -1;
            for (var i = footer - 1; i >= 0 && q < 0; i--)
                if (lines[i].Trim() == Question) q = i;
            if (q < 0) return null;

            var rows = lines.Skip(q + 1).Take(footer - q - 1).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (rows.Count != 2 || rows.Any(r => ChatTranscript.OptionLine.IsMatch(r))) return null;
            var labels = rows.Select(r => r.TrimStart('❯').Trim()).ToList();
            var cursor = rows.FindIndex(r => r.StartsWith('❯'));
            var yes = labels.IndexOf("Yes");
            if (cursor < 0 || yes < 0 || labels.IndexOf("No") < 0 || rows.Count(r => r.StartsWith('❯')) != 1) return null;

            var rule = -1;
            for (var i = q - 1; i >= 0 && rule < 0; i--)
                if (ChatTranscript.IsHorizontalRule(lines[i].Trim())) rule = i;
            if (rule < 0) return null;

            var preview = lines.Skip(rule + 1).Take(q - rule).Select(l => l.Trim())
                .Where(l => l.Any(char.IsLetterOrDigit)).ToList();
            var yesKey = string.Join(',', Enumerable.Repeat(yes > cursor ? "Down" : "Up", Math.Abs(yes - cursor)).Append("Enter"));
            var options = labels.Select(l => new ChatPromptOption(l == "Yes" ? yesKey : NoKey, l)).ToList();
            return new Read(preview, new ChatPrompt(Question, options));
        }
    }
}
