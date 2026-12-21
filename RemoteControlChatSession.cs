using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;

namespace Orbweaver
{
    // One Claude Code session on another machine, as something the chat panel
    // can talk to — in one of two modes, and the difference between them is the
    // whole point of this class.
    //
    // **Live view** is what you get when the other machine is also running
    // Orbweaver. That Buddy reads the session's transcript off its own disk
    // and sends it here in hashed pieces, so this panel shows the same
    // conversation the person sitting in front of that machine sees — verbatim,
    // byte for byte, parsed by the same ChatTranscript a local panel uses. What
    // you type is typed into that session's own input line, which means slash
    // commands work: /color, /rename, all of them, because the CLI's own command
    // handler is what runs them.
    //
    // **Messaging** is the fallback, and it is what this class used to be
    // always. Without a Buddy on the far side there is no way to read a file
    // there — the only channel is peer messaging, which reaches the far
    // session's *model*, not its terminal. So what comes back is a reply that
    // model wrote for a peer: its own words about its conversation rather than
    // its conversation. That is not a bug in the transport and cannot be fixed
    // by asking nicely; it was measured being asked nicely and it still
    // paraphrased. It is simply the most that channel can carry, and the panel
    // says so in as many words rather than letting a summary pass for a
    // transcript.
    //
    // A panel opens in messaging mode and **upgrades in place** when the far
    // Buddy answers, which is why this is one class with a mode rather than two
    // classes: the handshake costs a round trip through a model and can take
    // half a minute, and nobody should have to close a panel and reopen it to
    // find out it could have been a live view all along. HistoryReplaced is what
    // makes that free — the panel already redraws from History when it fires.
    internal sealed partial class RemoteControlChatSession :
        IRemoteChatSession, IRemoteChatComposer, IRemoteChatSlashCommands, IRemoteChatSlashRunner, IRemoteChatBacklog,
        IRemoteChatFetchWait, IRemoteChatMachine, IRemoteChatComposerChanges, IRemoteChatReadOnly, IDisposable
    {
        private readonly List<ChatTurn> _history = new();

        // The peer's name on the other machine — the correlation key that
        // matches an inbound message back to this conversation. Not a display
        // nicety: it is the only link, because replies arrive on some later turn
        // of the bridge's conversation with nothing tying them to the send.
        private readonly string _remoteName;

        // Which account's relay this conversation goes through. Needed because
        // there is one relay per account now, and a name alone no longer says
        // which machine — or which login — a message should leave by.
        private readonly string _account;

        // Rows already turned into turns, by transcript uuid. Only meaningful in
        // live view, where the same row can legitimately arrive twice: the
        // opening window and the first delta can overlap if the file grew
        // between the two reads.
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        private bool _mirroring;

        // Whether the mirror has ever actually put the far transcript on screen.
        //
        // Distinct from _mirroring, which only says a live view was *agreed*.
        // Between the two there is a real interval — the first window has to
        // cross a wire that moves one chunk per model turn — and CB-46 found a
        // panel that sat in it indefinitely with all three of its sources
        // silent at once: the window had not arrived, the delta subscription
        // does not start until one has, and OnInbound was dropping the far
        // session's messages because _mirroring was true. The user sent "test",
        // the session replied "Received — connectivity confirmed.", that reply
        // reached this machine, and the panel threw it away.
        //
        // So the rules that go quiet in favour of the transcript key on this
        // instead. A panel that has upgraded but never painted keeps behaving
        // like the messaging channel it was a moment ago, which is the honest
        // answer: it degrades to something rather than to nothing, and it does
        // so for a stalled mirror later just as much as for a slow first paint.
        private bool _painted;
        private CliChatFormat _format = CliChatFormat.ClaudeCode;
        private bool _saidNoLiveView;
        private bool _disposed;

        public RemoteControlChatSession(string sessionId, string account, string remoteName)
        {
            SessionId = sessionId;
            _account = account;
            _remoteName = remoteName;
            DisplayName = remoteName;

            // Opens with a line saying what this panel is, because otherwise it
            // opens empty and an empty panel reads as broken.
            //
            // It also survives the one case that surprised me in testing: the
            // history is in memory, so restarting Orbweaver empties it. With
            // this line the panel still explains itself after a restart instead
            // of being a blank box.
            //
            // Deliberately does not promise a live view yet. Saying "mirroring…"
            // and then falling back would be worse than saying "checking" and
            // then succeeding.
            Note($"Messages you send {FarTitle} appear here, with its replies. "
                + "Checking whether a live view of its conversation is available…");

            RemoteControlSessions.MirrorChanged += OnMirrorChanged;

            // The answer may already be in — a second panel on a machine that
            // handshook minutes ago upgrades before it is ever drawn.
            TryUpgrade();
        }

        public string SessionId { get; }

        // The title the roster gives, never the route the link addresses it by:
        // set to the route at construction (the only name known then) and read
        // back as the far session's title once the roster has said it.
        public string DisplayName
        {
            get => IsRoute(_displayName) ? FarTitle : _displayName;
            set => _displayName = value;
        }

        private string _displayName = "";

        public RemoteChatState State { get; private set; } = RemoteChatState.Connected;

        public IReadOnlyList<ChatTurn> History => _history;

        public bool IsMirroring => _mirroring;

        public event Action<ChatTurn>? TurnAdded;

        // Raised in live view, where the transcript settles a turn that was
        // already on screen: the message you typed comes back as a real row once
        // the far CLI has read it, and adopts the bubble rather than adding a
        // second. Never raised in messaging mode, which has no echo to
        // reconcile — see the note on Reconcile.
        public event Action<ChatTurn>? TurnUpdated;

        public event Action<RemoteChatState>? StateChanged;

        // Said in the input box itself. "Message…" would be a lie by omission
        // here: this one leaves the machine, and in live view it is typed into
        // somebody else's terminal, which is worth being even plainer about.
        public string ComposerHint => _isMuse && _mirroring
            ? MuseComposerHintFor(_canDeliver, FarTitle, _museTask)
            : ComposerHintFor(_mirroring, _canType, _canDeliver, FarTitle, _saidNoLiveView);

        // CB-521: another desktop's Muse chat. Its send is that desktop's one switch, off by default,
        // and there is no terminal or socket to talk about, so the hint says only which it is.
        internal static string MuseComposerHintFor(bool canSend, string name, bool task = false) =>
            task
                ? RemoteMirrorServer.MuseTaskNote
                : canSend
                ? $"Message {name}…"
                : $"Replying is off on {name}'s machine. Reply in the Muse app, or turn it on there.";

        internal static string MuseBannerFor(bool canSend, string name, bool empty = false, bool task = false) =>
            task
                ? $"{name} is a scheduled task on the other machine. This panel shows its recent runs; it takes no messages."
                : (empty ? $"No messages yet in {name}. " : $"Live view: this panel mirrors {name}'s Muse conversation from the other machine. ")
            + (canSend
                ? "Messages you send go to it through that machine."
                : "Replying is off on that machine, so this is read-only here.");

        // Set once the roster says this entry is a Muse chat; read by the composer and the send.
        private bool _isMuse;

        // CB-521: another desktop's Muse chat is read-only here while that desktop's send switch is off (it
        // is the machine holding the sign-in, so it is its switch), and always for a scheduled task. The box
        // is disabled with the hint in its place, as the desktop's own Muse panel is with sending off.
        // Everything else keeps the composer it always had.
        public bool IsReadOnly => _isMuse && _mirroring && (_museTask || !_canDeliver);

        public string? ReplyUrl => null;

        public event Action? ReadOnlyChanged;
        private bool _readOnlyWas;

        private void RaiseReadOnlyIfChanged()
        {
            if (IsReadOnly == _readOnlyWas) return;
            _readOnlyWas = IsReadOnly;
            ReadOnlyChanged?.Invoke();
        }
        private bool _museTask;

        // Pure and static so the three-way choice is a unit test rather than
        // a screenshot — the same arrangement WaitLabel and FetchingNote are
        // already under.
        //
        // **The third arm is CB-105's.** A live view used to mean exactly one
        // of two things: type into a terminal, or nothing — a pane-less
        // session got the same "Message…" wording as no live view at all,
        // which was honest before this feature existed and stopped being
        // honest the moment there was a second way to reach it. A background
        // or agent-mode job has no terminal and never will, so
        // `mirroring && !canType` no longer automatically means "can't
        // send" — canDeliver says whether this machine can hand the text to
        // that session's own messaging socket instead.
        //
        // **A settled "no live view" says so too (CB-380).** Not mirroring means two
        // things: still being asked, where "Message ..." is fair because the answer may
        // be yes, and answered no, where SendAsync can only refuse.
        //
        // **The last arm says so rather than inviting a send.** With neither a
        // pane nor a socket a send goes to the far Buddy and comes back refused,
        // and the live-view banner says it cannot be delivered (CB-372); a
        // placeholder reading "Message …" one line below that was the same
        // two-lines-disagreeing fault. The box stays enabled all the same, as
        // IRemoteChatComposer explains: a draft can still be pasted, and
        // SendAsync explains the refusal in the transcript.
        internal static string ComposerHintFor(
            bool mirroring, bool canType, bool canDeliver, string name, bool noLiveView = false) =>
            !mirroring
                ? noLiveView
                    ? $"Can't message {name} from this machine"
                    : $"Message {name} on the other machine…"
                : canType
                    ? $"Type into {name}'s terminal on the other machine…"
                    : canDeliver
                        ? $"Message {name}'s background job on the other machine — it reads this at its next turn…"
                        : $"Can't message {name}: no terminal or messaging socket this machine can reach";

        // The line at the top of a live view saying where what you send goes.
        // Pure and static for the same reason ComposerHintFor is, and it follows
        // the same two facts: the banner used to say "typed into its terminal"
        // for every live view, including a background job with no terminal at
        // all, while the composer directly below it said it would message the
        // job (CB-372).
        //
        // Written once, at the first paint, and that is safe: _canType and
        // _canDeliver are assigned only in TryUpgrade, which returns early once
        // _mirroring is set, so they cannot change after the banner is drawn —
        // the composer hint reads the same two fields and could not diverge from
        // it either.
        //
        // `empty` is CB-357's case: a session launched from another desktop is
        // drawn before anyone has spoken to it, and "mirrors its own
        // conversation" would describe a conversation that does not exist yet.
        // The where-it-goes half still follows the same two facts.
        internal static string LiveViewBannerFor(bool canType, bool canDeliver, string name, bool empty = false)
        {
            if (empty)
                return $"No messages yet in {name}. " + (canType
                    ? "The first one you type here goes into its terminal."
                    : canDeliver
                        ? "It has no terminal, so the first message you send is delivered to its background job "
                          + "and read at its next turn."
                        : "It has no terminal and no messaging socket this machine can reach, so messages you send can't be delivered.");

            var mirror = $"Live view: this panel mirrors {name}'s own conversation from "
                       + "the other machine, a few seconds behind. ";

            return canType
                ? mirror + "Messages you type are typed into its terminal."
                : canDeliver
                    ? mirror + "It has no terminal, so messages you send are delivered to its background job "
                      + "and read at its next turn."
                    : mirror + "It has no terminal and no messaging socket this machine can reach, so messages you send can't be delivered.";
        }

        // Whether the far session actually has an input line to type into.
        //
        // **The roster has always answered this and the hint ignored it.**
        // MirrorRosterEntry carries HasPane, and its own comment says why: "a
        // panel that offered a send it cannot deliver would be lying in the one
        // place it matters." Keying the hint on _mirroring alone did exactly
        // that — a live view was taken to mean a typable one, and on a headless
        // machine it never is.
        //
        // Seen on a real pair: the composer said "Type into
        // job-hunter-mac-mini's terminal" while the line directly above it read
        // "Sent as a message rather than typed … there is no input line to type
        // into." Both were on screen at once, and only one of them was true.
        private bool _canType;

        // Whether this machine can hand text to the far session's own
        // messaging socket when there is no pane to type into — CB-105's
        // second delivery path, for a background or agent-mode job that
        // never has a terminal at all. Read off the same roster entry
        // _canType is, and for the same reason _canType's own comment gives:
        // a hint that offered a send it cannot deliver would be lying in the
        // one place it matters.
        private bool _canDeliver;

        // In live view: every command that session can run, read off the far
        // machine's own disk by the Buddy sitting next to it — built-ins
        // included, because a mirrored send is typed into that CLI's input line
        // and its own handler runs it.
        //
        // In messaging mode: only what the far session said it can run, and
        // nothing until it has said so. A built-in genuinely cannot run over
        // that channel — measured, with /color coming back "I can't run /color
        // ... only the harness's own command handler can set" it — so offering
        // one would be offering something that quietly does nothing when
        // accepted. RemoteControlSessions.CommandsFor knows which of the two
        // answers it has.
        public IReadOnlyList<SlashCommand> SlashCommands =>
            RemoteControlSessions.CommandsFor(_account, _remoteName);

        // --- live view ---------------------------------------------------------

        private void OnMirrorChanged(string account)
        {
            // Every roster landing counts, whatever account it names. The link
            // raises this with the DEFAULT account only, because a socket is not
            // account-scoped — and a panel for a session under any other config
            // dir (~/.claude-board) filtered that out, so it never upgraded when
            // the roster landed and never noticed its session start waiting.
            // MirrorClientFor ignores the account too, so there is no other
            // account's roster to be confused with.

            // The roster landing is what makes the far machine knowable, so this
            // is the moment a panel opened before it can be told.
            OnUi(() =>
            {
                MachineChanged?.Invoke();
                TryUpgrade();
                RefreshReach();

                // The roster is what says the far session started or stopped
                // waiting, which is what decides whether to ask for a form.
                EnsurePromptPolling();
            });
        }

        // The banner turn this session inserted at the top of the live view, kept
        // so it can be rewritten in place rather than found by position.
        private ChatTurn? _banner;

        // Whether _banner was drawn over an empty window (CB-357), so a reach
        // change rewrites it in the same voice instead of claiming a mirror.
        private bool _bannerEmpty;

        public event Action? ComposerHintChanged;

        // What the far session can do changes after the panel has upgraded - it
        // gains a pane, a messaging socket comes or goes - and the roster says so
        // on its next landing. TryUpgrade reads it once and returns early after
        // that, so the banner and the composer hint went on saying what had been
        // true at the upgrade until the app restarted (CB-379). A stale "can't" is
        // the worse half of that: it stops people trying.
        //
        // Re-read on every roster landing rather than on reopening the panel,
        // because the roster arrives whether or not a panel is open. Says nothing
        // when nothing it shows has changed.
        private string BannerText() => _isMuse
            ? MuseBannerFor(_canDeliver, FarTitle, _bannerEmpty, _museTask)
            : LiveViewBannerFor(_canType, _canDeliver, FarTitle, _bannerEmpty);

        private void RefreshReach()
        {
            if (_disposed || !_mirroring) return;

            var state = RemoteControlSessions.MirrorStateFor(_account, _remoteName);
            // One guard: only an entry that is actually in the roster counts, and
            // anything else means "change nothing". Available is returned with an
            // entry today, but that is StateFor's property, not this method's, and a
            // future change to it should be a quiet no-op here rather than a
            // NullReferenceException on the UI thread.
            if (state is not { Availability: RemoteMirrorClient.MirrorAvailability.Available, Entry: { } entry }) return;

            var canType = entry.HasPane;
            var canDeliver = entry.CanDeliver ?? false;
            if (canType == _canType && canDeliver == _canDeliver) return;

            _canType = canType;
            _canDeliver = canDeliver;

            if (_banner is not null) _banner.Text = BannerText();

            ComposerHintChanged?.Invoke();
            RaiseReadOnlyIfChanged();
        }

        private void TryUpgrade()
        {
            if (_disposed || _mirroring) return;

            var state = RemoteControlSessions.MirrorStateFor(_account, _remoteName);

            if (state.Availability == RemoteMirrorClient.MirrorAvailability.Unavailable)
            {
                SayNoLiveView();
                return;
            }

            if (state.Availability != RemoteMirrorClient.MirrorAvailability.Available) return;
            if (state.Entry is not { } entry) return;

            var client = RemoteControlSessions.MirrorClientFor(_account);
            if (client is null) return;

            _mirroring = true;
            _canType = entry.HasPane;
            _canDeliver = entry.CanDeliver ?? false;
            _isMuse = string.Equals(entry.Cli, MirrorProtocol.CliMuse, StringComparison.OrdinalIgnoreCase);
            _museTask = _isMuse && entry.Muse is { } m && m.Kind != MirrorProtocol.MuseKindChat;
            RaiseReadOnlyIfChanged();
            _format = CliChatFormat.For(entry.Cli.Equals(MirrorProtocol.CliGrok, StringComparison.OrdinalIgnoreCase)
                ? SessionSource.Grok
                : entry.Cli.Equals(MirrorProtocol.CliCodex, StringComparison.OrdinalIgnoreCase)
                    ? SessionSource.Codex : SessionSource.ClaudeCode);

            client.Delivered += OnDelivered;
            client.Failed += OnMirrorFailed;

            // Only if somebody is actually looking. A handshake that lands while
            // every panel is closed switches the mode and stops there; the next
            // PanelOpened reads the tail, which by then is the current one
            // anyway.
            if (!_panelOpen) return;

            // Said before the fetch rather than after, because the fetch is the
            // part that takes time. The opening line is "Checking whether a live
            // view … is available", and leaving that on screen for the whole
            // transfer showed a user the exact sentence that meant failure an
            // hour earlier — they reported a working transfer as "no live view"
            // twice, which is a wording bug rather than a mirror one.
            //
            // Not a problem to clean up afterwards: the window that ends this
            // wait clears the history outright and replaces it with the far
            // conversation, so this line goes with it.
            if (!_painted) Note(FetchingNote(FarTitle));

            // Started here rather than inside OpenAsync so the indicator covers
            // the whole wait the user experiences, including the part where the
            // frame is still queued on this machine's own relay. That queueing
            // was eight minutes once (CB-56), and a spinner that only began when
            // the frame finally went out would have shown nothing for the part
            // that most needed explaining.
            BeginWait();

            // Observed rather than dropped: a fire-and-forget task that faults
            // is invisible, and the panel would sit on "fetching" with nothing
            // anywhere saying why (CB-306).
            Observe(client.OpenAsync(_remoteName));
        }

        // Every fire-and-forget call into the client goes through here, so a
        // fault is logged under the same open-threw line wherever it came from
        // (open, reopen or close).
        private void Observe(Task task) => _ = task.ContinueWith(
            t => Log("open-threw",
                $"n={_remoteName} {t.Exception?.GetBaseException().GetType().Name}: "
              + t.Exception?.GetBaseException().Message),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

        // The sink for this session's own log lines; MirrorLog.Say in the app,
        // a capture in a test. Same shape as RemoteMirrorServer.GapLog.
        internal Action<string, string> Log { get; set; } = (what, detail) => MirrorLog.Say(what, detail);

        // --- where this conversation actually is ----------------------------

        // See IRemoteChatMachine. Read through on demand rather than cached,
        // because the roster usually answers after the panel is already open and
        // a cached null would stay null until something else happened to
        // refresh it.
        // **Straight off the roster now, where it used to be parsed back out of
        // a relay's tmux session name.** That parse was the third of the three
        // couplings this transport had to break, and it was the fiddliest: one
        // account's name is a prefix of another's the moment somebody has
        // `.claude` and `.claude-board`, so it could answer confidently and
        // wrongly. A direct link records who served each session, and who served
        // it *is* the machine it is on.
        public string? MachineName =>
            RemoteControlSessions.MirrorClientFor(_account)?.RelayFor(_remoteName);

        public event Action? MachineChanged;

        // How the far session is named to a person: its title, never the route
        // ("sid:b5e36eef-…") the link addresses it by, and with the machine it is
        // on when that is known ("lawyer-search on Warrens-Mac-mini"). Every
        // string this panel shows uses these; the route is for the wire and the
        // log, and a person reading "sid:b5e36eef…'s terminal" cannot tell which
        // session it means.
        internal string FarTitle
        {
            get
            {
                var title = FarTitleFromRoster();
                if (string.IsNullOrWhiteSpace(title)) title = _displayName;
                return IsRoute(title) ? "that session" : title;
            }
        }

        private string? FarTitleFromRoster() =>
            RemoteControlSessions.MirrorFor(_account, _remoteName)?.Name is { Length: > 0 } name && !IsRoute(name)
                ? name : null;

        internal string FarName => MachineName is { Length: > 0 } machine ? $"{FarTitle} on {machine}" : FarTitle;

        // The title the panel names the far session by, for tests that compare the
        // wording it builds from it.
        internal string FarTitleForTests => FarTitle;

        // "the other machine", when the roster has not said which.
        internal string FarMachine => MachineName is { Length: > 0 } machine ? machine : "the other machine";

        internal static bool IsRoute(string? name) =>
            string.IsNullOrWhiteSpace(name) || name.StartsWith("sid:", StringComparison.OrdinalIgnoreCase);

        // --- the wait, while it is happening --------------------------------

        // See IRemoteChatFetchWait. Set immediately before the fetch and cleared
        // however it ends, including the failure paths, because a spinner left
        // running after a transfer gave up is a worse lie than no spinner.
        private DateTimeOffset? _waitingSince;

        public DateTimeOffset? WaitingSince => _waitingSince;

        public string WaitingFor => $"{FarTitle}'s conversation";

        public event Action? WaitChanged;

        // Both hop to the UI thread (CB-306). WaitChanged drives ChatPanel's
        // FetchWaitBox, and OnDelivered / OnMirrorFailed arrive on a pool thread
        // because RemoteMirrorClient awaits with ConfigureAwait(false). Ending
        // the wait inline there threw InvalidOperationException out of the
        // client's open, which skipped the window paint and the watch renewal
        // and left the panel on "fetching" for good. Doing the hop here keeps
        // _waitingSince confined to the UI thread and honours the
        // IRemoteChatSession contract that events arrive there.
        private void BeginWait() => OnUi(() =>
        {
            _waitingSince = DateTimeOffset.Now;
            WaitChanged?.Invoke();
        });

        private void EndWait() => OnUi(() =>
        {
            if (_waitingSince is null) return;

            _waitingSince = null;
            WaitChanged?.Invoke();
        });

        // How long it has been, in words, for the indicator above the turns.
        //
        // Pure and static so the wording is a unit test rather than a
        // screenshot, the same arrangement FetchingNote is under.
        //
        // **Seconds all the way to a minute, then minutes and seconds.** The
        // measured waits are 3–4 minutes, so a counter that only showed whole
        // minutes would sit unchanged for sixty seconds at exactly the moment
        // somebody is deciding whether it has hung — which is the entire failure
        // this indicator exists to prevent.
        internal static string WaitLabel(TimeSpan elapsed, string what)
        {
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

            var when = elapsed.TotalSeconds < 60
                ? $"{(int)elapsed.TotalSeconds}s"
                : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";

            return $"Fetching {what} — {when}";
        }

        // The second line, which is the one that stops a normal wait reading as
        // a fault. Fixed rather than counting down: an estimate that ran out
        // while the transfer was still going would be the same broken promise
        // as the "about a minute" this project has already had to correct once.
        //
        // It said "these usually take three or four minutes" until CB-238. That
        // was measured over the relay, whose model retyped every piece by hand,
        // and the relay is gone (937de9ec). Nothing has timed the direct link,
        // so this now says where the conversation is coming from rather than
        // quoting a duration measured on a transport that no longer exists.
        internal const string WaitHint = $"coming over the link from {Brand.DisplayName} on the other machine";

        // Named for the same reason the refusals are: a line a user reads while
        // nothing appears to be happening has to say that something is.
        //
        // **It promises no duration, on purpose.** CB-54 found "a minute" wrong
        // over the relay, where a window measured 7m 15s because the relay's
        // model retyped each piece by hand, and replaced it with "several
        // minutes" and that reason. The relay went in 937de9ec, and CB-238
        // removed the reason, which described a mechanism that no longer
        // exists. The direct link has not been timed, and quoting the relay's
        // number for it would be the same wrong-number bug in the other
        // direction. The WaitLabel counter shows the real elapsed time instead.
        internal static string FetchingNote(string remoteName) =>
            $"Found a live view of {remoteName} — fetching its conversation from {Brand.DisplayName} "
          + "on the other machine.";

        private void SayNoLiveView()
        {
            if (_saidNoLiveView) return;
            _saidNoLiveView = true;

            // Until CB-238 this said the panel "stays a messaging channel" whose
            // replies were "written for you". That channel was the relay, which
            // is gone (937de9ec): a session the far Buddy cannot show cannot be
            // written to from here either (see NoWayToSendNote).
            Note(NoLiveViewNote(FarTitle));

            // The placeholder still invited a message at this point, and the send
            // then ended in NoWayToSendNote (CB-380). Once the far Buddy has
            // answered no, it says so; while it is still being asked it stays
            // "Message ...", which is fair. Raised on the UI thread, like the note.
            ComposerHintChanged?.Invoke();
        }

        // Said once, when the far Buddy has answered that it cannot show this
        // session. Named so the wording is a unit test, like FetchingNote.
        internal static string NoLiveViewNote(string remoteName) =>
            $"No live view: {Brand.DisplayName} on the other machine lists {remoteName} but can't show "
          + "its conversation, so there's nothing to read or type into here.";


        private void OnDelivered(RemoteMirrorClient.MirrorRows rows)
        {
            if (!rows.Name.Equals(_remoteName, StringComparison.OrdinalIgnoreCase)) return;

            EndWait();

            // Already parsed, on the machine that had the file.
            //
            // The far Buddy runs the same ChatTranscript this app uses locally
            // and sends the turns rather than the rows — see MirrorProtocol's
            // note on why, which is that the rows cost ten to thirty times as
            // much to relay as the turns they produce. So there is nothing to
            // parse here, only turns to adopt.
            var mapped = MirrorProtocol.AdoptTurns(rows.Turns);

            OnUi(() =>
            {
                if (_disposed) return;

                // CB-521: rows already held that now carry a picture. Nothing is added or thrown away.
                if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Replace)
                {
                    ReplaceMuseRows(rows.From, mapped);
                    return;
                }

                if (!TrackMuseRows(rows, mapped)) return;   // a gap: none of these rows are added
                ShowPictures(mapped);

                if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Window)
                {
                    _history.Clear();
                    _seen.Clear();
                    _pending = null;

                    foreach (var row in mapped)
                    {
                        if (row.Key is not null && !_seen.Add(row.Key)) continue;

                        // CB-356: a far side that sent the boundary and the
                        // summary as separate turns still draws one row.
                        if (CompactionNote.AbsorbIntoLast(_history, row.Turn) is not null) continue;

                        _history.Add(row.Turn);
                    }

                    Trim();

                    // Said once, at the top of the real conversation, so nobody
                    // mistakes a mirror for a chat thread and wonders why their
                    // half of it is missing.
                    _bannerEmpty = mapped.Count == 0;
                    _banner = new ChatTurn
                    {
                        Role = ChatRole.System,
                        IsComplete = true,
                        Text = BannerText()
                    };
                    _history.Insert(0, _banner);

                    _painted = true;

                    HistoryReplaced?.Invoke();
                    return;
                }

                foreach (var row in mapped)
                {
                    if (row.Key is not null && !_seen.Add(row.Key)) continue;

                    // CB-356: the summary arriving a batch after its boundary
                    // folds into the boundary's row.
                    if (CompactionNote.AbsorbIntoLast(_history, row.Turn) is { } merged)
                    {
                        TurnUpdated?.Invoke(merged);
                        continue;
                    }

                    if (Reconcile(row.Turn)) continue;

                    Add(row.Turn);
                }
            });
        }

        // CB-521: which far rows the panel's turns are, by the far chat's own numbering. A Muse chat is
        // numbered by row, so a row that gains a picture later can be found by its index and updated where it
        // stands. Only kept for a Muse chat.
        private long _museFrom;
        private readonly List<ChatTurn> _museTurns = new();

        // False when the rows do not follow on from what the panel holds: the caller adds none of them, and the
        // tail has been asked for again, so the next window replaces the panel's rows.
        private bool TrackMuseRows(RemoteMirrorClient.MirrorRows rows, List<MirrorProtocol.MirroredRow> mapped)
        {
            if (!_isMuse) return true;

            if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Window)
            {
                _museFrom = rows.From;
                _museTurns.Clear();
                _museLater.Clear();   // renumbered: what was announced for old indexes means nothing now
            }
            else if (rows.From != _museFrom + _museTurns.Count)
            {
                // A gap: rows this panel never saw. Start again from the tail rather than guess.
                if (RemoteControlSessions.MirrorClientFor(_account) is { } client) Observe(client.OpenAsync(_remoteName));
                return false;
            }

            _museTurns.AddRange(mapped.Select(m => m.Turn));
            return true;
        }

        private void ReplaceMuseRows(long from, List<MirrorProtocol.MirroredRow> mapped)
        {
            if (!_isMuse) return;

            for (var i = 0; i < mapped.Count; i++)
            {
                if (mapped[i].Picture is not { Length: > 0 } id) continue;
                var at = from + i - _museFrom;
                if (at >= _museTurns.Count) continue;   // newer than anything held: the tail will bring it
                if (at < 0)
                {
                    // Older than anything this panel holds yet. If an older page is on its way in (the client has moved
                    // its offset and the panel has not yet inserted the page) the row is about to exist, so the picture
                    // is remembered and applied when the page is in; if not, it is simply older than what is shown.
                    if (_museLater.Count >= MuseLaterLimit) _museLater.RemoveAt(0);
                    _museLater.Add((from + i, id));
                    continue;
                }
                if (_museTurns[(int)at].ImageBytes is null) Observe(FetchPictureAsync(_museTurns[(int)at], id));
            }
        }

        private const int MuseLaterLimit = 64;
        private readonly List<(long Index, string Id)> _museLater = new();

        // After an older page went in: the pictures that were announced for its rows while it was on its way.
        private void DrainMuseLater()
        {
            for (var i = _museLater.Count - 1; i >= 0; i--)
            {
                var at = _museLater[i].Index - _museFrom;
                if (at < 0 || at >= _museTurns.Count) continue;   // still older than what is held; kept for a later page
                if (_museTurns[(int)at].ImageBytes is null) Observe(FetchPictureAsync(_museTurns[(int)at], _museLater[i].Id));
                _museLater.RemoveAt(i);
            }
        }

        // CB-521: a far Muse turn names its picture by id; the bytes are fetched once, off the UI thread, and
        // put on the turn when they arrive. A picture that does not arrive leaves the turn's text as it is.
        //
        // CB-552: any far turn, not only a Muse one. A Claude Code, Codex or Grok reply that names an image, or a
        // Read result that carries one, arrives with the same `i`, and the bytes come from the machine that owns
        // the file: this side is never given the path as anything but link text, so it cannot read its own disk
        // by mistake. A far Buddy too old to send `i` on a CLI row sends none, and the row is text as before.
        private void ShowPictures(IEnumerable<MirrorProtocol.MirroredRow> rows)
        {
            foreach (var row in rows)
                if (row.Picture is { Length: > 0 } id) Observe(FetchPictureAsync(row.Turn, id));
        }

        private async Task FetchPictureAsync(ChatTurn turn, string id)
        {
            if (RemoteControlSessions.MirrorClientFor(_account) is not { } client) return;
            if (await client.FetchMuseMediaAsync(_remoteName, id).ConfigureAwait(false) is not { } bytes) return;
            OnUi(() => { if (!_disposed) turn.ImageBytes = bytes; });
        }

        private void OnMirrorFailed(string name, string why)
        {
            if (!name.Equals(_remoteName, StringComparison.OrdinalIgnoreCase)) return;

            EndWait();

            OnUi(() =>
            {
                if (_disposed) return;

                // Nothing of the failed transfer is shown — not a partial
                // window, not the messaging-channel version of it. The whole
                // reason this feature exists is that a plausible-looking second
                // draft is indistinguishable from the real thing once it is on
                // screen, and quietly substituting one at the exact moment
                // integrity failed would be the worst possible time to do it.
                // There used to be a second wording here, naming the prompt a
                // stuck relay was waiting on. The relay is gone (CB-238), and
                // the table it read was never filled by anything else, so it
                // could not be reached.
                Note($"Couldn't verify {FarTitle}'s transcript — {why}. Showing nothing rather "
                     + "than something altered; close and reopen the panel to try again.");
            });
        }

        // --- backlog -------------------------------------------------------------

        // Claimed in both modes, answered honestly in each. In messaging mode
        // there is nothing older to fetch and this is false forever, which is
        // what keeps a "loading older messages" spinner off a conversation that
        // has no history to load — the panel asks before every fetch.
        public bool HasMore =>
            _mirroring && RemoteControlSessions.MirrorClientFor(_account)?.HasMore(_remoteName) == true;

        public async Task<bool> LoadOlderAsync(CancellationToken ct)
        {
            if (!HasMore) return false;

            var client = RemoteControlSessions.MirrorClientFor(_account);
            if (client is null) return false;

            var turns = await client.LoadOlderAsync(_remoteName).ConfigureAwait(true);
            if (turns is null) return false;

            var mapped = MirrorProtocol.AdoptTurns(turns);

            var older = new List<ChatTurn>();

            foreach (var row in mapped)
            {
                if (row.Key is not null && !_seen.Add(row.Key)) continue;
                older.Add(row.Turn);
            }

            var at = AfterBanner(_history);

            // CB-356: a page that ends on a compaction boundary whose summary is
            // already the first conversation turn shown. The shown turn takes the
            // boundary's numbers and the page's copy is not inserted.
            if (CompactionNote.AdoptAcrossSeam(older, _history, at) is { } adopted)
                TurnUpdated?.Invoke(adopted);

            if (older.Count == 0)
            {
                // A page that parsed to nothing but moved the offset is not the
                // end — the window can be entirely tool results. Same rule as
                // LocalCliChatSession: the answer is whether there is more to
                // ask for, not whether this page had anything in it.
                return HasMore;
            }

            _history.InsertRange(at, older);
            ShowPictures(mapped);
            if (_isMuse)
            {
                _museTurns.InsertRange(0, mapped.Select(m => m.Turn));
                _museFrom = client.BacklogOf(_remoteName);
                DrainMuseLater();
            }

            HistoryPrepended?.Invoke(older.Count);
            return true;
        }

        // Where older turns go: after the live-view banner, which is the one
        // thing that stays at the top, since it describes the panel rather than a
        // moment in the conversation. Pure, so both arms are a unit test.
        internal static int AfterBanner(IReadOnlyList<ChatTurn> history) =>
            history.Count > 0 && history[0].Role == ChatRole.System ? 1 : 0;

        public event Action? HistoryReplaced;

        public event Action<int>? HistoryPrepended;

        // --- sending -------------------------------------------------------------

        // Excluded from coverage for its last line, which nothing may execute:
        // reaching it means remote control is on, and SendThroughRelayAsync then
        // starts a live Claude Code session on another machine and types into it.
        // There is no arrangement of settings that makes that inert, so the only
        // honest way to leave this line unrun is not to measure it.
        //
        // Everything it decides first is still asserted — see
        // RemoteControlChatSessionTurnTests, which drives this method with remote
        // control off and checks that the typed turn stays on screen with the
        // refusal underneath. Those assertions run; they are simply not counted.
        [ExcludeFromCodeCoverage]
        public async Task<ChatSendOutcome> SendAsync(string text)
        {
            // The user's own turn is added here rather than by the panel, so one
            // thing owns the transcript and a send that fails leaves the message
            // on screen with an explanation under it rather than a ghost. Same
            // reasoning as OpenClawChatSession's.
            var mine = new ChatTurn { Role = ChatRole.User, Text = text, IsComplete = true };
            Add(mine);

            if (!PeerLinkOn)
            {
                Note(RemoteControlOffNote);
                return ChatSendOutcome.Failed;
            }

            if (_mirroring && _isMuse) return await SendMuseAsync(mine, text).ConfigureAwait(true);

            if (_mirroring)
            {
                return await SendTypedAsync(mine, text).ConfigureAwait(true);
            }

            // **No live view means no way to send, and that is a real loss
            // rather than an oversight.** The relay used to answer here: a
            // session it could see but not mirror still took a message, handed
            // to its model as text. That channel went with the relay, and
            // nothing on a direct link replaces it — the link types into the far
            // session's own input line, which needs a pane to type into.
            //
            // Said plainly rather than left as a dead composer. A message that
            // vanishes with no explanation is the failure this panel has spent
            // six tickets learning not to produce.
            Note(NoWayToSendNote(FarTitle));
            return ChatSendOutcome.Failed;
        }

        // CB-306: a slash line typed into this panel.
        //
        // A far Buddy that sent route kinds understands the slash flag, so the
        // line goes to it as one and it decides, on the machine that owns the
        // session, whether to type it, run it as a control request or refuse.
        // That works with or without a live view: a job reached by a bridge has
        // none and can still have its colour set.
        //
        // An older far Buddy ignores the flag and would type the line as plain
        // text. In a live view with a pane that is exactly what a slash line
        // has always done, so it takes the ordinary typed send. Without one
        // there is nothing to type into, and the line is refused with a note rather than
        // sent as a message the far model would read as prose.
        public async Task<ChatSendOutcome> RunSlashAsync(string line)
        {
            // A command is a line whose first token is a name the far session's
            // CLI knows. `/tmp/x.log`, `/` and an unknown word are ordinary
            // messages and go exactly as they would without this method — never
            // refused, because the person was not typing a command. The far
            // roster lists Unavailable commands too, so "known" means known,
            // not "runnable".
            var client = RemoteControlSessions.MirrorClientFor(_account);
            var entry = client is null ? null : RemoteControlSessions.MirrorFor(_account, _remoteName);
            if (client is null || entry is null
                || !SlashRouting.NamesKnownCommand(line, RemoteControlSessions.CommandsFrom(entry).Select(c => c.Name)))
                return await SendAsync(line).ConfigureAwait(true);

            var mine = new ChatTurn { Role = ChatRole.User, Text = line, IsComplete = true };

            if (!PeerLinkOn)
            {
                Add(mine);
                Note(RemoteControlOffNote);
                return ChatSendOutcome.Failed;
            }

            if (!RemoteControlSessions.SpeaksSlash(entry))
            {
                // A live view that can type is where a slash line has always
                // worked. SendAsync adds the turn itself, so this arm must not
                // first. A transcript-only view cannot type, and falling to the
                // message path would hand the far model the line as prose.
                if (_mirroring && _canType) return await SendAsync(line).ConfigureAwait(true);

                Add(mine);
                Note(OldFarBuddyNote(FarTitle));
                return ChatSendOutcome.Failed;
            }

            Add(mine);

            var outcome = await client.SendInputDetailedAsync(_remoteName, line, slash: true).ConfigureAwait(true);
            return ApplySlashOutcome(mine, line, outcome);
        }

        // The panel's reaction to what the far machine said, pure enough to be
        // driven from a test with a hand-built outcome.
        internal ChatSendOutcome ApplySlashOutcome(ChatTurn mine, string line, RemoteMirrorClient.InputOutcome outcome)
        {
            if (outcome.Error == MirrorProtocol.ErrNoReply)
            {
                Note(NoReplyNote(FarTitle));
                return ChatSendOutcome.Sent;
            }

            if (outcome.Error is not null)
            {
                Note(TypingRefusal(outcome.Error, FarTitle, outcome.Why));
                return ChatSendOutcome.Failed;
            }

            switch (outcome.Via)
            {
                case MirrorProtocol.ViaRefused:
                    var name = SlashRouting.Split(line)?.Name ?? line;
                    Note(SlashRouting.RefusalNote(name, outcome.Why ?? "it can't run on that machine", MachineName, endHint: true));
                    return ChatSendOutcome.Failed;

                case MirrorProtocol.ViaControl:
                    // The far CLI's verdict (CB-306's product-readiness
                    // round). Only "done" is a success; anything else,
                    // including no verdict from an older far Buddy, is
                    // delivered without an answer and said as that.
                    Note(outcome.Verdict == MirrorProtocol.VerdictDone
                        ? SlashRanNote(line, FarTitle)
                        : SlashUnconfirmedNote(line, FarTitle));
                    return ChatSendOutcome.Sent;

                default:
                    // Typed: it went in through the input line, so the far
                    // transcript will echo it and Echoes reconciles that.
                    _pending = mine;
                    _pendingText = line.Trim();
            _pendingAlt = null;
                    _pendingAt = DateTimeOffset.Now;
                    _ = WatchForDialogAfterSlashAsync();
                    return ChatSendOutcome.Sent;
            }
        }

        internal static string SlashRanNote(string line, string remoteName) =>
            $"Done: {line.Trim()} on {remoteName}.";

        internal static string SlashUnconfirmedNote(string line, string remoteName) =>
            $"Sent {line.Trim()} to {remoteName} over Remote Control — no confirmation yet.";

        internal static string OldFarBuddyNote(string remoteName) =>
            $"Not sent: {remoteName} is on a version of {Brand.DisplayName} that can't run slash commands "
          + "without a live view of the session. Update it, or open the session in a terminal there.";

        // Said when there is a session on screen and no way to reach it.
        //
        // Names the actual condition — no live view — rather than blaming the
        // network, because the fix is on the far machine and this is the only
        // place that will ever say so.
        internal static string NoWayToSendNote(string remoteName) =>
            $"No live view of {remoteName}, so there is nothing to type into. {Brand.DisplayName} can "
          + "show and reply to a session running under tmux on the other machine; this one "
          + "isn't, so it can be listed but not written to.";

        // Named so the wording is reachable from a test even though the method
        // that says it is not measured: a refusal that does not name the setting
        // to turn on is a dead end for whoever reads it.
        internal const string NotConnectedNote =
            $"Not connected to {Brand.DisplayName} on the other machine right now. Check the link in "
          + "Settings, then try again.";

        // Said when the direct link has no client to send through. It named a
        // relay session until CB-238; there has been no relay since 937de9ec,
        // and the only thing that can be missing here is the link itself.
        internal const string RemoteControlOffNote =
            "Remote sessions are switched off. Turn on \"Show sessions from other machines\" in Settings.";

        // The live-view send: typed into the far session's terminal by the Buddy
        // beside it. The far transcript will produce this message back, because
        // it went in through the input line — which is exactly what makes slash
        // commands work, and why the echo has to be reconciled rather than shown
        // twice.
        private async Task<ChatSendOutcome> SendTypedAsync(ChatTurn mine, string text)
        {
            var client = Link();
            if (client is null)
            {
                Note(NotConnectedNote);
                return ChatSendOutcome.Failed;
            }

            // Marked pending after Add, never before: Add runs every turn
            // through Reconcile, and setting this first would make the message
            // match itself and vanish on the spot.
            _pending = mine;
            _pendingText = text.Trim();
            _pendingAlt = null;
            _pendingAt = DateTimeOffset.Now;

            var outcome = await client.SendInputDetailedAsync(_remoteName, text).ConfigureAwait(true);

            if (outcome.Error is null)
            {
                // Delivered over the messaging channel rather than typed.
                // _pending stays set exactly as it does for a typed send —
                // there is no ack on this wire either way, only the far
                // transcript's own next turn, and Echoes already knows how
                // to recognise this message coming back through it, the same
                // way it already does for the old relay fallback's
                // cross-session-message tag.
                if (string.Equals(outcome.Via, MirrorProtocol.ViaMessage, StringComparison.Ordinal))
                    Note(DeliveredRemotelyNote(FarTitle, outcome.AgentStatus));

                // CB-414: a slash command can open a menu that never sets "waiting".
                if (text.TrimStart().StartsWith('/')) _ = WatchForDialogAfterSlashAsync();

                return ChatSendOutcome.Sent;
            }

            // No terminal to type into is a missing mechanism, not a refusal, and
            // the messaging channel this panel used before it upgraded still
            // works. Refusing here made a live view *cost* the user the ability
            // to send — strictly worse than not having mirrored at all — and on
            // a headless machine, where a session runs in a plain tty rather
            // than under tmux, that is the ordinary case and not an edge one.
            //
            // **There used to be a fallback here and there is not any more.**
            // ErrNoPane — the far session is not in a tmux pane — was answered
            // by handing the text to that session as a message through the
            // relay. The relay is gone, and nothing on a direct link replaces
            // it: typing needs an input line to type into.
            //
            // The refusal below names which of the four codes came back, which
            // is the whole of what is left to say. Three of them are things to
            // change on the other machine and one is a locked door: ErrReplyOff
            // is that machine's owner having switched replying off, and a
            // request arriving over a wire does not change it.
            // No reply in time is not a refusal (CB-406): the far side may well
            // have typed it — CB-403's proof C measured exactly that — so the
            // pending turn stays to be settled by the far transcript, the box
            // is cleared like any send (the text is in the bubble above), and
            // the note says to look before sending it again.
            if (outcome.Error == MirrorProtocol.ErrNoReply)
            {
                Note(NoReplyNote(FarTitle));
                return ChatSendOutcome.Sent;
            }

            _pending = null;

            Note(TypingRefusal(outcome.Error, FarTitle, outcome.Why));
            return ChatSendOutcome.Failed;
        }

        // CB-521: a Muse chat's send switch is the far desktop's, and the near panel is read-only while
        // it is off.
        internal static string MuseSendOffNote(string name) =>
            $"Replying from Orbweaver is off on {name}'s machine. Turn it on there, or reply in the Muse app.";

        // A send to another desktop's Muse chat. That desktop runs it under its own switch and its own
        // confirm rule, so this side only reports. Never retried here: a send that got no answer in
        // time, or that the far side could not confirm, says to check before sending again. The far
        // desktop's thread adds the unconfirmed note to the chat itself, so it arrives with the rows.
        private async Task<ChatSendOutcome> SendMuseAsync(ChatTurn mine, string text)
        {
            if (_museTask)
            {
                Note(RemoteMirrorServer.MuseTaskNote);
                return ChatSendOutcome.Failed;
            }

            if (!_canDeliver)
            {
                Note(MuseSendOffNote(FarTitle));
                return ChatSendOutcome.Failed;
            }

            var client = RemoteControlSessions.MirrorClientFor(_account);
            if (client is null)
            {
                Note(NotConnectedNote);
                return ChatSendOutcome.Failed;
            }

            _pending = mine;
            _pendingText = text.Trim();
            _pendingAlt = null;
            _pendingAt = DateTimeOffset.Now;

            var outcome = await client.SendInputDetailedAsync(_remoteName, text).ConfigureAwait(true);

            if (outcome.Error is null || outcome.Error == MirrorProtocol.ErrMuseUnconfirmed)
                return ChatSendOutcome.Sent;

            if (outcome.Error == MirrorProtocol.ErrNoReply)
            {
                Note(MuseSend.UnconfirmedNote);
                return ChatSendOutcome.Sent;
            }

            _pending = null;
            Note(TypingRefusal(outcome.Error, FarTitle, outcome.Why));
            return ChatSendOutcome.Failed;
        }

        // What a send that got no answer in time says: not that it failed.
        internal static string NoReplyNote(string remoteName) =>
            $"{remoteName}'s machine didn't answer in time, so this may have been delivered. "
            + "Check the conversation before sending it again.";

        // What the panel says when a message was handed to a background
        // job's own messaging socket rather than typed into a terminal —
        // CB-105's second delivery path.
        //
        // There is no ack on the wire this rides — MirrorProtocol's own note
        // says why: a successful hand-off only ever means "accepted for
        // delivery". So this is exactly as provisional as the ordinary
        // typed-echo wait: the transcript itself is still what settles the
        // pending turn, once that session's own next turn writes the row.
        internal static string DeliveredRemotelyNote(string remoteName, string? agentStatus) =>
            agentStatus == "working"
                ? $"Handed to {remoteName}. It's mid-turn and will read this when that turn ends — "
                  + "the message shows here once it has."
                // CB-400: waiting means a screen that has to be closed or answered at
                // its terminal; Claude Code queues the message behind it, and "next
                // turn" would promise one that is not coming until that is done.
                : agentStatus == "waiting"
                    ? $"Handed to {remoteName}, but it is showing a screen that has to be closed or answered in its terminal first. "
                      + "It will read this once that is done."
                : $"Handed to {remoteName} for its next turn. It arrives as a message from {Brand.DisplayName}, "
                  + "not keystrokes, so built-in slash commands won't run.";

        // What a refused keystroke says, as a function of the code that came
        // back rather than as a switch buried in the send.
        //
        // Worth having on its own because each of these is about a different
        // machine's state and only the person reading it can act: three of them
        // are things to change *over there*, and the last one is the arm that
        // runs when the far machine is newer than this one. A blank or a code
        // number on screen would be the worst outcome of the four, and it is the
        // only arm nothing else can produce.
        internal static string TypingRefusal(string? errCode, string remoteName, string? detail = null) =>
            errCode switch
            {
                // CB-307 addendum: the far terminal is on a dialog or some
                // other screen, so typing would have pressed keys on it. Says
                // what the far side saw, and what to do, which is the one thing
                // only the person at that terminal can.
                // CB-527: a teammate's view gets its own sentence, naming the
                // teammate and the way back (TypingGate.TeammateViewWhy).
                MirrorProtocol.ErrNotAtPrompt when detail is not null
                    && detail.StartsWith(TypingGate.TeammateViewOpen, StringComparison.Ordinal)
                    && detail.EndsWith(TypingGate.TeammateViewClose, StringComparison.Ordinal) =>
                    $"{remoteName}'s terminal is showing teammate "
                    + detail[TypingGate.TeammateViewOpen.Length..^TypingGate.TeammateViewClose.Length]
                    + $"'s view, not the lead. {TypingGate.TeammateViewWayBack} there, then send again. Nothing was typed.",

                // CB-554 reopened: typed into a pane too short to read, and it never arrived.
                // Nothing to answer and nothing to resize: the sentence says what happened.
                MirrorProtocol.ErrNotAtPrompt when detail == TypingGate.UnconfirmedWhy =>
                    $"Sent, but {remoteName}'s terminal did not take it as a message. It may be showing something "
                    + "other than its prompt, such as history search or the transcript view. Nothing more is typed there until it changes.",
                MirrorProtocol.ErrNotAtPrompt when detail == TypingGate.LatchedWhy =>
                    $"Not sent: the last message sent to {remoteName} did not arrive, so nothing more is typed there until its terminal changes.",

                MirrorProtocol.ErrNotAtPrompt =>
                    $"{remoteName}'s terminal isn't at its prompt"
                    + (string.IsNullOrWhiteSpace(detail) ? "" : $" — {detail}")
                    + ". Nothing was typed; answer that screen in the terminal and send again.",

                MirrorProtocol.ErrReplyOff =>
                    $"{remoteName}'s machine has replying to sessions switched off, so nothing was typed. "
                    + "That is its own setting, and it has to be turned on over there.",

                // CB-521: a Muse send. The far desktop holds the sign-in and the one send switch, so
                // each answer is in its own words where it has them.
                MirrorProtocol.ErrMuseSendOff =>
                    MuseSendOffNote(remoteName),
                MirrorProtocol.ErrMuseRefused =>
                    string.IsNullOrWhiteSpace(detail) ? MuseSend.RefusedNote : detail,
                MirrorProtocol.ErrMuseUnconfirmed =>
                    MuseSend.UnconfirmedNote,

                // No longer reached from a mirrored send: CB-43 routes this code
                // to the messaging channel instead (see FallsBackToMessaging),
                // so what a user sees for a pane-less session is
                // SentAsMessageNote. Kept because this is a general mapping from
                // code to wording rather than one call site's switch, and the
                // generic arm below would be a worse answer for a caller that
                // does hand it this code.
                // Says "a terminal Buddy can type into" rather than naming
                // tmux. Since CB-79 that is iTerm2 and Terminal.app as well,
                // and the old wording sent at least one user looking for a
                // tmux setting they did not want and did not need — for a
                // session that was in an ordinary iTerm2 window all along.
                //
                // The far machine's own reason cannot be read from here: this
                // maps a code, and the code is all that crosses the wire.
                // Built from the same phrase every local refusal uses, so a
                // user who has learned to recognise one answer does not have
                // to learn a second because the session is on another machine.
                MirrorProtocol.ErrNoPane =>
                    $"{remoteName}'s terminal {TerminalTyping.CantTypePhrase} on the other "
                    + "machine, so there is nowhere to type without bringing its window forward.",

                // The terminal was found and refused. Almost always one of two
                // things, and both are worth naming because neither is
                // guessable from "couldn't type that": macOS asks for
                // Automation consent the first time one app drives another and
                // that prompt appears on the *far* machine's screen, which on
                // a headless Mac nobody is looking at; or the window has been
                // closed since the status file was written.
                MirrorProtocol.ErrTypeFailed =>
                    $"{remoteName}'s terminal refused the text. On macOS the other machine may be "
                    + $"waiting for you to allow {Brand.DisplayName} to control it — check for a prompt "
                    + "there — or that terminal window may have been closed.",

                MirrorProtocol.ErrNoSession =>
                    $"The other machine's {Brand.DisplayName} no longer has a session called {remoteName}.",

                // The messaging fallback tried, and Claude Code's own
                // registry no longer has an entry for this session — almost
                // always because the background job it named has since
                // stopped. Unlike ErrNoPane, there is no terminal *or* socket
                // to reach it through any more.
                MirrorProtocol.ErrNotRegistered =>
                    $"{remoteName} isn't registered with Claude Code any more — the job may have "
                    + "stopped.",

                // The messaging fallback found a registration and the socket
                // still refused it. A route was found here too, same as
                // ErrTypeFailed above, and it declined it.
                MirrorProtocol.ErrDeliverFailed =>
                    $"{remoteName}'s machine found the session but its messaging socket refused the "
                    + "connection; nothing was sent.",

                MirrorProtocol.ErrBadHash =>
                    "That message didn't survive the trip intact and was refused rather than typed "
                    + "in a form you didn't write. Try sending it again.",

                _ => $"Couldn't type that into {remoteName}."
            };

        private ChatTurn? _pending;
        private string _pendingText = "";

        // CB-583: the line a send with pictures typed on the far machine (the caption and the
        // far paths), which that machine's transcript echoes back when its CLI did not turn the
        // paths into pictures. The caption alone is _pendingText, for when it did.
        private string? _pendingAlt;
        private DateTimeOffset _pendingAt;

        // The mirrored transcript will produce the message just sent, because it
        // went through the terminal. So the row that comes back adopts the turn
        // already on screen rather than adding a second.
        //
        // Matched on text and bounded by time, the same way LocalCliChatSession
        // does it and for the same reason: an identical message sent twice an
        // hour apart must not have the second swallowed by a stale pending turn
        // that never arrived.
        // Excluded from coverage: reaching it means a message sent from this
        // panel was still unmatched two minutes later, which needs either two
        // minutes of a test's life or a clock this class does not take. The
        // decision itself is PendingHasGoneStale, which does take one and is
        // covered at the boundary in both directions.
        [ExcludeFromCodeCoverage]
        private bool ForgetPending()
        {
            _pending = null;
            _pendingAlt = null;
            return false;
        }

        // Bounded by time as well as by text, and the bound is the point: an
        // identical message sent twice an hour apart must not have the second
        // swallowed by a stale pending turn that never arrived. Taking "now"
        // rather than reading it is what makes that assertable — the alternative
        // is a test that waits two minutes.
        internal static bool PendingHasGoneStale(DateTimeOffset pendingAt, DateTimeOffset now) =>
            now - pendingAt > TimeSpan.FromMinutes(2);

        private bool Reconcile(ChatTurn incoming)
        {
            if (_pending is null) return false;

            if (PendingHasGoneStale(_pendingAt, DateTimeOffset.Now)) return ForgetPending();

            if (ReferenceEquals(incoming, _pending)) return false;
            if (incoming.Role != ChatRole.User) return false;
            if (!Echoes(incoming.Text)) return false;

            // Keep the transcript's own text: it is what that session actually
            // received, which is the thing this panel exists to show.
            var settled = _pending;
            _pending = null;

            settled.Text = incoming.Text;
            TurnUpdated?.Invoke(settled);
            return true;
        }

        // Whether a turn arriving from the far transcript is the message this
        // panel just sent, coming back.
        //
        // Two shapes, because there are two ways it can have got there. A typed
        // message went in through the session's own input line, so the
        // transcript holds exactly what was typed. A message sent through the
        // relay channel — the CB-43 fallback — was *handed* to that session, so
        // its transcript holds the whole `<cross-session-message …>` tag with
        // the text inside it, and an exact match would miss it and render the
        // message twice.
        //
        // Matched on the tag's parsed body rather than by looking for the text
        // anywhere in the row: a far session that merely quoted the same
        // sentence back would otherwise be swallowed as an echo, which is the
        // failure mode worth avoiding here — a message silently disappearing
        // reads as a bug in the panel, not in the matching.
        internal bool Echoes(string incomingText)
        {
            if (string.Equals(incomingText.Trim(), _pendingText, StringComparison.Ordinal))
                return true;

            if (_pendingAlt is not null && string.Equals(incomingText.Trim(), _pendingAlt, StringComparison.Ordinal))
                return true;

            foreach (var carried in BridgeProtocol.ParseInboundMessages(incomingText))
            {
                if (string.Equals(carried.Body.Trim(), _pendingText, StringComparison.Ordinal)
                    || (_pendingAlt is not null && string.Equals(carried.Body.Trim(), _pendingAlt, StringComparison.Ordinal)))
                    return true;
            }

            return false;
        }

        public void Cancel()
        {
            // Nothing to cancel, in either mode, and for two different reasons.
            //
            // Messaging: stopping work on another machine is not something that
            // channel can do — SendMessage delivers a message, it does not
            // interrupt a run.
            //
            // Live view: it could, in principle — Escape is what interrupts the
            // TUI and the far Buddy can send a key as easily as a line — but the
            // protocol carries no key frame yet, and a Cancel that silently did
            // nothing while looking like it worked would be worse than none.
        }

        // --- the panel coming and going --------------------------------------

        // Whether anyone is actually looking. A live view is the one part of
        // this that costs something while unwatched — it holds a subscription on
        // the other machine's Buddy, and that keeps a real session on the user's
        // account awake — so it follows the panel rather than this object, which
        // deliberately outlives every panel that shows it.
        private bool _panelOpen;

        public void PanelOpened()
        {
            _panelOpen = true;

            // The handshake may have finished while nothing was open.
            if (!_mirroring) TryUpgrade();
            else if (RemoteControlSessions.MirrorClientFor(_account) is { } client) Observe(client.ReopenAsync(_remoteName));

            // A form may be waiting on the far screen (CB-307).
            EnsurePromptPolling();
        }

        public void PanelClosed()
        {
            _panelOpen = false;
            StopPromptPolling();

            // Whatever was in flight is no longer being waited for by anybody.
            // Reopening starts a fresh fetch (CloseAsync drops the feed), so a
            // wait carried across the gap would be timing something that had
            // already been abandoned.
            EndWait();

            if (!_mirroring) return;

            // The history stays exactly as it is. Only the subscription goes:
            // reopening re-reads the tail, which is cheap and is also the right
            // thing, since the conversation will have moved on.
            if (RemoteControlSessions.MirrorClientFor(_account) is { } client) Observe(client.CloseAsync(_remoteName));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopPromptPolling();
            DisposeRun();

            RemoteControlSessions.MirrorChanged -= OnMirrorChanged;

            var client = RemoteControlSessions.MirrorClientFor(_account);
            if (client is null) return;

            client.Delivered -= OnDelivered;
            client.Failed -= OnMirrorFailed;

            if (_mirroring) Observe(client.CloseAsync(_remoteName));
        }

        // Everything that touches the history has to land on the UI thread,
        // which is the contract IRemoteChatSession states. Run inline when
        // already there rather than always posting: a mirror delivered from the
        // relay's pump is on a background thread, but one delivered inside a
        // test — or by a reopen from a click — is not, and posting there would
        // defer the update behind a dispatcher turn nobody pumps.
        internal static void OnUi(Action work)
        {
            if (Dispatcher.UIThread.CheckAccess()) work();
            else Dispatcher.UIThread.Post(work);
        }

        private void Note(string text) => Add(new ChatTurn
        {
            Role = ChatRole.System,
            IsComplete = true,
            Text = text
        });

        private void Add(ChatTurn turn)
        {
            _history.Add(turn);
            Trim();

            if (Dispatcher.UIThread.CheckAccess()) TurnAdded?.Invoke(turn);
            else Dispatcher.UIThread.Post(() => TurnAdded?.Invoke(turn));
        }

        private void Trim()
        {
            // Bounded for the same reason the local sessions' history is: a
            // panel left open on a chatty conversation should not grow without
            // limit.
            //
            // Live view keeps as much as a local panel does, because it is one:
            // it is showing a real transcript and scrolling back through it.
            // Messaging keeps less because that channel is low-volume by nature
            // — every turn in it is something a person typed or a machine
            // answered.
            var keep = _mirroring ? 500 : 200;
            if (_history.Count > keep) _history.RemoveRange(0, _history.Count - keep);
        }

        internal void SetState(RemoteChatState state)
        {
            if (State == state) return;

            State = state;

            if (Dispatcher.UIThread.CheckAccess()) StateChanged?.Invoke(state);
            else Dispatcher.UIThread.Post(() => StateChanged?.Invoke(state));
        }
    }
}
