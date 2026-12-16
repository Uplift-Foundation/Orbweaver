using System.Linq;
namespace Orbweaver
{
    // What a state transition means for CB-167's purposes, and nothing else.
    //
    // The name is deliberately not "TurnEvent" or "SoundTrigger": this file
    // does not know sounds exist. It answers one question — did a turn just
    // finish, or does this session just start needing you — from two state
    // strings and nothing more. TurnSoundPolicy is the layer that turns an
    // answer into an actual sound, and it is a separate file for the same
    // reason SpeechPlan is separate from TextToSpeech: a decision inside the
    // method that has side effects is a decision no test can see.
    internal enum TurnSignal
    {
        None,
        Finished,
        NeedsAttention,
    }

    // The rule itself, pure, so every arm of it is a one-line unit test
    // rather than something only provable by watching an orb for a while.
    //
    // Transitions, not states — the distinction the plan insists on and the
    // one a level-triggered check gets wrong. A poll that asks "is this
    // session idle right now" fires again on every tick it stays idle; a
    // poll that asks "did it just *become* idle" fires once. The first shape
    // is the one that plays a chime on every scan of a session somebody left
    // sitting there overnight. Fifteen years of the same argument applied to
    // a beep that isn't supposed to happen twice.
    internal static class TurnSignals
    {
        // "ended" is the hook's own marker for a session about to have its
        // status file removed, not a state a live orb settles into. Treating
        // it as a real destination would let a session that quits mid-turn
        // read as having finished one — the one case where silence is
        // unambiguously correct regardless of what came before it.
        private const string EndedState = "ended";
        private const string IdleState = "idle";
        private const string GeneratingState = "generating";
        private const string WaitingState = "waiting";

        internal static TurnSignal Classify(string? previous, string next)
        {
            if (string.Equals(next, EndedState, StringComparison.Ordinal)) return TurnSignal.None;

            // No prior state is not "unknown, so guess" — it is the one case
            // the plan calls out by name: a first scan, an orb the sweep
            // pruned and picked back up, an orb that only just appeared.
            // Every one of those would otherwise read whatever the file
            // happens to say as a transition into it, which is exactly how a
            // relaunch with three idle orbs on screen would announce three
            // finished turns that happened before the app was even running.
            if (previous is null) return TurnSignal.None;

            // QA (CB-167) traced the hook wiring rather than assuming it:
            // tools/install-macos-hooks.sh and tools/install-grok-hooks.sh
            // both map only SessionStart/UserPromptSubmit/PreToolUse/Stop/
            // SessionEnd/Notification — there is no PostToolUse entry, so
            // nothing re-asserts "generating" once a permission prompt is
            // approved. If that approved tool is the last thing the turn
            // does, the status file goes straight from waiting to idle on
            // Stop, and the original generating-only rule silently never
            // chimed for it. Codex is the one CLI unaffected — its own
            // installer (tools/install-codex-hooks.sh) *does* wire
            // PostToolUse to "generating", so a Codex turn always passes
            // through generating again before Stop and this arm is simply
            // never reached for it; adding waiting here costs Codex nothing.
            if (string.Equals(next, IdleState, StringComparison.Ordinal)
                && (string.Equals(previous, GeneratingState, StringComparison.Ordinal)
                    || string.Equals(previous, WaitingState, StringComparison.Ordinal)))
            {
                return TurnSignal.Finished;
            }

            // Any known state moving into waiting counts, except waiting
            // moving into itself — a scan that finds the same permission
            // prompt still up is not a new one, and without this guard every
            // tick spent waiting would ding again.
            if (string.Equals(next, WaitingState, StringComparison.Ordinal)
                && !string.Equals(previous, WaitingState, StringComparison.Ordinal))
            {
                return TurnSignal.NeedsAttention;
            }

            return TurnSignal.None;
        }
    }

    // The per-session memory Classify needs to have anything to compare
    // against, and the two ways something other than an ordinary scan is
    // allowed to touch it.
    //
    // Kept here rather than as a dictionary on SessionManager because the
    // memory and the rule that reads it are one idea: a tracker with no
    // Classify behind it is just a dictionary, and a Classify with no
    // tracker in front of it never gets called with a real previous state.
    internal sealed class TurnSignalTracker
    {
        private readonly Dictionary<string, string> _previous = new(StringComparer.Ordinal);

        // The scan's entry point: what changed, and remember what state this
        // session is in now regardless of the answer. The remembering has to
        // happen unconditionally — a Finished turn that stayed unobserved
        // because nobody called this again would leave the session parked on
        // its old state forever, ready to fire again on the next different
        // state it reaches.
        internal TurnSignal Observe(string sessionId, string state)
        {
            var previous = _previous.TryGetValue(sessionId, out var found) ? found : null;
            var signal = TurnSignals.Classify(previous, state);
            _previous[sessionId] = state;
            return signal;
        }

        // A silent update: record the state without asking Classify anything
        // about it. This is what "Reset to idle" calls, and the reason it
        // exists rather than everyone going through Observe is that a manual
        // reset is not a turn finishing — it is a person clearing a stuck
        // orb, and playing a Glass chime for that would reward exactly the
        // situation nobody wants a sound for.
        internal void Settle(string sessionId, string state) => _previous[sessionId] = state;

        // Drops anything the scan no longer sees. Without this, an orb that
        // vanished mid-generation and reappeared later — a backgrounded husk
        // picked back up, a session ID reused after the sweep — would compare
        // its new first state against whatever it was doing when it dropped
        // out of sight, which is a comparison across a gap this tracker has
        // no business making. Pruned means the next Observe has no previous
        // state, which Classify already treats as a baseline.
        internal void Prune(IReadOnlySet<string> seen)
        {
            if (_previous.Count == 0) return;

            List<string>? stale = null;
            foreach (var id in _previous.Keys)
            {
                if (seen.Contains(id)) continue;
                (stale ??= new List<string>()).Add(id);
            }

            if (stale is null) return;
            foreach (var id in stale) _previous.Remove(id);
        }
    }

    // CB-560: the turn sounds follow what the orb is drawn as, and an open hook
    // request draws it waiting. That is right on the way in (idle to waiting is the
    // attention sound), but on the way out waiting to idle reads as a finished turn,
    // and for a session that was idle when the request opened none finished: a
    // background subagent asked while the main session sat there. So this remembers,
    // per session with a request open, whether the session was working at any point
    // while it was open, and says what the scan should do with the sound state:
    //   - closes, and the session worked meanwhile and is idle: observe as usual,
    //     the finished sound plays once (waiting to idle);
    //   - closes, and it never worked and is idle: settle to the real state, silent;
    //   - closes and is still working, or anything else: observe as usual (nothing
    //     plays for waiting to generating).
    internal sealed class AskTurnSounds
    {
        // Present for a session with a request open; true once it was working.
        private readonly Dictionary<string, bool> _worked = new(StringComparer.Ordinal);

        // What the scan asks instead of calling Observe directly: the signal for this
        // session given its real state, the state it is drawn as, and whether a
        // request is open.
        internal TurnSignal Observe(
            TurnSignalTracker tracker, string sessionId, string realState, string shownState, bool askOpen)
        {
            if (SettleSilently(sessionId, realState, askOpen))
            {
                tracker.Settle(sessionId, realState);
                return TurnSignal.None;
            }

            return tracker.Observe(sessionId, shownState);
        }

        // True when the sound state should be settled to the real state without
        // classifying anything; false when it should be observed as drawn.
        private bool SettleSilently(string sessionId, string realState, bool askOpen)
        {
            var wasOpen = _worked.TryGetValue(sessionId, out var worked);
            if (askOpen)
            {
                // A real "waiting" counts as working too: a status file that already said
                // waiting when the request opened is a turn in progress, and its end is
                // a finished turn. (A background subagent's approval writes no waiting
                // state, so it never gets here this way.)
                _worked[sessionId] = (wasOpen && worked) || realState is "generating" or "waiting";
                return false;
            }

            _worked.Remove(sessionId);
            return wasOpen && !worked && realState == "idle";
        }

        internal void Prune(IReadOnlySet<string> seen)
        {
            if (_worked.Count == 0) return;
            foreach (var id in _worked.Keys.Where(k => !seen.Contains(k)).ToList()) _worked.Remove(id);
        }
    }
}
