using System;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // Answering a dialog or AskUserQuestion form on a pane: the one procedure
    // the mirror server (for a peer's panel) and LocalCliChatSession (for this
    // machine's own) both run, so the rules below cannot drift between them
    // (CB-307 addendum item 3). Each rule is pinned to QA's real captures of
    // every form state (item3/ fixtures).
    //
    // The screen is read first and again after every step, and nothing is
    // pressed unless the dialog there is still the one the answer was chosen
    // from (same fingerprint):
    //
    //  - an option's digit. On a single-select question it selects and moves
    //    on; on a multi-select one it toggles a box and stays.
    //  - "commit" (MirrorProtocol.ActionCommit), a multi-select question only:
    //    Right, which moves on with the ticks kept — the way QA saw work.
    //    Enter on the unnumbered Submit row was never tried, so it is not used.
    //  - free text, the "Type something" option with text. That row is the
    //    field itself: the cursor is moved onto it and seen there, the text is
    //    typed and seen in the row, and only then is Enter pressed.
    //
    // **Enter on an empty "Type something" declines the whole form** (capture
    // 03), and a digit on it on a single-select question selects it empty,
    // which is the same thing. So that option is never pressed by its digit
    // as an answer, never with empty, whitespace-only or multi-line text, and Enter goes
    // only after the typed text has been read back off the row. Free text on a
    // multi-select question is refused: typing into its "[ ] Type something"
    // row was not captured.
    //
    // CB-327 measured the digit once more, on 2.1.325, on a form taller than
    // its pane: it moved the cursor onto the row and opened the field, and the
    // form was not answered until text and Enter followed. That is the one
    // case it is pressed — to reach the field when the cursor's row scrolled
    // away and arrows cannot be counted — and only with usable text in hand,
    // with the read-back required before typing. Whether a digit on an empty
    // row declines the form on a pane that fits it was not re-measured.
    //
    // Returns null when the answer was given, otherwise a MirrorProtocol error
    // code; on every refusal nothing more was pressed than the code says.
    internal static class FormAnswer
    {
        internal static async Task<string?> AnswerAsync(
            SessionStatus status,
            Func<SessionStatus, Task<string?>> capture,
            Func<SessionStatus, string, Task<bool>> press,
            Func<SessionStatus, string, Task<bool>>? typeLiteral,
            string fingerprint, string? key, string? action, string? text,
            Action<string>? diagnose = null, Action<string, string?>? refused = null, TeammateScreen.Seams? teammates = null)
        {
            var (prompt, screen) = await ReadWithScreenAsync(capture, status).ConfigureAwait(false);

            if (prompt is null) return MirrorProtocol.ErrNoPrompt;
            if (prompt.Fingerprint != fingerprint) return MirrorProtocol.ErrPromptChanged;

            if (action == MirrorProtocol.ActionCommit)
            {
                if (!prompt.MultiSelect || !prompt.HasSubmitRow) return MirrorProtocol.ErrBadKey;
                if (await PressAsync(press, status, "Right").ConfigureAwait(false) is { } failed) return failed;
                // CB-557: on 2.1.346 a form with one question has no tab to move on to, so Right only moves the
                // cursor onto the Submit row (measured, Captures/cb557 b-multi-tab1-oncommit); Enter there submits.
                // A form with several questions still moves on with Right. Enter is pressed only when the screen
                // read back is the same form with the cursor on that row, and refused otherwise.
                if (prompt.Tabs is { Count: > 1 }) return null;
                var (now, nowScreen) = await ReadWithScreenAsync(capture, status).ConfigureAwait(false);
                if (now is null || now.Fingerprint != prompt.Fingerprint) return null;
                return CursorOnCommitRow(nowScreen)
                    ? await PressAsync(press, status, "Enter").ConfigureAwait(false)
                    : MirrorProtocol.ErrTypeFailed;
            }

            if (action is not null) return MirrorProtocol.ErrBadKey;

            if (key is not null && key == prompt.FreeTextKey)
                return await FreeTextAsync(capture, press, typeLiteral, status, prompt, text, diagnose).ConfigureAwait(false);

            if (text is not null || prompt.Options.All(o => o.Key != key)) return MirrorProtocol.ErrBadKey;

            // CB-568: a teammate's dialog on the screen, with no request to hold it to (TeammateScreen).
            if (TeammateScreen.Refusal(screen, status.SessionId, prompt.Options.First(o => o.Key == key).Label, teammates) is { } no)
            {
                refused?.Invoke(no.Why, no.Teammate);
                return MirrorProtocol.ErrTypeFailed;
            }

            return await PressAsync(press, status, key!).ConfigureAwait(false);
        }

        // CB-560: the same answer, for a request the hook reported. Nothing is read off a
        // screen and no key is pressed: the store holds the form, checks the step, and
        // writes the verdict. This only turns the caller's choice (the shapes the mirror
        // frame and the panel's click already have) into an AskAnswer, refusing here what
        // FreeTextAsync above refuses on a screen, and returns the same codes.
        internal static async Task<string?> AnswerAskAsync(
            IAskRequests ask, AskRequest request, string stepHash, string? key, string? action, string? text,
            SessionStatus? status = null, AskKeyAnswer.Seams? keySeams = null, Action<string>? onWhy = null)
        {
            // CB-585: Dismiss answers nothing. It only ends the request, whatever its step, so a card that
            // nothing else can clear is never stuck. Withdraw leaves a request whose verdict is being written
            // to its answer.
            if (key == AskFormView.DismissKey && action is null && text is null)
            {
                try { ask.Withdraw(request.Id); }
                catch (Exception) { return MirrorProtocol.ErrTypeFailed; }
                return null;
            }
            AskAnswer answer;
            if (action == MirrorProtocol.ActionCommit) answer = new AskAnswer(Commit: true);
            else if (action is not null || key is null) return MirrorProtocol.ErrBadKey;
            else if (text is null)
            {
                // The free-text row answers with text, never by its digit: that would be an empty answer.
                if (request.Form is { } form && key == form.FreeTextKey) return MirrorProtocol.ErrBadKey;
                answer = new AskAnswer(Key: key);
            }
            else if (!IsUsableFreeText(text)) return MirrorProtocol.ErrBadKey;
            else if (request.Kind == AskRequest.PermissionKind) answer = new AskAnswer(Key: key, Note: text);
            else if (request.Form is not { } typed || key != typed.FreeTextKey) return MirrorProtocol.ErrBadKey;
            else if (typed.MultiSelect) return MirrorProtocol.ErrUnsupported;
            else answer = new AskAnswer(Text: text);

            // CB-568: nobody is waiting for a verdict on a teammate's approval. Yes and No are both the dialog's
            // own keys, and a note has nowhere to go.
            if (request.KeyOnly)
                return answer.Note is not null || AskKeyAnswer.KindOf(request, answer.Key) is not { } kind ? MirrorProtocol.ErrBadKey
                    : stepHash != request.StepHash ? MirrorProtocol.ErrPromptChanged
                    : await AtTerminalAsync(ask, request, kind, status, keySeams, onWhy).ConfigureAwait(false);

            // A background subagent's approval (CB-566): its helper has gone, so Yes and No are both the dialog's
            // own keys. Anything else (a reason, a "don't ask again") is refused here, as there is no verdict.
            // Its step is checked here as a teammate's is: the store is not asked, so nothing else would.
            if (request.Detached && request.Kind == AskRequest.PermissionKind)
            {
                var chosen = answer.Note is null ? AskKeyAnswer.KindOf(request, answer.Key) : null;
                return chosen is not (OptionKinds.Approve or OptionKinds.Deny) ? MirrorProtocol.ErrBadKey
                    : stepHash != request.StepHash ? MirrorProtocol.ErrPromptChanged
                    : await AtTerminalAsync(ask, request, chosen, status, keySeams, onWhy).ConfigureAwait(false);
            }

            // An approval a hook allow cannot answer: Allow is the dialog's own Enter, pressed by AskKeyAnswer
            // after it has read the screen; a denial, with or without a note, is the ordinary verdict.
            // The store is not asked, so the step is checked here: `request` is what is open now, and the
            // person may have been looking at the one before it.
            if (request.TerminalOnly && request.Kind == AskRequest.PermissionKind && answer.Note is null && AskKeyAnswer.IsAllow(request, answer.Key))
                return stepHash != request.StepHash ? MirrorProtocol.ErrPromptChanged
                    : await AtTerminalAsync(ask, request, OptionKinds.Approve, status, keySeams, onWhy).ConfigureAwait(false);

            AskOutcome outcome;
            try { outcome = await ask.AnswerAsync(request.Id, stepHash, answer).ConfigureAwait(false); }
            catch { return MirrorProtocol.ErrTypeFailed; }

            return outcome switch
            {
                AskOutcome.Took or AskOutcome.Advanced => null,
                AskOutcome.Changed => MirrorProtocol.ErrPromptChanged,
                AskOutcome.Refused => MirrorProtocol.ErrBadKey,
                _ => MirrorProtocol.ErrTypeFailed,
            };
        }

        private static async Task<string?> AtTerminalAsync(
            IAskRequests ask, AskRequest request, string kind, SessionStatus? status, AskKeyAnswer.Seams? keySeams, Action<string>? onWhy)
        {
            var result = await AskKeyAnswer.AnswerAndWithdrawAsync(status, request, kind, ask, keySeams).ConfigureAwait(false);
            if (result.Taken) return null;
            onWhy?.Invoke(result.Why);
            return MirrorProtocol.ErrTypeFailed;
        }

        // Whether the cursor is on a multi-select form's commit row: "❯    Submit" or "❯    Next".
        internal static bool CursorOnCommitRow(string? screen) =>
            screen is not null && ChatTranscript.ScreenLines(screen)
                .Select(l => l.Trim().Trim('│', '┃', '|', '║').Trim())
                .Any(l => l.StartsWith('❯') && l.TrimStart('❯', ' ') is ChatTranscript.SubmitRowLabel or ChatTranscript.NextRowLabel);

        // Text the free-text row can take: something to say, on one line. An
        // empty or blank answer would be Enter on an empty field, which
        // declines the form; a newline would be Enter in the middle of it.
        internal static bool IsUsableFreeText(string? text) =>
            !string.IsNullOrWhiteSpace(text) && text.IndexOfAny(new[] { '\n', '\r' }) < 0;

        // Whether the row reads back as what was typed — whole, cut short with
        // an ellipsis on a narrow pane, or cut at a word boundary.
        //
        // The last is CB-406. A narrow pane (an agent team's split leaves the
        // lead 35 columns) wraps a typed answer over more rows than the parser
        // joins (ChatTranscript's MaxWrappedLines), so the row reads back as
        // the answer's opening words. That is the text on the row, and Enter
        // is pressed only after it; refusing it left the answer typed in the
        // field and unsent, and the phone's next press was typed into it.
        // A terminal wraps only between words, so the cut must land on one:
        // a shown label that stops mid-word is not this.
        internal static bool ShowsTyped(string label, string text)
        {
            var shown = label.Trim();
            var wanted = text.Trim();
            if (shown == wanted) return true;
            if (shown.EndsWith('…') && shown.Length > 1) return wanted.StartsWith(shown[..^1].TrimEnd(), StringComparison.Ordinal);
            return shown.Length > 0 && wanted.Length > shown.Length && wanted[shown.Length] == ' '
                   && wanted.StartsWith(shown, StringComparison.Ordinal);
        }

        private static async Task<MirrorProtocol.WirePrompt?> ReadAsync(
            Func<SessionStatus, Task<string?>> capture, SessionStatus status) =>
            (await ReadWithScreenAsync(capture, status).ConfigureAwait(false)).Prompt;

        private static async Task<(MirrorProtocol.WirePrompt? Prompt, string? Screen)> ReadWithScreenAsync(
            Func<SessionStatus, Task<string?>> capture, SessionStatus status)
        {
            string? screen;
            try { screen = await capture(status).ConfigureAwait(false); }
            catch { screen = null; }

            return (MirrorProtocol.PromptFromScreen(screen, AskFormTranscript.CallForSession(screen, status)), screen);
        }

        // CB-406: why a read-back refused, as numbers, never the text — so the
        // next type-failed names its cause in the log instead of being
        // reasoned about. Stage "row": the cursor did not arrive on the
        // free-text row (or the form changed under it). Stage "typed": the row
        // did not read back as the answer; shown/wanted are lengths, prefix says
        // whether what was read is the start of what was typed, rows how many
        // screen lines the row ran over.
        internal static string ReadBackDiagnosis(string stage, MirrorProtocol.WirePrompt? read, string? screen,
            string freeKey, string? wanted, bool sameForm)
        {
            var row = read?.Options.FirstOrDefault(o => o.Key == freeKey);
            var shown = row?.Label.Trim() ?? "";
            var want = wanted?.Trim() ?? "";
            return $"readback stage={stage} read={(read is null ? "none" : "form")} same-form={(sameForm ? 1 : 0)} "
                   + $"cursor={read?.CursorKey ?? "none"} free={freeKey} shown={shown.Length} wanted={want.Length} "
                   + $"prefix={(shown.Length > 0 && want.StartsWith(shown, StringComparison.Ordinal) ? 1 : 0)} rows={RowLines(screen, freeKey)}";
        }

        // How many screen lines the option numbered key runs over: its own line
        // and the indented lines under it, up to the next option, rule or blank.
        internal static int RowLines(string? screen, string key)
        {
            if (string.IsNullOrEmpty(screen)) return 0;
            var lines = screen.Replace("\r\n", "\n").Split('\n');
            var head = key + ". ";
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].TrimStart('❯', ' ').StartsWith(head, StringComparison.Ordinal)) continue;
                var n = 1;
                for (var k = i + 1; k < lines.Length; k++)
                {
                    var t = lines[k].Trim();
                    if (t.Length == 0 || ChatTranscript.IsHorizontalRule(t) || char.IsDigit(t[0]) || t[0] == '❯') break;
                    n++;
                }
                return n;
            }
            return 0;
        }

        private static async Task<string?> PressAsync(Func<SessionStatus, string, Task<bool>> press, SessionStatus status, string key)
        {
            try { return await press(status, key).ConfigureAwait(false) ? null : MirrorProtocol.ErrTypeFailed; }
            catch { return MirrorProtocol.ErrTypeFailed; }
        }

        private static async Task<string?> FreeTextAsync(
            Func<SessionStatus, Task<string?>> capture,
            Func<SessionStatus, string, Task<bool>> press,
            Func<SessionStatus, string, Task<bool>>? typeLiteral,
            SessionStatus status, MirrorProtocol.WirePrompt prompt, string? text, Action<string>? diagnose)
        {
            if (!IsUsableFreeText(text)) return MirrorProtocol.ErrBadKey;
            if (prompt.MultiSelect || typeLiteral is null) return MirrorProtocol.ErrUnsupported;

            var keys = prompt.Options.Select(o => o.Key).ToList();
            var from = prompt.CursorKey is { } c ? keys.IndexOf(c) : -1;
            var to = keys.IndexOf(prompt.FreeTextKey!);

            if (from >= 0)
            {
                for (var i = 0; i < Math.Abs(to - from); i++)
                {
                    // CB-405: the form can close between presses; an arrow then
                    // lands on the idle prompt (a team-footer row). Read again
                    // before every one and press only into the same form.
                    var (now, nowScreen) = await ReadWithScreenAsync(capture, status).ConfigureAwait(false);
                    if (now is null || now.Fingerprint != prompt.Fingerprint)
                    {
                        diagnose?.Invoke(ReadBackDiagnosis("step", now, nowScreen, prompt.FreeTextKey!, null,
                            now?.Fingerprint == prompt.Fingerprint));
                        return MirrorProtocol.ErrTypeFailed;
                    }
                    if (await PressAsync(press, status, to > from ? "Down" : "Up").ConfigureAwait(false) is { } failed)
                        return failed;
                }
            }
            // CB-327: a form taller than the pane, its cursor on a row that
            // scrolled away, so there is nothing to count arrows from. Measured on
            // 2.1.325 in a 23x30 pane (Captures/cb327 ask-freetext-*): the row's
            // digit moves the cursor onto it and opens the field, without
            // answering — the transcript had no tool_result, the typed text showed
            // in the row, and Enter answered with it. The read-back below still
            // has to see the cursor there before anything is typed.
            else if (await PressAsync(press, status, prompt.FreeTextKey!).ConfigureAwait(false) is { } failed)
                return failed;

            // On the row, and still the same form.
            var (there, thereScreen) = await ReadWithScreenAsync(capture, status).ConfigureAwait(false);
            if (there is null || there.Fingerprint != prompt.Fingerprint || there.CursorKey != prompt.FreeTextKey)
            {
                diagnose?.Invoke(ReadBackDiagnosis("row", there, thereScreen, prompt.FreeTextKey!, null,
                    there?.Fingerprint == prompt.Fingerprint));
                return MirrorProtocol.ErrTypeFailed;
            }

            bool typed;
            try { typed = await typeLiteral(status, text!).ConfigureAwait(false); }
            catch { typed = false; }
            if (!typed) return MirrorProtocol.ErrTypeFailed;

            // The row now shows the text (capture 05), and nothing else moved.
            var (filled, filledScreen) = await ReadWithScreenAsync(capture, status).ConfigureAwait(false);
            var row = filled?.Options.FirstOrDefault(o => o.Key == prompt.FreeTextKey);
            if (filled is null || row is null || filled.CursorKey != prompt.FreeTextKey || !ShowsTyped(row.Label, text!))
            {
                diagnose?.Invoke(ReadBackDiagnosis("typed", filled, filledScreen, prompt.FreeTextKey!, text, true));
                return MirrorProtocol.ErrTypeFailed;
            }

            return await PressAsync(press, status, "Enter").ConfigureAwait(false);
        }
    }
}
