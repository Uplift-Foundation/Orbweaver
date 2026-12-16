using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // What the pipeline hands to the relay. RelayClient implements it by
    // dispatching into RelayLink; a test implements it with a list.
    internal interface IPromptSender
    {
        // True when a frame was produced for at least one phone; false while
        // the relay is down (RelayLink sends nothing unwelcomed), which is
        // which the pipeline only logs: ResendPendingAsync sends every pending
        // prompt again on each welcome regardless.
        bool Prompt(string requestId, string sessionId, string prompt, string? pushPlaintext);
        // pushPlaintext: the sealed resolve's plaintext (PromptFrames.ResolvedPush),
        // which the phone's notification extension uses to replace the amber
        // with a quiet "Answered at the desk" alert.
        void Resolved(string requestId, string sessionId, string by, string? pushPlaintext);
        void Refusal(string phoneId, string requestId, string sessionId, string code);
        // CB-565: a refusal that also says why in words, for a refused always-ask Yes ("answer it at the
        // terminal"). A sender with no place for the sentence sends the plain refusal.
        void RefusalWhy(string phoneId, string requestId, string sessionId, string code, string why) =>
            Refusal(phoneId, requestId, sessionId, code);
        // CB-401: one prompt, to one phone, with no push — the replay for a
        // phone that came online (or resynced) after the prompt was minted.
        // True when a frame was produced.
        bool PromptTo(string phoneId, string requestId, string sessionId, string prompt);
        // CB-321 addendum 2: the persona this session's amber speaks as (its
        // roster row's), or null. A sender that knows no roster names none.
        PushPersona? PersonaFor(string sessionId) => null;

        // CB-400: a prompt that goes to phones as a pending prompt only, with no
        // push class (so no notification), and the resolve that closes it, also
        // quiet. The defaults fall back to the alerting calls with no sealed push,
        // so a sender that predates them still compiles; RelayClient overrides both.
        bool PromptQuiet(string requestId, string sessionId, string prompt) => Prompt(requestId, sessionId, prompt, null);
        void ResolvedQuiet(string requestId, string sessionId, string by) => Resolved(requestId, sessionId, by, null);
    }

    // CB-315 surface B, the desktop half of the amber loop:
    //   scan → a session waiting on a dialog → capture → PromptFingerprint →
    //   prompt (push amber, with e) to every phone;
    //   answer → AnswerGate's eight rules → mark answered, press once,
    //   recapture → resolved to every phone, or a sealed refusal to the one
    //   that answered;
    //   a dialog answered at the desk, replaced, or whose session went away →
    //   resolved by desk / gone.
    // Every outside effect is a seam (capture, press, type, clock, delay, log,
    // sender), so the whole loop runs in a unit test against a fake pane, and
    // desktop-only against a real tmux pane QA owns.
    //
    // One answer at a time, through _gate, for the whole pipeline: the gate's
    // rule 2 relies on Answered being set before a second answer is decided,
    // and an answer that awaited its capture while another was being decided
    // could otherwise press the same dialog twice.
    internal sealed class PromptPipeline
    {
        internal sealed record Seams(
            Func<SessionStatus, Task<string?>> Capture,
            Func<SessionStatus, string, Task<bool>> PressKey,
            Func<SessionStatus, string, Task<bool>> TypeLiteral,
            Func<DateTimeOffset> Now,
            Func<TimeSpan, Task> Delay,
            Action<string> Log,
            // Whether PressKey can reach this session. A screen the app can
            // read but not press goes out "Open on desk" rather than as a prompt
            // whose every answer would end in press-no-effect. Null: always.
            Func<SessionStatus, bool>? CanPress = null,
            // The press together with the screen it landed on. Null: capture,
            // then press, as two steps (tests mostly; production passes
            // TerminalFocuser.CaptureAndPress, a single invocation on tmux).
            Func<SessionStatus, string, Func<string?, bool>, Task<(bool Pressed, string? Before)>>? CaptureAndPress = null,
            // CB-560: the questions and approvals the Claude Code hook reported. A session
            // with one open is minted and answered through this, with no capture and no key.
            // Null, or a session with nothing open: today's path, unchanged.
            IAskRequests? Asks = null,
            // CB-560: the key press for an always-ask approval's Allow (AskKeyAnswer); null where none
            // is wired, and then such an Allow is refused rather than guessed.
            AskKeyAnswer.Seams? AskKeys = null);

        // What one press did. Took: the key went into the approved dialog and
        // the dialog went away. NoEffect: the key failed or the dialog is still
        // up. LandedElsewhere: the screen the key went into was NOT the
        // approved dialog — the residual check-to-press window was hit — so
        // nobody may claim the phone answered it.
        // Changed: the last look before the key showed another screen, so the
        // key was never sent — rule 6 again, one step later.
        internal enum PressOutcome { Took, NoEffect, LandedElsewhere, Changed }

        // How long after a press the recapture keeps looking for the dialog to
        // go away before calling the press NoEffect, and how long a tell waits
        // for the dialog to clear before typing (plan §4: ≤ 4 s).
        internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);

        // How often that recapture looks. It used to wait the whole SettleDelay
        // and look once, so every answer cost ~500 ms between the press and the
        // resolve even when the dialog was gone in a frame (gate (b): press to
        // resolved measured 548 ms on a Mac, 516 ms on Windows). Now it looks
        // every SettlePoll and resolves on the first look that shows the dialog
        // gone; SettleDelay is only the patience before NoEffect.
        internal static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(75);

        // The settle check (lead's fix for QA's blank-gap rule-6 press): the
        // gate's fresh capture, then this long, then a second capture, and the
        // key only if both still are the approved dialog. A dialog being torn
        // down, respawned or redrawn rarely reads as itself twice 150 ms apart.
        internal static readonly TimeSpan SettleCheck = TimeSpan.FromMilliseconds(150);
        internal static readonly TimeSpan TellClearLimit = TimeSpan.FromSeconds(4);
        internal static readonly TimeSpan TellPoll = TimeSpan.FromMilliseconds(250);

        private sealed class Live
        {
            internal required PendingPrompt Pending;
            internal required SessionStatus Status;
            internal required string Prompt;
            internal required string? Push;
            internal required string Label;
            // CB-400: an overlay is a screen someone opened on purpose at the desk, so
            // it never buzzes a phone, going out and resolving with no push.
            internal bool Quiet;
            // CB-568: what a screen-read card was read from, so a teammate's request heard later can be told
            // apart from another dialog. Null on a card the store made, and on a quiet one: that never buzzed,
            // so the request's card that replaces it must.
            internal string? Screen;
        }

        private readonly Seams _seams;
        private readonly IPromptSender _send;
        private readonly string _machine;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, Live> _live = new(StringComparer.Ordinal);   // by session id
        private readonly NonceWindow _nonces = new();

        // CB-316: one nonce table per phone across answers and launches
        // (frames-v4 launch.fields), so RelayRemote checks launches against it.
        internal NonceWindow Nonces => _nonces;

        internal PromptPipeline(Seams seams, IPromptSender send, string machine)
        {
            _seams = seams;
            _send = send;
            _machine = machine;
            // A request opening, moving a step or closing is minted, replaced or settled at
            // once, not at the next scan.
            if (seams.Asks is { } asks) asks.Changed += sid => _ = OnAskChangedAsync(sid);
        }

        internal int PendingCount => _live.Count;

        internal PendingPrompt? PendingFor(string sessionId) => _live.TryGetValue(sessionId, out var l) ? l.Pending : null;

        // CB-323: what the activity frame's oldest amber says about a session's
        // minted prompt — request id, tool and command line. Read by RelayLink
        // under the client's lock on another thread than the one minting, so it
        // is a copy kept under its own lock rather than a look into _live.
        private readonly object _activityGate = new();
        private readonly Dictionary<string, ActivityPrompt> _activity = new(StringComparer.Ordinal);

        internal ActivityPrompt? ActivityFor(string sessionId)
        {
            lock (_activityGate) return _activity.GetValueOrDefault(sessionId);
        }

        private void Drop(string sid)
        {
            _live.Remove(sid);
            lock (_activityGate) _activity.Remove(sid);
        }

        // ---- the watcher ------------------------------------------------------

        // A scan that arrives while the previous one is still capturing is
        // dropped rather than queued: the next scan carries the same news, and
        // a queue of captures behind a slow pane would only grow.
        private int _scanning;

        // Counts presses decided, so an answer can tell a press it raced from
        // one it came after (PendingPrompt.LastPress).
        private long _pressSeq;

        // CB-508: the last reason a waiting session was passed over, so each reason is one line, not one per scan.
        // Words are fixed; never any content of the screen. Touched only under _gate (scan-busy is not per session).
        private readonly Dictionary<string, string> _skipped = new(StringComparer.Ordinal);

        private void SaySkipped(string sid, string reason)
        {
            lock (_skipped)
            {
                if (_skipped.TryGetValue(sid, out var last) && last == reason) return;
                _skipped[sid] = reason;
            }
            _seams.Log($"no-prompt {(sid.Length > 8 ? sid[..8] : sid)} {reason}");
        }

        internal async Task OnScannedAsync(IReadOnlyList<(string SessionId, SessionStatus Status)> snapshot)
        {
            if (Interlocked.Exchange(ref _scanning, 1) == 1)
            {
                SaySkipped("-", "scan-busy");
                return;
            }
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var present = snapshot.ToDictionary(s => s.SessionId, s => s.Status, StringComparer.Ordinal);
                _present = present;
                foreach (var (sid, live) in _live.ToList())
                {
                    if (!present.TryGetValue(sid, out var status)) Settle(sid, live, "gone");
                    // A prompt minted from a hook request is over when its request is, not when
                    // the session stops saying waiting: a subagent can ask while it says idle.
                    else if (live.Pending.AskId is null && status.State != "waiting") Settle(sid, live, "desk");
                }

                foreach (var (sid, status) in snapshot)
                {
                    if (ReconcileAsk(sid, status)) continue;
                    if (status.State != "waiting") { lock (_skipped) _skipped.Remove(sid); continue; }
                    if (!status.IsLocalCli) { SaySkipped(sid, "not-local-cli"); continue; }
                    var screen = await _seams.Capture(status).ConfigureAwait(false);
                    var (ask, askWhy) = AskFormTranscript.CallForSessionWhy(screen, status);
                    var fp = PromptFingerprint.Of(screen, ask);
                    _live.TryGetValue(sid, out var live);
                    if (live is not null)
                    {
                        live.Status = status;
                        // CB-400: a quiet prompt has no push carrying a copy and expires
                        // after 30 minutes, so an overlay that is still up when its prompt
                        // expires is settled and minted again, reaching the phones with a
                        // fresh id and lifetime. An expired permission prompt or question
                        // whose screen stands keeps its id, as before.
                        var expiredQuiet = live.Quiet && _seams.Now().ToUnixTimeSeconds() >= live.Pending.ExpiresAt;
                        if (fp?.Hash == live.Pending.ScreenHash && !expiredQuiet) continue;
                        // Another dialog in its place: the old request is gone
                        // (plan's wording) — nobody here can say who answered
                        // it, or whether anyone did. No dialog while the hook
                        // still says waiting: answered at the desk.
                        Settle(sid, live, fp is null ? "desk" : "gone");
                    }
                    if (fp is null || screen is null)
                    {
                        // CB-508: a waiting session that minted nothing said why, once per reason
                        // (this runs every few seconds, and a headless desk never logged it at all).
                        SaySkipped(sid, screen is null ? $"no-screen pane={(string.IsNullOrEmpty(status.TmuxPane) ? "none" : "set")}" : $"no-dialog {askWhy}");
                        continue;
                    }
                    // A form whose free-text field holds typed text is not one a
                    // phone may press on: every digit would be typed into the
                    // field (CB-406, the "1" at 21:49:12). Nothing is minted until
                    // the desk sends or clears it; the prompt it replaced was
                    // settled gone just above.
                    var form = AskFormTranscript.ReadForm(screen, ask);
                    if (form is not null && ChatTranscript.IsEditingFreeText(form)) { SaySkipped(sid, "editing-free-text"); continue; }
                    lock (_skipped) _skipped.Remove(sid);
                    // An AskUserQuestion form goes to the phone as a question
                    // (CB-323): CB-315 sent none, so the phone saw the session
                    // waiting with nothing to answer, and froze on it.
                    Mint(sid, status, fp, screen, form);
                }
            }
            // Fired and forgotten by the caller, like an answer: said, not lost,
            // and the next scan runs.
            catch (Exception ex)
            {
                _seams.Log($"warning scan-failed {ex.GetType().Name}");
            }
            finally
            {
                _gate.Release();
                Volatile.Write(ref _scanning, 0);
            }
        }

        // The statuses of the latest scan, for a request that opens between scans.
        private IReadOnlyDictionary<string, SessionStatus> _present = new Dictionary<string, SessionStatus>();

        // Under _gate. Brings a session's prompt in line with its open hook request: mints it,
        // replaces it when the request moved a step or another took its place, settles it when
        // none is left. True when the session has a request open (so the screen is not read).
        private bool ReconcileAsk(string sid, SessionStatus status)
        {
            var request = _seams.Asks?.OpenFor(sid);
            _live.TryGetValue(sid, out var live);
            var reissue = false;
            if (request is null)
            {
                if (live?.Pending.AskId is not null) Settle(sid, live, "desk");
                return false;
            }
            if (live is not null)
            {
                live.Status = status;
                var expired = _seams.Now().ToUnixTimeSeconds() >= live.Pending.ExpiresAt;
                var same = live.Pending.AskId == request.Id && live.Pending.ScreenHash == request.StepHash;
                if (same && !expired) return true;
                // Another step, another request: the old card is over and a new one takes its
                // place, with its push. A screen-read prompt for the same question (the scan got
                // there first) is the same. The same request whose card ran out of time (a
                // question left overnight) is minted again with a fresh id and lifetime but with
                // no push, old card cleared quietly, so it stays answerable without pushing the
                // phone at every expiry.
                // CB-568: a teammate's dialog the scan read off the lead's pane before the store heard its
                // mailbox (the mailbox is written first, but a scan can land in between). It is one request and
                // its card has buzzed the phone once, so the store's card takes its place quietly, as a reissue
                // does. Only when that screen is this request's dialog, read as a key would read it: any other is
                // another request, and its card buzzes.
                reissue = same || Shows(live.Screen, request, status);
                if (reissue) live.Quiet = true;
                Settle(sid, live, live.Pending.AskId is null ? "gone" : "desk");
            }
            lock (_skipped) _skipped.Remove(sid);
            MintAsk(sid, status, request, quiet: reissue);
            return true;
        }

        private static bool Shows(string? screen, AskRequest request, SessionStatus status) =>
            screen is not null && TeammateAsk.Of(request) is { } ask && TeammateDialog.Read(screen, ask, status.Cwd).Shown is not null;

        // A request opened, moved a step or closed for this session.
        internal async Task OnAskChangedAsync(string sessionId)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_present.TryGetValue(sessionId, out var status)) ReconcileAsk(sessionId, status);
            }
            catch (Exception ex)
            {
                _seams.Log($"warning ask-changed-failed {ex.GetType().Name}");
            }
            finally { _gate.Release(); }
        }

        // The phone's prompt for a hook request. Nothing is captured and no key is pressed:
        // a question is its form from the store, an approval its tool and whole input, and an
        // answer goes back through the store. A session no route can press keys to is no
        // longer "Open on desk".
        private void MintAsk(string sid, SessionStatus status, AskRequest request, bool quiet = false)
        {
            var now = _seams.Now();
            var requestId = RelayLink.Ulid(now);
            var expires = now.ToUnixTimeSeconds() + PromptFrames.Lifetime;
            var cli = MirrorProtocol.CliFor(status.Source);
            var form = request.Form;
            var options = form is not null ? QuestionOptions(form) : AnswerGate.ClassifiedOptions(request);
            if (form is null && options.Count < request.Prompt.Options.Count)
                _seams.Log($"ask-option-left-out {request.Id[..Math.Min(8, request.Id.Length)]} too long for the phone to show whole");
            // A plan approval names no tool and shows its question, then the plan being approved.
            var tool = form is not null || request.Plan is not null ? "" : request.Tool;
            var preview = request.Plan is not null ? request.Prompt.Title + "\n\n" + request.Plan : string.Join("\n", request.Preview);
            var multi = form is { MultiSelect: true } && options.Count > 0;
            var text = form is { MultiSelect: false, IsReview: false, FreeTextKey: not null } && options.Count > 0;
            var prompt = PromptFrames.Prompt(requestId, sid, request.Kind, cli, tool, preview, options, request.StepHash, expires, multi, text, quiet: quiet);
            var label = string.IsNullOrWhiteSpace(status.Title) ? _machine : $"{status.Title} on {_machine}";
            var persona = _send.PersonaFor(sid);
            var push = quiet ? null : PromptFrames.FitPush(requestId, sid, label, tool, form is null ? SummaryOf(tool) : AsksAQuestion, preview, expires, options, request.StepHash, persona);
            var keys = form is null ? null : options.Select(o => o.Key).ToList();
            var live = new Live
            {
                Pending = new PendingPrompt(requestId, sid, request.Kind, request.StepHash, expires, false, keys, multi, text, false, request.Id),
                Status = status, Prompt = prompt, Push = push?.Plaintext, Label = label, Quiet = quiet,
            };
            _live[sid] = live;
            lock (_activityGate) _activity[sid] = new ActivityPrompt(requestId, tool, form is null ? AskCommand(request) : form.Prompt.Title);
            if (quiet) _send.PromptQuiet(requestId, sid, prompt);
            else _send.Prompt(requestId, sid, prompt, push?.Plaintext);
            _seams.Log($"prompt {requestId} {request.StepHash} ask{(quiet ? " quiet" : push is null ? " no-e" : "")} "
                + PushPersona.LogTagFor(persona, push is { PersonaDropped: false } && persona is not null));
        }

        // The line the activity frame shows for an approval: the first input value, which is
        // the command for Bash and the path for a file tool. It follows the tool's name, and
        // for a teammate's request the teammate's name comes before both. One with nothing to
        // answer (TeammateWaitCards) knows of no command, and its lines are not to pass for one.
        internal static string AskCommand(AskRequest request)
        {
            if (request.Prompt.Options.Count == 0) return "";
            var first = request.Teammate is null ? 1 : 2;
            if (request.Preview.Count <= first) return "";
            var line = request.Preview[first];
            var at = line.IndexOf(": ", StringComparison.Ordinal);
            return at < 0 ? line : line[(at + 2)..];
        }

        // A pending prompt is over: tell every phone, unless the phone path
        // already did (Answered — its own resolved or refusal went out).
        private void Settle(string sid, Live live, string by)
        {
            Drop(sid);
            if (live.Pending.Answered) return;
            SendResolved(live, live.Pending.RequestId, sid, by);
            _seams.Log($"resolved {live.Pending.RequestId} {by}");
        }

        // A phone's sheet is not a terminal: the caption, at most twelve lines, and a
        // last line "…" when it was cut.
        internal const int OverlayPreviewLines = 12;
        internal static string OverlayPreview(IReadOnlyList<string> caption) =>
            string.Join("\n", caption.Count <= OverlayPreviewLines ? caption : caption.Take(OverlayPreviewLines).Append("…"));

        private void SendResolved(Live live, string requestId, string sid, string by)
        {
            if (live.Quiet) _send.ResolvedQuiet(requestId, sid, by);
            else _send.Resolved(requestId, sid, by, PromptFrames.ResolvedPush(requestId, sid, by, live.Label));
        }

        private void Mint(string sid, SessionStatus status, PromptFingerprint fp, string screen, AskForm? form = null)
        {
            var now = _seams.Now();
            var requestId = RelayLink.Ulid(now);
            var expires = now.ToUnixTimeSeconds() + PromptFrames.Lifetime;
            var cli = MirrorProtocol.CliFor(status.Source);
            // An overlay is a question too (CB-400): the phone draws a `question`
            // generically, its preview as the prompt and one preselected choice,
            // where a `permission` with one option would show "Allow this
            // command to run?" and no buttons.
            var login = fp.Login;
            var kind = form is null && !fp.Overlay && login is null ? "permission" : "question";
            var canPress = _seams.CanPress?.Invoke(status) ?? true;
            // A trust, update or hooks-review screen numbers its choices like a
            // permission dialog, so the fingerprint alone cannot tell them apart.
            // It goes to the phone as "Open on desk": the same prompt with no
            // options, and the gate refuses anything an answer names.
            // A /login screen (CB-412) is a question whose choices are the screen's
            // own: the picker's digits, or Enter on the error screen. The URL step
            // offers none, and that empty list is not "Open on desk" for it: it
            // takes the code instead, where the route can type one.
            var questionOptions = form is not null ? QuestionOptions(form)
                : login is not null ? LoginOptions(login)
                : fp.Overlay ? [new PromptOption(fp.Prompt.Options[0].Key, fp.Prompt.Options[0].Label, OptionKinds.Option, null)]
                : null;
            var deskOnly = FirstRunDialogs.Is(screen) || !canPress || (questionOptions is { Count: 0 } && login is not { Step: LoginStep.Url });
            var options = deskOnly ? [] : questionOptions ?? fp.Prompt.Options.Select(o =>
            {
                var c = OptionKinds.Classify(kind, o.Label, o.Mode);
                return new PromptOption(o.Key, o.Label, c.Kind, c.Scope, o.ScopeTruncated);
            }).ToList();
            var preview = form is not null ? QuestionPreview(form) : login is not null ? LoginPreview(login)
                : fp.Overlay ? OverlayPreview(fp.Preview) : string.Join("\n", fp.Preview);
            var tool = login is not null ? LoginTool : form is null && !fp.Overlay ? ToolOf(fp.Preview) : "";
            // CB-429: a plan-approval dialog names no tool and shows the phone only its
            // question; the plan is what is being approved, so it goes in the preview. The
            // question comes first: the frame cuts the preview at MaxPreview, and a long
            // plan must lose its own tail, not the question.
            if (kind == "permission" && tool.Length == 0 && PlanOf(status.TranscriptPath) is { } plan)
                preview = preview + "\n\n" + plan;
            // frames-v7-questions: what else the question takes, from the screen,
            // so the phone never has to guess. Neither on a question that went
            // out with nothing to answer.
            var multi = form is { MultiSelect: true } && options.Count > 0;
            var text = form is { MultiSelect: false, IsReview: false, FreeTextKey: not null } && options.Count > 0;
            var code = login is { Step: LoginStep.Url } && !deskOnly;
            var loginInfo = login is null ? null : new LoginInfo(StepName(login.Step), login.Step == LoginStep.Url ? login.Url : null, code);
            var quiet = fp.Overlay || login is not null;
            var prompt = PromptFrames.Prompt(requestId, sid, kind, cli, tool, preview, options, fp.Hash, expires, multi, text, quiet: quiet, login: loginInfo);
            var label = string.IsNullOrWhiteSpace(status.Title) ? _machine : $"{status.Title} on {_machine}";
            var persona = _send.PersonaFor(sid);
            var push = quiet ? null : PromptFrames.FitPush(requestId, sid, label, tool, form is null ? SummaryOf(tool) : AsksAQuestion, preview, expires, options, fp.Hash, persona);

            // A question presses only what it offered (the gate's rule 7).
            var keys = form is null && !fp.Overlay && login is null ? null : options.Select(o => o.Key).ToList();
            var live = new Live { Pending = new PendingPrompt(requestId, sid, kind, fp.Hash, expires, deskOnly, keys, multi, text, code), Status = status, Prompt = prompt, Push = push?.Plaintext, Label = label, Quiet = quiet, Screen = quiet ? null : screen };
            _live[sid] = live;
            // Before the send, so the activity frame that goes ahead of this
            // prompt's push already names it.
            // A question's line on the island is the question itself; its
            // preview's first line is the form's tab bar ("☐ Colour").
            lock (_activityGate) _activity[sid] = new ActivityPrompt(requestId, tool, form is null ? (login is not null ? LoginTool : fp.Overlay ? fp.Prompt.Title : RelayActivity.CommandOf(fp.Preview)) : form.Prompt.Title);
            if (quiet) _send.PromptQuiet(requestId, sid, prompt);
            else _send.Prompt(requestId, sid, prompt, push?.Plaintext);
            _seams.Log($"prompt {requestId} {fp.Hash}{(deskOnly ? " desk-only" : "")}{(quiet ? " quiet" : push is null ? " no-e" : "")} "
                + PushPersona.LogTagFor(persona, push is { PersonaDropped: false } && persona is not null));
        }

        // CB-412: what a phone is told of /login. The tool name is fixed, and the
        // URL step's preview never holds the URL (it travels in login.url alone).
        internal const string LoginTool = "Login";
        internal const string LoginUrlPreview = "Sign in with the link on your desk, then paste the code here.";

        internal static string StepName(LoginStep step) => step switch
        {
            LoginStep.Url => "url",
            LoginStep.Error => "error",
            _ => "picker",
        };

        internal static string LoginPreview(LoginScreen login) =>
            login.Step switch
            {
                // A refusal notice (CB-418) leads, so the phone sees why; the URL never does.
                LoginStep.Url => string.Join("\n", login.Preview.Take(login.Preview.Count - 1).Append(LoginUrlPreview)),
                // The picker's question ("Select login method:") is its title, the
                // text above it the preview; the phone shows both, in screen order.
                LoginStep.Picker => string.Join("\n", login.Preview.Append(login.Title)),
                _ => string.Join("\n", login.Preview),
            };

        // The screen's own options, as plain choices: the digits, or Enter ("Try
        // again"). The URL step has none.
        internal static IReadOnlyList<PromptOption> LoginOptions(LoginScreen login) =>
            login.Step == LoginStep.Url
                ? []
                : login.Options.Select(o => new PromptOption(o.Key, o.Label, OptionKinds.Option, null)).ToList();

        // frames-v3 push_plaintext_e.summary for a question.
        internal const string AsksAQuestion = "Asks a question";

        // What of an AskUserQuestion form a phone may answer (CB-323): its own
        // choices on a single-select question, each pressed by its digit, which
        // selects it and moves on — to the next question, which goes out as a
        // prompt of its own, or the review. On the review, "Submit answers"
        // alone, so a phone can finish what it started; never "Cancel", which
        // throws every answer away. Never "Type something." (its digit on an
        // empty field declines the form; a typed answer goes as `other` and the
        // prompt says text:true) and never "Chat about this". A multi-select
        // question offers its choices as boxes (multi:true), answered by
        // options:<keys> and committed by its Submit row; without that row it
        // offers nothing and goes as "Open on desk".
        internal static IReadOnlyList<PromptOption> QuestionOptions(AskForm form)
        {
            if (form.IsReview)
                return form.Prompt.Options.Where(o => o.Key == form.SubmitAnswersKey)
                    .Select(o => new PromptOption(o.Key, o.Label, OptionKinds.Option, null)).ToList();
            // A multi-select question is answered by options:<keys> (frames-v7
            // questions) and committed by its Submit row: without that row
            // there is no commit to press, so nothing is offered.
            if (form.MultiSelect && !form.HasSubmitRow) return [];
            return form.Prompt.Options
                .Where(o => o.Key != form.FreeTextKey && o.Key != form.ChatAboutKey && !o.Mode)
                .Select(o => new PromptOption(o.Key, o.Label, OptionKinds.Option, null))
                .ToList();
        }

        // The question as the phone shows it: "Question 2 of 3" when the form
        // says so, then the question (and, on the review, what is about to be sent).
        internal static string QuestionPreview(AskForm form) =>
            AskFormView.ProgressOf(form) is { } progress ? progress + "\n" + AskFormView.TitleOf(form) : AskFormView.TitleOf(form);

        // "Bash command" → Bash (Claude Code); Codex's "Would you like to run
        // the following command?" → Bash; anything else names no tool.
        private static readonly Regex ToolLine = new(@"^(?<t>[A-Z][A-Za-z]*) (?:command|file)$", RegexOptions.CultureInvariant);

        private static string? PlanOf(string? transcriptPath) =>
            !string.IsNullOrEmpty(transcriptPath) && File.Exists(transcriptPath)
                ? AskFormTranscript.PendingPlan(TranscriptReader.TailLines(transcriptPath))
                : null;

        internal static string ToolOf(IReadOnlyList<string> preview)
        {
            foreach (var line in preview)
            {
                var m = ToolLine.Match(line);
                if (m.Success) return m.Groups["t"].Value;
                if (line.Contains("run the following command", StringComparison.OrdinalIgnoreCase)) return "Bash";
            }
            return "";
        }

        // frames-v3 push_plaintext_e.summary: one of four fixed strings.
        internal static string SummaryOf(string tool) => tool switch
        {
            "Bash" => "Wants to run a command",
            "Edit" or "Write" or "Update" or "Create" => "Wants to edit a file",
            _ => "Needs an answer",
        };

        // On every welcome, every pending prompt goes out again — same
        // request_id, same plaintext — unless it was answered or has expired, which
        // no phone could act on. Every one, not only those minted while the
        // relay was down: a frame written in the instant a socket drops is lost
        // with it and looks delivered, and a session blocked on someone who was
        // never told is worse than a repeated alert. The repeat is absorbed
        // three times over: the relay throttles alerts to one per (desktop,
        // session, phone) per 30 s (answering push_throttled), APNs's
        // collapse-id replaces rather than stacks, and the phone's PromptBook
        // dedupes on request_id. (Lead's decision on CB-315.)
        internal async Task ResendPendingAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var now = _seams.Now().ToUnixTimeSeconds();
                foreach (var live in _live.Values)
                {
                    if (live.Pending.Answered || now >= live.Pending.ExpiresAt) continue;
                    var sent = live.Quiet
                        ? _send.PromptQuiet(live.Pending.RequestId, live.Pending.SessionId, live.Prompt)
                        : _send.Prompt(live.Pending.RequestId, live.Pending.SessionId, live.Prompt, live.Push);
                    _seams.Log($"prompt-resent {live.Pending.RequestId}{(sent ? "" : " (still not sent)")}");
                }
            }
            finally { _gate.Release(); }
        }

        // CB-401: a phone that comes online or resyncs gets every pending
        // prompt, to it alone. The desk-welcome replay above cannot cover it:
        // the desk's socket never dropped, so a prompt sent in the instant
        // before the phone reconnected is delivered to nobody, and nothing
        // would ever send it again (an AskUserQuestion's Q1 was lost this way
        // on 2026-11-21; the phone only saw Q2). Same request_id and plaintext,
        // and no push: the phone is looking at the app, and its PromptBook
        // replaces by request_id, so a prompt it already holds is harmless.
        // That is also why a desk reconnect sends an online phone each prompt
        // twice — Disconnected marks every phone offline, so its presence on
        // the next welcome counts as coming online: once from the welcome
        // replay (with push) and once from this one (quiet). Accepted rather
        // than deduped; the second copy only replaces the first.
        internal async Task ResendPendingToAsync(string phoneId)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var now = _seams.Now().ToUnixTimeSeconds();
                foreach (var live in _live.Values)
                {
                    if (live.Pending.Answered || now >= live.Pending.ExpiresAt) continue;
                    var sent = _send.PromptTo(phoneId, live.Pending.RequestId, live.Pending.SessionId, live.Prompt);
                    _seams.Log($"prompt-resent {live.Pending.RequestId} to {phoneId}{(sent ? "" : " (not sent)")}");
                }
            }
            finally { _gate.Release(); }
        }

        // ---- answers ----------------------------------------------------------

        // watchPublic: that phone's accepted watch key, or null (CB-323).
        internal async Task OnAnswerAsync(string phoneId, byte[] phoneIdPublic, PhoneAnswer answer, byte[]? watchPublic = null)
        {
            // Gate (a)'s breakdown starts here: when the answer reached the desk.
            _seams.Log($"answer {answer.RequestId} from {phoneId}");
            // Read before queueing on the gate: a no-effect outcome stamped after
            // this is one the answer could not have seen (CB-406, see
            // PendingPrompt.LastPress).
            var arrivedAt = Interlocked.Read(ref _pressSeq);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var live = _live.Values.FirstOrDefault(l => l.Pending.RequestId == answer.RequestId);
                if (live is not null && live.Pending.LastPress > arrivedAt)
                {
                    Refuse(phoneId, answer, AnswerGate.NotPending);
                    return;
                }
                if (live?.Pending.AskId is { } askId)
                {
                    await AnswerAskAsync(phoneId, phoneIdPublic, answer, watchPublic, live, askId).ConfigureAwait(false);
                    return;
                }
                var fresh = live is null ? null : await _seams.Capture(live.Status).ConfigureAwait(false);
                var d = AnswerGate.Decide(live?.Pending, answer, fresh, phoneId, phoneIdPublic, _seams.Now(), _nonces, watchPublic,
                    live is null ? AskFormTranscript.CallFor(fresh, (string?)null) : AskFormTranscript.CallForSession(fresh, live.Status));
                if (!d.Press)
                {
                    Refuse(phoneId, answer, d.Code!);
                    // CB-406: an id this desk does not hold at all — settled
                    // already, or minted before a restart emptied _live — is
                    // over, so the phones are told so, and a stale card clears
                    // the moment it is tapped. Measured: two prompts for one
                    // question stayed on Warren's phone, seven taps refused
                    // not_pending and none of them resolved. Only for an
                    // unknown id: a held prompt refused not_pending is a press
                    // in flight, and that press resolves it. Reached only past
                    // the gate's signature check (rule 1
                    // comes first), so nobody unpaired can resolve anything.
                    if (live is null && d.Code == AnswerGate.NotPending)
                    {
                        _send.ResolvedQuiet(answer.RequestId, answer.SessionId, "gone");
                        _seams.Log($"resolved {answer.RequestId} gone (unknown on answer)");
                    }
                    return;
                }

                // CB-568: a teammate's dialog read off the screen, with no request to hold it to (TeammateScreen).
                // Refused as the store's path refuses it, in the same words.
                if (d.Key is { } chosen && d.Text is null && !d.IsLoginCode
                    && TeammateScreen.Refusal(fresh, live!.Pending.SessionId, LabelOn(fresh, live.Status, chosen), Teammates) is { } no)
                {
                    _seams.Log($"refuse {answer.RequestId} screen-teammate {no.Why}");
                    _send.RefusalWhy(phoneId, answer.RequestId, answer.SessionId, AnswerGate.StalePrompt, AskKeyAnswer.Explain(no.Why, no.Teammate));
                    return;
                }

                // Rule 8: marked before the press, so nothing decided after this
                // line can press this dialog again.
                var pending = live!.Pending;
                pending.Answered = true;
                var outcome = d.IsLoginCode
                    ? await PressCodeAsync(live.Status, pending, answer.RequestId, d.Text!).ConfigureAwait(false)
                    : d.Keys is { } ticks
                    ? await PressOptionsAsync(live.Status, pending, answer.RequestId, ticks).ConfigureAwait(false)
                    : d.Text is { } typed
                    ? await PressOtherAsync(live.Status, pending, answer.RequestId, d.Key!, typed).ConfigureAwait(false)
                    : answer.Action == "tell"
                    ? await PressTellAsync(live.Status, pending, answer.RequestId, d.Key!, answer.Note).ConfigureAwait(false)
                    : await PressOnceAsync(live.Status, pending, answer.RequestId, d.Key!).ConfigureAwait(false);

                if (outcome == PressOutcome.LandedElsewhere)
                {
                    // Never "phone": the transition the gate approved is not
                    // the one that happened. The dialog it approved is gone
                    // (another was on screen when the key landed), so it is
                    // settled for everyone, by an actor nobody can name.
                    _seams.Log($"warning press-landed-elsewhere {answer.RequestId} {d.Key}");
                    Drop(answer.SessionId);
                    SendResolved(live, answer.RequestId, answer.SessionId, "unknown");
                    _seams.Log($"resolved {answer.RequestId} unknown");
                    return;
                }

                if (outcome == PressOutcome.Changed)
                {
                    // Nothing was pressed, so the prompt is not answered: the
                    // watcher settles it as gone for every phone on its next
                    // look, and this phone hears why now.
                    pending.Answered = false;
                    _seams.Log($"settle-refused {answer.RequestId}");
                    Refuse(phoneId, answer, AnswerGate.StalePrompt);
                    return;
                }

                if (outcome == PressOutcome.NoEffect)
                {
                    _seams.Log($"press-no-effect {answer.RequestId}");
                    _send.Refusal(phoneId, answer.RequestId, answer.SessionId, AnswerGate.StalePrompt);
                    // Left in place and NOT answered (CB-406). It used to stay
                    // marked answered, "settled silently when the session moves
                    // on" — but the refusal reaches only the phone that tapped,
                    // and the phone keeps the card regardless, so nobody was
                    // ever told the prompt was over. Measured: a typed answer
                    // that failed its read-back, then a press that landed in the
                    // still-open field, left two prompts on Warren's phone long
                    // after the question had left the screen, every retry
                    // refused not_pending. Unanswered, a retry is decided by the
                    // gate like any answer (the screen must still be this
                    // dialog), and the scan sends resolved when it moves on. Not
                    // minted again while its hash stands, as before. This
                    // subsumes CB-400's overlay case (an Esc that moved
                    // nothing is harmless to press again), which develop
                    // un-answered on its own.
                    pending.Answered = false;
                    // Stamped when the outcome is known: an answer read before
                    // this (queued behind the press) raced it and is refused; one
                    // after it is a retry.
                    pending.LastPress = Interlocked.Increment(ref _pressSeq);
                    return;
                }

                Drop(answer.SessionId);
                SendResolved(live, answer.RequestId, answer.SessionId, "phone:" + phoneId);
                _seams.Log($"resolved {answer.RequestId} phone:{phoneId}");
            }
            // The caller fires this and forgets it, so an exception here would
            // vanish with the answer. Said instead; the gate is released below
            // either way, so the next answer is not stuck behind it.
            catch (Exception ex)
            {
                _seams.Log($"warning answer-failed {answer.RequestId} {ex.GetType().Name}");
            }
            finally { _gate.Release(); }
        }

        // CB-560: the answer to a prompt minted from a hook request. The gate's rule 6 asks
        // the store whether the request is still open at this step; the press is the store's
        // AnswerAsync, which binds the answer to the one request and step and writes the
        // verdict. Under _gate, like every answer.
        private async Task AnswerAskAsync(string phoneId, byte[] phoneIdPublic, PhoneAnswer answer, byte[]? watchPublic, Live live, string askId)
        {
            var asks = _seams.Asks!;
            var current = asks.OpenFor(live.Pending.SessionId);
            if (current is not null && current.Id != askId) current = null;
            var d = AnswerGate.DecideAsk(live.Pending, answer, current, phoneId, phoneIdPublic, _seams.Now(), _nonces, watchPublic);
            if (!d.Press)
            {
                Refuse(phoneId, answer, d.Code!);
                return;
            }

            var pending = live.Pending;
            // An always-ask approval's Allow is not a verdict (the hook's allow is ignored for it): it is
            // the dialog's own key, pressed by the shared procedure after it has checked the dialog is this
            // request's. Taken ends the request with a withdrawn verdict. Anything else leaves the card for
            // a retry, with an existing refusal code; the reason goes to the log. CB-568: on a teammate's
            // approval No is a key as well, and no verdict of ours exists for any answer to it. CB-566: nor on a
            // background subagent's, whose helper has gone.
            var kind = AskKeyAnswer.KindOf(current!, d.Key);
            if (current!.KeyOnly || (current.Detached ? kind is OptionKinds.Approve or OptionKinds.Deny : current.TerminalOnly && kind == OptionKinds.Approve))
            {
                pending.Answered = true;
                var pressed = await AskKeyAnswer.AnswerAndWithdrawAsync(live.Status, current, kind, asks, _seams.AskKeys).ConfigureAwait(false);
                if (pressed.Taken)
                {
                    Drop(answer.SessionId);
                    SendResolved(live, answer.RequestId, answer.SessionId, "phone:" + phoneId);
                    _seams.Log($"resolved {answer.RequestId} phone:{phoneId} key");
                    return;
                }
                pending.Answered = false;
                if (pressed.Pressed) pending.LastPress = Interlocked.Increment(ref _pressSeq);
                _seams.Log(pressed.Why == AskKeyAnswer.KeyUnwired ? $"ask-key-unwired {answer.RequestId}" : $"ask-key-refused {answer.RequestId} {pressed.Why}");
                _send.RefusalWhy(phoneId, answer.RequestId, answer.SessionId, AnswerGate.StalePrompt, AskKeyAnswer.Explain(pressed.Why, current.Teammate));
                return;
            }

            // Rule 8: marked before the answer goes, so nothing decided after this line can
            // answer this request again.
            pending.Answered = true;
            var given = d.Keys is { } ticks ? new AskAnswer(Keys: ticks)
                : d.Text is { } typed ? new AskAnswer(Text: typed)
                : answer.Action == "tell" ? new AskAnswer(Key: d.Key, Note: answer.Note)
                : new AskAnswer(Key: d.Key);
            _seams.Log($"answer-ask {answer.RequestId} {askId[..Math.Min(8, askId.Length)]}");
            var outcome = await asks.AnswerAsync(askId, pending.ScreenHash, given).ConfigureAwait(false);
            switch (outcome)
            {
                case AskOutcome.Took:
                case AskOutcome.Advanced:
                    Drop(answer.SessionId);
                    SendResolved(live, answer.RequestId, answer.SessionId, "phone:" + phoneId);
                    _seams.Log($"resolved {answer.RequestId} phone:{phoneId}");
                    return;
                case AskOutcome.NoEffect:
                    // The verdict was written and nobody took it in five seconds, so the store took it
                    // back by rename and the request is answerable again: the card stays and not
                    // answered, so a retry is decided by the gate like any answer (CB-406).
                    _seams.Log($"press-no-effect {answer.RequestId}");
                    _send.Refusal(phoneId, answer.RequestId, answer.SessionId, AnswerGate.StalePrompt);
                    pending.Answered = false;
                    pending.LastPress = Interlocked.Increment(ref _pressSeq);
                    return;
                case AskOutcome.Refused:
                    pending.Answered = false;
                    Refuse(phoneId, answer, AnswerGate.ForbiddenOption);
                    return;
                default:
                    // Changed: the step moved or the request is gone between the gate's look and the
                    // answer. Nothing was written; the next Changed settles it for every phone.
                    pending.Answered = false;
                    _seams.Log($"settle-refused {answer.RequestId}");
                    Refuse(phoneId, answer, AnswerGate.StalePrompt);
                    return;
            }
        }

        // CB-568: what a teammate's dialog read off the screen is checked against. A test sets its own.
        internal TeammateScreen.Seams? Teammates { get; set; }

        // The label of the option a key would press on this screen, as the mirror reads it.
        private static string? LabelOn(string? screen, SessionStatus status, string key) =>
            MirrorProtocol.PromptFromScreen(screen, AskFormTranscript.CallForSession(screen, status))?.Options.FirstOrDefault(o => o.Key == key)?.Label;

        private void Refuse(string phoneId, PhoneAnswer answer, string code)
        {
            _seams.Log($"refuse {answer.RequestId} {code}");
            _send.Refusal(phoneId, answer.RequestId, answer.SessionId, code);
        }

        // The key and the screen it landed on, then: elsewhere, no effect, or
        // took (after the settle, the dialog is gone).
        // The gate's capture (rule 6) was the first look. After SettleCheck the
        // second look and the key follow with nothing of ours between them:
        // CaptureAndPress reads, asks Approved, and presses at once (on tmux the
        // key and a capture of the screen it landed on are one invocation).
        // "Approved" is the canonical hash, not the raw text: a live timer or
        // spinner outside the dialog (Grok's "22s", Codex's ◦/•) changes the raw
        // screen every read, and would never settle.
        private async Task<PressOutcome?> PressAsync(SessionStatus status, PendingPrompt pending, string requestId, string key)
        {
            bool Approved(string? screen) => Fingerprint(status, screen)?.Hash == pending.ScreenHash;
            await _seams.Delay(SettleCheck).ConfigureAwait(false);
            var (pressed, before) = _seams.CaptureAndPress is { } both
                ? await both(status, key, Approved).ConfigureAwait(false)
                : await CaptureThenPress(status, key, Approved).ConfigureAwait(false);
            if (!pressed) return Approved(before) || before is null ? PressOutcome.NoEffect : PressOutcome.Changed;
            // Only now, with the key sent: a "press" line is a key that went
            // in, never one the settle check stopped (QA read 13 refused tries
            // as presses when this was logged before the second capture).
            _seams.Log($"press {requestId} {key}");
            if (!Approved(before)) return PressOutcome.LandedElsewhere;
            return null;   // went into the approved dialog; the caller checks it went away
        }

        private async Task<(bool, string?)> CaptureThenPress(SessionStatus status, string key, Func<string?, bool> approved)
        {
            var before = await _seams.Capture(status).ConfigureAwait(false);
            if (!approved(before)) return (false, before);
            return (await _seams.PressKey(status, key).ConfigureAwait(false), before);
        }

        private async Task<PressOutcome> PressOnceAsync(SessionStatus status, PendingPrompt pending, string requestId, string key)
        {
            if (await PressAsync(status, pending, requestId, key).ConfigureAwait(false) is { } early) return early;
            return await WaitGoneAsync(status, pending).ConfigureAwait(false);
        }

        private async Task<PressOutcome> WaitGoneAsync(SessionStatus status, PendingPrompt pending, bool refusedAgain = false)
        {
            // The same test as before (the approved dialog's hash is gone), asked
            // sooner and again: a dialog that is still up after SettleDelay of
            // looks is as stale as it was after one look at SettleDelay. A single
            // look can catch a blank or half-drawn frame that is not the dialog
            // going away, so Took needs the hash absent on two looks in a row;
            // a streak begun inside the patience gets its confirming look.
            var gone = 0;
            for (var waited = TimeSpan.Zero; waited < SettleDelay || gone > 0; waited += SettlePoll)
            {
                await _seams.Delay(SettlePoll).ConfigureAwait(false);
                var recapture = await _seams.Capture(status).ConfigureAwait(false);
                var took = AnswerGate.PressTookEffect(pending, recapture, AskFormTranscript.CallForSession(recapture, status))
                    || (refusedAgain && LoginScreen.Read(recapture) is { Step: LoginStep.Url, FieldEmpty: true });
                gone = took ? gone + 1 : 0;
                if (gone >= 2) return PressOutcome.Took;
            }
            return PressOutcome.NoEffect;
        }

        // CB-323 frames-v7-questions, rule 8 for options:<keys> and other,
        // through FormAnswer (the CB-307 procedure the mirror path already
        // runs), which re-reads the form before every key and presses nothing
        // on a form that is not the one it read. Each starts from the approved
        // screen: a question that moved on since the gate's look is Changed,
        // and nothing is pressed.
        private async Task<MirrorProtocol.WirePrompt?> ApprovedFormAsync(SessionStatus status, PendingPrompt pending)
        {
            var screen = await _seams.Capture(status).ConfigureAwait(false);
            var ask = AskFormTranscript.CallForSession(screen, status);
            return PromptFingerprint.Of(screen, ask)?.Hash == pending.ScreenHash ? MirrorProtocol.PromptFromScreen(screen, ask) : null;
        }

        // A screen's fingerprint with the session's transcript to help read a
        // form on it (CB-327), the one way every look in this class takes it.
        private static PromptFingerprint? Fingerprint(SessionStatus status, string? screen) =>
            PromptFingerprint.Of(screen, AskFormTranscript.CallForSession(screen, status));

        private static PressOutcome OutcomeOf(string? code) => code switch
        {
            null => PressOutcome.Took,
            MirrorProtocol.ErrNoPrompt or MirrorProtocol.ErrPromptChanged => PressOutcome.Changed,
            _ => PressOutcome.NoEffect,
        };

        // options: tick exactly the wanted boxes — each digit toggles one, so
        // only the boxes whose state differs are pressed, a box already ticked
        // that is not wanted included — read back that exactly those are
        // ticked, then commit (Right), which moves the form on.
        private async Task<PressOutcome> PressOptionsAsync(SessionStatus status, PendingPrompt pending, string requestId, IReadOnlyList<string> wanted)
        {
            if (await ApprovedFormAsync(status, pending).ConfigureAwait(false) is not { } form) return PressOutcome.Changed;
            // Checked is a list on every prompt read off a screen
            // (MirrorProtocol.Bounded), empty when nothing is ticked.
            var ticked = form.Checked!;
            foreach (var key in wanted.Except(ticked).Concat(ticked.Except(wanted)).OrderBy(k => int.Parse(k, System.Globalization.CultureInfo.InvariantCulture)))
            {
                var code = await FormAnswer.AnswerAsync(status, _seams.Capture, _seams.PressKey, _seams.TypeLiteral, form.Fingerprint, key, null, null)
                    .ConfigureAwait(false);
                if (code is not null) return OutcomeOf(code);
                _seams.Log($"press {requestId} {key}");
                var next = await _seams.Capture(status).ConfigureAwait(false);
                if (MirrorProtocol.PromptFromScreen(next, AskFormTranscript.CallForSession(next, status)) is not { } after) return PressOutcome.Changed;
                form = after;
            }
            if (!form.Checked!.OrderBy(k => k).SequenceEqual(wanted.OrderBy(k => k))) return PressOutcome.NoEffect;
            var commit = await FormAnswer.AnswerAsync(status, _seams.Capture, _seams.PressKey, _seams.TypeLiteral, form.Fingerprint, null,
                MirrorProtocol.ActionCommit, null).ConfigureAwait(false);
            if (commit is null) _seams.Log($"press {requestId} commit");
            return OutcomeOf(commit);
        }

        // other: onto the "Type something." row, seen there; the note typed
        // without Enter and read back on the row; then Enter.
        private async Task<PressOutcome> PressOtherAsync(SessionStatus status, PendingPrompt pending, string requestId, string row, string note)
        {
            if (await ApprovedFormAsync(status, pending).ConfigureAwait(false) is not { } form) return PressOutcome.Changed;
            var code = await FormAnswer.AnswerAsync(status, _seams.Capture, _seams.PressKey, _seams.TypeLiteral, form.Fingerprint, row, null, note,
                why => _seams.Log($"{why} {requestId}")).ConfigureAwait(false);
            if (code is null) _seams.Log($"press {requestId} other");
            return OutcomeOf(code);
        }

        // CB-412 code: LoginAnswer reads the URL step (this hash, field empty), types
        // the code without Enter, reads the tail back, and only then presses Enter
        // on a last look at the same screen. The code is held in this one argument
        // from the gate to the type call: not logged, not in a field. The log
        // carries the outcome name alone; LoginAnswer's own codes are fixed words.
        private async Task<PressOutcome> PressCodeAsync(SessionStatus status, PendingPrompt pending, string requestId, string code)
        {
            var press = _seams.CaptureAndPress ?? ((st, key, approved) => CaptureThenPress(st, key, approved));
            var outcome = await LoginAnswer.SubmitCodeAsync(status, new LoginCapture(_seams.Capture), new LoginType(_seams.TypeLiteral),
                    new LoginCaptureAndPress(press), _seams.Delay, pending.ScreenHash, code)
                .ConfigureAwait(false);
            if (outcome is not null) return OutcomeOf(outcome);
            _seams.Log($"press {requestId} code");
            // Took only when the URL step is gone: a wrong code comes back as the
            // error screen, which hashes differently, and a screen that never moved
            // is NoEffect.
            // CB-418: a second refusal redraws the identical screen, so the hash never
            // goes. The code was consumed all the same when the box is empty again.
            return await WaitGoneAsync(status, pending, refusedAgain: true).ConfigureAwait(false);
        }

        // tell: press the option, wait for the dialog to clear (the CLI then
        // shows its own input), and only then type the note and Enter. If the
        // dialog never clears the note is not typed anywhere.
        private async Task<PressOutcome> PressTellAsync(SessionStatus status, PendingPrompt pending, string requestId, string key, string note)
        {
            if (await PressAsync(status, pending, requestId, key).ConfigureAwait(false) is { } early) return early;
            var waited = TimeSpan.Zero;
            while (true)
            {
                await _seams.Delay(TellPoll).ConfigureAwait(false);
                waited += TellPoll;
                if (AnswerGate.PressTookEffect(pending, await _seams.Capture(status).ConfigureAwait(false))) break;
                if (waited >= TellClearLimit) return PressOutcome.NoEffect;
            }
            if (note.Length > 0)
            {
                await _seams.TypeLiteral(status, note).ConfigureAwait(false);
                await _seams.PressKey(status, "Enter").ConfigureAwait(false);
            }
            return PressOutcome.Took;
        }
    }
}
