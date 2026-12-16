using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-560: the shapes questions and approvals take when they arrive through
    // Claude Code's PermissionRequest hook instead of being read off the
    // terminal screen. docs/cb-560-plan.md section 1 is the contract; the
    // desktop panel, the peer panel and the phone all see a request only
    // through IAskRequests, so none of them knows whether it came from a file
    // the helper wrote or from a test.
    internal interface IAskRequests
    {
        // The oldest open request for the session, at its current step, or null.
        AskRequest? OpenFor(string sessionId);

        // seen/<session_id> was touched after the session's process started: the session
        // has the hook loaded now, so a missing request means "nothing is asking", not
        // "the hook may be absent". A marker left by an earlier run of the same session id
        // (a session resumed without the hook) does not count. A caller that cannot name
        // the process start gets false, so that session is never typed into blind.
        // False by default so a stand-in that knows nothing about hooks never claims one.
        bool Answers(string sessionId, DateTimeOffset processStart) => false;

        // Every open request for the session, oldest first. OpenFor is the first of these.
        IReadOnlyList<AskRequest> AllOpenFor(string sessionId);

        // The request was answered somewhere the store cannot see (a key pressed at the terminal): close it
        // and tell its helper it is withdrawn, so nothing keeps asking.
        void Withdraw(string requestId);

        // Re-read whatever the store reads (the real one rescans its folder), so what is asked
        // next reflects the moment it is asked and not the last time something was heard.
        void Refresh();

        // The store let a request for this session go on read (a plan, a subagent's, one it will not
        // show) within the last few seconds: its dialog may be on the terminal before anything else
        // says so, so nothing is typed meanwhile. Never opens a card and never raises Changed.
        bool JustLetGo(string sessionId);

        // CB-568: the last two questions before a key is pressed for a teammate's request. Both are read from a
        // transcript at the moment they are asked, and false means "not seen to be so": no key then. False by
        // default, so a store that cannot look never lets one through.
        //
        // The teammate's own transcript holds this tool call and no result for it.
        bool StillAsked(string requestId) => false;

        // The lead's own transcript does not end in a call of its own without a result, so a dialog in its pane
        // that names nobody is not the lead's.
        bool LeadHasNoOpenCall(string requestId) => false;

        // The teammate that asked is not running any more. Its dialog stays up and holds the lead, so the card
        // does too: No clears it, and a Yes could start nothing. False when that is not known.
        bool TeammateStopped(string requestId) => false;

        // Session id: a request opened, moved a step, or closed.
        event Action<string>? Changed;

        // Binds the answer to one request and the step it was drawn for. See
        // AskOutcome for what comes back.
        Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer);
    }

    // Kind is "question" or "permission". Form is non-null for a question and
    // has the shape AskFormTranscript.ReadForm gives off the screen, option keys
    // "1".."n". Preview is the tool's input as lines a person can read before
    // approving, because some of these are permanent actions.
    internal sealed record AskRequest(string Id, string SessionId, string Tool, string Kind,
        AskForm? Form, ChatPrompt Prompt, IReadOnlyList<string> Preview, string StepHash, string? Plan)
    {
        internal const string QuestionKind = "question", PermissionKind = "permission";

        // An approval a hook allow cannot answer (an always-ask MCP tool): Allow is only ever a key
        // press at the terminal, through AskKeyAnswer. McpServer is the MCP server's name, and
        // ToolInput the payload's own input, the one thing a dialog's field rows are compared to.
        internal bool TerminalOnly { get; init; }
        internal string? McpServer { get; init; }
        // CB-566: a background subagent's approval. Its helper has already exited (the terminal's own dialog
        // is never held), so no verdict can reach Claude Code: Yes and No are both key presses at the terminal.
        internal bool Detached { get; init; }
        internal System.Text.Json.JsonElement? ToolInput { get; init; }

        // CB-568: the agent-team teammate this is for, whose dialog Claude Code draws in the lead's
        // pane. SessionId is then the lead's. Null for the session's own request.
        internal string? Teammate { get; init; }

        // CB-568: Yes AND No are the dialog's own keys, because no hook is waiting for a verdict.
        // Always TerminalOnly as well, so a caller that knows only that one never writes an allow.
        internal bool KeyOnly { get; init; }

        // CB-568: which tool call this is, to see in the teammate's transcript that it ended. Never shown.
        internal string? ToolUseId { get; init; }

        // When it was asked: what puts requests from two sources in one order.
        internal DateTimeOffset AskedAt { get; init; }
    }

    // Exactly one of: Key (an option), Keys (a multi-select's whole selection),
    // Commit, Text (typed into FreeTextKey), or Key + Note (deny with a reason).
    internal sealed record AskAnswer(string? Key = null, IReadOnlyList<string>? Keys = null,
        bool Commit = false, string? Text = null, string? Note = null);

    // Took: verdict written and the helper acknowledged within 2 s. Advanced: a
    // multi-question form moved to its next question, nothing written yet.
    // Changed: the step hash is not the current step, or the request is gone.
    // NoEffect: verdict written, no acknowledgement. Refused: not an option of
    // this step.
    internal enum AskOutcome { Took, Advanced, Changed, NoEffect, Refused }
}
