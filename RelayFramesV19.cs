namespace Orbweaver
{
    // CB-505 (frames-v19, Orbweaver-Mobile contracts/frames-v19.json): Stop on a session and Refresh on Usage,
    // from a phone. Both are sealed, unsigned actions; this file holds what is pure about them, so the contract's
    // vectors can be replayed with no window, terminal or poll behind them.

    // `interrupt`: stop the turn in flight, as Esc does at the desk. SessionId is never empty: a missing,
    // non-string or empty one is a BadFrameRequest that carries no session id.
    internal sealed record InterruptRequest(string Ref, string SessionId) : RelayRequest(Ref);

    // `refresh_usage`: read usage now. No field beyond `t`, so there is no shape to refuse.
    internal sealed record RefreshUsageRequest(string Ref) : RelayRequest(Ref);

    // What the desk knows of the screen when it is about to press. Unreadable (the route has no reader, or the
    // capture failed) does not refuse: the session's record is the authority on `generating`, the dialog check
    // a second guard for the routes that have one (frames-v19 interrupt.screen).
    internal enum InterruptScreen { Unreadable, Other, Dialog }

    // Everything the decision depends on, and nothing else (frames-v19 desktop_rules.interrupt): the session's
    // row, its route, its record's state, the screen where there is one, and when and over what record the
    // last press went in.
    internal readonly record struct InterruptFacts(
        bool Known,
        bool PaperclipRow,
        bool DeskHosted,
        TerminalTyping.Route Route,
        string State,
        InterruptScreen Screen,
        string? DialogTitle,
        TimeSpan? SincePress,
        bool RecordChanged,
        // CB-512 (frames-v19 AMENDED): the session's transcript ends with the interrupted row, at least a second newer than
        // the record's last write (TranscriptInterrupt.Ended). Claude Code fires no hook on an interrupt, so the record can
        // still say `generating` for a turn that is over.
        bool TailInterrupted = false);

    // Null Code: press Escape. Otherwise the refusal, with the desk's own sentence for not_generating.
    internal readonly record struct InterruptVerdict(string? Code, string? Why)
    {
        internal bool Press => Code is null;
        internal static readonly InterruptVerdict Allow = new(null, null);
    }

    internal static class InterruptFrames
    {
        // caps: a phone enables Stop only for a desk that names this.
        internal const string Cap = "interrupt";

        internal const string Ok = "interrupted";
        internal const string NotGenerating = "not_generating";

        // frames-v19 limits.
        internal static readonly TimeSpan Repress = TimeSpan.FromSeconds(5);
        internal const int MaxReason = 200;

        internal const string IdleWhy = "It isn't running a turn.";
        internal const string WaitingWhy = "It is waiting on a prompt. Answer the prompt instead.";
        internal const string RepeatWhy = "It was stopped a moment ago.";
        internal const string DialogPrefix = "It is showing a dialog: ";

        // typing_failed carries the typer's own sentence; the seam has none, so this is the desk's.
        internal const string PressRefusedWhy = "the terminal refused the key";

        internal static string DialogWhy(string? title) => RunFrames.Clean(DialogPrefix + title, MaxReason);

        // interrupt.check_order after the shape: unknown_session, untypeable, then not_generating in the four
        // cases the contract numbers (idle, waiting, a dialog on screen, a second press with nothing changed).
        // typing_failed is the press's own outcome and is not decided here.
        //
        // untypeable is asked before the state, so what a session answers never changes with what it is doing;
        // an idle or waiting session is refused before its screen is looked at, which is why the handler can
        // call this with Screen = Unreadable first and never capture a pane it will not press into.
        internal static InterruptVerdict Decide(InterruptFacts f)
        {
            if (!f.Known) return new(RelayReplies.UnknownSession, null);
            if (f.PaperclipRow || f.DeskHosted || !TerminalPress.Silent(f.Route)) return new(RelayReplies.Untypeable, null);

            var state = RelayRoster.MapState(f.State);
            if (state == RelayRoster.Waiting) return new(NotGenerating, WaitingWhy);
            if (state != RelayRoster.Generating) return new(NotGenerating, IdleWhy);

            // The record says generating but the transcript says the turn was interrupted: an Escape now would land on an
            // idle prompt, where Claude Code opens its rewind list. The idle case, with the idle sentence, before the
            // dialog and repeat rules, on every route and for any interrupt, not only a repeat.
            if (f.TailInterrupted) return new(NotGenerating, IdleWhy);

            if (f.Screen == InterruptScreen.Dialog) return new(NotGenerating, DialogWhy(f.DialogTitle));

            // A second Escape that lands after the turn has stopped is not an interrupt: at an idle Claude Code
            // prompt it opens the rewind list. The window is repress_seconds, a press exactly that old is free,
            // and a record that moved since (a new turn) lifts it.
            if (f.SincePress is { } since && since < Repress && !f.RecordChanged) return new(NotGenerating, RepeatWhy);

            return InterruptVerdict.Allow;
        }

        // The screen the desk read, as the decision sees it. Null: it could not be read.
        internal static (InterruptScreen Screen, string? Title) Read(string? screen)
        {
            if (screen is null) return (InterruptScreen.Unreadable, null);
            var (reading, _) = PaneScreen.Read(screen);
            if (reading != PaneReading.Dialog) return (InterruptScreen.Other, null);
            // The dialog's title as `not_at_prompt` gives it, and no other part of the screen.
            return (InterruptScreen.Dialog, ChatTranscript.ParseDialog(screen)?.Title ?? "");
        }
    }

    internal static class RefreshFrames
    {
        // caps: a phone asks this desk to refresh only if it names this.
        internal const string Cap = "usage_refresh";

        internal const string Ok = "refreshing";

        // frames-v19 limits.
        internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        internal const string OffWhy = "Usage is switched off on this desk.";
    }

    // frames-v19 refresh_usage.rules: one ACCEPTED request per phone per 30 s. A refused request does not move
    // the window, so a phone that keeps asking is accepted again 30 s after the last one that was. Per phone,
    // because one read starts a process per account and takes seconds. Not thread-safe by itself: RelayRemote
    // holds it under its own lock.
    internal sealed class RefreshRateLimiter
    {
        private readonly Dictionary<string, DateTimeOffset> _lastAccepted = new(StringComparer.Ordinal);

        internal bool Allows(string phoneId, DateTimeOffset now) =>
            !_lastAccepted.TryGetValue(phoneId, out var last) || now - last >= RefreshFrames.Interval;

        internal void Accepted(string phoneId, DateTimeOffset now) => _lastAccepted[phoneId] = now;
    }
}
