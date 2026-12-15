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
        // A stand-in that only knows one gives that one.
        IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => OpenFor(sessionId) is { } r ? new[] { r } : Array.Empty<AskRequest>();

        // The request was answered somewhere the store cannot see (a key pressed at the terminal): close it
        // and tell its helper it is withdrawn, so nothing keeps asking. A stand-in that has nothing to close does nothing.
        void Withdraw(string requestId) { }

        // Re-read whatever the store reads (the real one rescans its folder), so what is asked
        // next reflects the moment it is asked and not the last time something was heard.
        void Refresh() { }

        // Same as asking with no start time: always false (see above).
        bool Answers(string sessionId) => false;

        // Session id: a request opened, moved a step, or closed.
        event Action<string>? Changed;

        // Binds the answer to one request and the step it was drawn for. See
        // AskOutcome for what comes back.
        Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer);

        // The caller answered an always-ask approval at the terminal itself (AskKeyAnswer) and saw the
        // dialog go: end the request with a `withdrawn` verdict so the helper exits. False when the
        // request is no longer open or already has a verdict (nothing is written over it).
        bool Withdraw(string requestId) => false;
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
        internal System.Text.Json.JsonElement? ToolInput { get; init; }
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
