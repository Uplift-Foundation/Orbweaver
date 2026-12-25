using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Threading;

namespace Orbweaver
{
    // The account orbs, their cards, and the poll that feeds them.
    //
    // A collection of its own rather than entries in SessionManager's _windows.
    // The app already proves synthetic orbs work — the room orb is built from a
    // hand-made SessionStatus under a namespaced id — but an account orb put in
    // _windows would land in DisplayOrder, in the tray's list of sessions (whose
    // _statuses lookup is unguarded), in ReflowPositions, in the clustered
    // arrangement and in the dead-file sweep's path building. That is five
    // places that would have to learn what a non-session is, to save wiring four
    // things here.
    //
    // Deliberately outside OrbArrangement. An account is not a session, has no
    // team and no lead, and joining the arrangement would mean a new OrbCluster
    // case plus a matching entry in SessionManager.Shapes() — which that method
    // says in as many words must be edited together — and a re-run of the
    // twenty-thousand-case geometry sweep, for orbs that want to sit still.
    internal sealed class AccountOrbs
    {
        // The two halves of the hover bridge, copied from OrbWindow because the
        // problem is identical: the orb and its card are separate OS windows, so
        // a bare PointerExited on either hides the card the instant the pointer
        // crosses between them — before it has arrived anywhere.
        //
        // The open delay is the flyout's, for the flyout's reason: a card that
        // appears the moment a pointer grazes an orb makes the orb hostile to
        // whatever is behind it.
        private static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(450);
        private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(200);

        // Where the orbs sit before anyone moves them: a row along the bottom
        // left of the work area. Chosen because the session orbs stack down the
        // right-hand edge, so this is the one part of the screen the app is not
        // already using.
        private const int EdgeMargin = 16;
        private const int OrbPitch = 80;

        // CB-391: the cadence lives in the pump, which is replaceable because
        // a Mac that launched locked hands over the one HeadlessUsage was
        // already ticking — see Adopt.
        private UsagePump _pump;
        private readonly Dictionary<string, AccountOrbWindow> _orbs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UsageCard> _cards = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AccountUsage> _readings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _emails = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pinned = new(StringComparer.Ordinal);

        private DispatcherTimer? _showTimer;
        private DispatcherTimer? _hideTimer;
        private AccountOrbWindow? _hovered;
        private AccountOrbWindow? _pendingShow;

        private bool _visible = true;

        // The floor, the cadence (starting fast: a freshly launched app knows
        // nothing about whether this account is mid-burst — see
        // UsagePollCadence) and the in-flight flag all live in the pump.
        internal AccountOrbs(IUsageSource source)
        {
            _pump = new UsagePump(source);
            _pump.SwapSink(Deliver);
        }

        // A finished read, from the pool thread the pump read it on, onto the
        // UI thread where the orbs live. Posted even when already on it, so a
        // read that lands during the unlock handover runs after Attach has
        // returned and the adopted readings are in place (CB-391).
        internal void Deliver(IReadOnlyList<AccountUsage> readings) =>
            Dispatcher.UIThread.Post(() => Apply(readings, DateTimeOffset.UtcNow));

        // CB-391: the unlock on a Mac that launched locked. HeadlessUsage has
        // been polling for the phone with this pump, and its Handoff has
        // already pointed the pump at Deliver. The pump is taken as it is —
        // its floor and cadence are not copied, so the first poll here comes
        // when the headless one would have, and a read still in flight cannot
        // be joined by a second. The readings already taken are drawn at once
        // rather than after the next poll. No UsageApplied: the phone was sent
        // exactly these.
        internal void Adopt(UsagePump pump, IReadOnlyDictionary<string, AccountUsage> readings)
        {
            _pump = pump;

            foreach (var (key, reading) in readings) _readings[key] = reading;
            if (_readings.Count > 0) Redraw(DateTimeOffset.UtcNow);
        }

        internal UsagePump PumpForTests => _pump;

        // CB-505: the pump a phone's refresh_usage makes due, whichever side of the unlock owns it.
        internal UsagePump Pump => _pump;

        // The position-store key for an account.
        //
        // Namespaced the way the gateway and room ids are, so an account can
        // never collide with a session's key — those are cwd paths, and a config
        // directory is a path too.
        internal static string PositionKey(string? configDir) =>
            "account:" + (configDir ?? "~");

        // CB-592: each polled account's derived label by position key, for a
        // Claude Desktop profile linked to it to wear the same name the orb
        // does. Replaced whole on every Apply rather than edited, so a reader
        // on another thread (the Dock retint runs on the pool) only ever sees a
        // complete snapshot.
        private static volatile IReadOnlyDictionary<string, string> _labels = new Dictionary<string, string>();

        internal static string? LabelFor(string positionKey) => _labels.GetValueOrDefault(positionKey);

        internal static void PublishLabels(IEnumerable<AccountUsage> readings) =>
            _labels = readings.ToDictionary(r => PositionKey(r.ConfigDir), r => r.Label, StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, AccountOrbWindow> Orbs => _orbs;

        // CB-287: the accounts that currently have an orb, as the editor and the
        // Settings rows need to name them. Built from live readings on purpose —
        // listing config directories instead would re-derive labels from auth
        // files a second way.
        internal IReadOnlyList<AccountOrbIdentity> Accounts =>
            _readings
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new AccountOrbIdentity(
                    p.Key, PositionKey(p.Value.ConfigDir), p.Value.Source, p.Value.Label))
                .ToList();

        // Redraws every orb and open card now, from the readings already held,
        // so a changed override shows without waiting five minutes for a poll.
        internal void RefreshLooks()
        {
            RefreshedOnThreadForTests?.Invoke(Environment.CurrentManagedThreadId);
            Redraw(DateTimeOffset.UtcNow);

            // CB-340: the phone hears a rename, a new icon or a Reset now, not
            // at the next poll. The tracker sends only when the shape changed.
            UsageApplied(RelayAccounts());
        }

        // An account icon's bundle just finished building, which is the moment
        // its hash can first be offered. Always from a worker thread.
        private void OnIconBundleBuilt() => Dispatcher.UIThread.Post(() => UsageApplied(RelayAccounts()));

        // Which managed thread each redraw ran on, so a test can assert the
        // thing that matters (never a pool thread) without depending on when
        // the dispatcher happens to pump a posted job.
        internal Action<int>? RefreshedOnThreadForTests { get; set; }

        // Opens the editor for one account. Replaceable so a headless test can
        // see the request without constructing a window.
        internal static Action<AccountOrbIdentity, Action>? OpenEditorForTests { get; set; }

        private bool _listening;

        // The hover path opens a card after a timer and a pointer check
        // headless cannot arrange; this is the decision without the delay.
        internal void OpenCardForTests(string key) => OpenCard(_orbs[key]);

        // Lets a test hand over an orb this instance holds no reading for, the
        // one arm a real click cannot reach.
        internal void RaiseCustomizeForTests(AccountOrbWindow orb) => OnCustomizeRequested(orb);

        // Changed is raised from whichever thread wrote the override. Orb
        // windows are touched on the UI thread only, so a write from anywhere
        // else is posted across rather than redrawing from the wrong thread.
        private void OnCustomizationChanged(string positionKey)
        {
            if (Dispatcher.UIThread.CheckAccess()) RefreshLooks();
            else Dispatcher.UIThread.Post(RefreshLooks);
        }

        private void OnCustomizeRequested(AccountOrbWindow orb)
        {
            if (!_readings.TryGetValue(orb.AccountKey, out var reading)) return;

            var identity = new AccountOrbIdentity(
                orb.AccountKey, PositionKey(reading.ConfigDir), reading.Source, reading.Label);
            (OpenEditorForTests ?? AccountOrbEditorWindow.Open)(identity, RefreshLooks);
        }

        // Whether orbs are shown as they are created — the last SetVisible.
        internal bool Visible => _visible;

        internal IReadOnlyDictionary<string, UsageCard> Cards => _cards;

        // What the last Apply decided the cadence should be, exposed for the
        // same reason AccountOrbWindow.WeeklyColour is: a headless test can then
        // assert on the decision itself rather than on how long a real poll
        // happened to wait, which is not a thing a test can sit through.
        internal TimeSpan PollInterval => _pump.Interval;

        // A settings change, said out loud by whoever flipped the switch.
        //
        // **This used to look only at the Claude Code flag.** Turning Grok
        // usage on while Claude Code usage was off closed every account orb
        // and returned, and turning Grok usage on while Claude Code usage was
        // already polling did not even ask — the five-minute floor had been
        // started by the Claude Code poll, so the Grok orb waited until that
        // elapsed. Either way the switch wrote true and the screen stayed empty.
        internal void SyncToSettings(bool visible)
        {
            if (!AnyEnabled())
            {
                CloseAll();
                return;
            }

            SetVisible(visible);
            PruneDisabledSources();

            // The floor cleared, and back to the fast cadence alongside it: a
            // switch that just came on is a user watching for something to
            // appear, and whatever backing-off the previous source had earned
            // says nothing about the new one.
            _pump.Reset();
        }

        // Called on SessionManager's existing two-second tick.
        //
        // The floor is the point, but it is no longer a constant and no longer
        // rests on the claim it used to. That claim — that Claude Code caches
        // the underlying fetch behind a five-minute write guard, so polling
        // faster could not produce a newer number — is false, measured
        // (CB-122): a fresher figure came back twelve seconds later. So the
        // interval is now whatever the readings themselves justify, fast while
        // they move and settling back to the old five minutes when they stop.
        // UsagePollCadence holds that rule and nothing else.
        //
        // The cost is bounded by _polling below rather than by the interval: a
        // poll already in flight is never joined by a second one, so a sixty-
        // second cadence against a read measured at median 5.6s and p90 7.4s is
        // about a 10% duty cycle with no way to stack up. SyncToSettings resets
        // both the floor and the cadence so a switch that just came on does not
        // wait out a poll that ran for the other CLI.
        internal void Tick(DateTimeOffset now)
        {
            if (!AnyEnabled())
            {
                if (_orbs.Count > 0) CloseAll();
                return;
            }

            // Off the UI thread inside the pump, because this starts a process
            // per account and waits seconds for each. On the dispatcher it would
            // freeze every orb on the screen for as long as the slowest account
            // took to answer.
            _pump.Tick(now);
        }

        internal void Apply(IReadOnlyList<AccountUsage> readings, DateTimeOffset now)
        {
            // Whether anything a person can see actually moved, decided before
            // the new readings overwrite the old ones — after that the evidence
            // is gone. Any one account moving is enough to keep the whole poll
            // fast: the sources are read together, so there is no such thing as
            // polling one of them harder than the others.
            var changed = MergeReadings(_readings, readings);
            PublishLabels(_readings.Values);
            _pump.Interval = UsagePollCadence.Next(_pump.Interval, changed);

            // Accounts that answered nothing keep the orb they had. A poll that
            // failed is not news about usage, and removing the orb would make a
            // network blink look like an account being deleted.
            Redraw(now);
            UsageApplied(RelayAccounts());
            // CB-505: after the relay has the readings, so a phone that asked for this read gets them.
            UsageReads.RaiseApplied();
        }

        // CB-316: every poll's readings, as the phone's usage frame sees them —
        // only sources the user has switched on, named by the account email
        // where the card knows it. RelayService forwards them to the relay.
        internal static event Action<IReadOnlyList<RelayUsage.Account>> UsageApplied = delegate { };

        internal IReadOnlyList<RelayUsage.Account> RelayAccounts() => RelayAccountsOf(_readings, _emails);

        // The merge at the top of Apply, shared with HeadlessUsage (CB-391) so
        // the locked-Mac poll keys readings and decides "changed" by the same
        // rule rather than a paraphrase of it. Whether anything a person can
        // see moved is decided before each reading overwrites the old one —
        // after that the evidence is gone. Any one account moving is enough:
        // the sources are read together, so there is no polling one harder.
        internal static bool MergeReadings(
            Dictionary<string, AccountUsage> held, IReadOnlyList<AccountUsage> readings)
        {
            var changed = false;

            foreach (var reading in readings)
            {
                var key = reading.ConfigDir ?? string.Empty;

                changed |= UsagePollCadence.DrawnValuesDiffer(
                    held.TryGetValue(key, out var before) ? before : null,
                    reading);

                held[key] = reading;
            }

            return changed;
        }

        // The phone's view of a set of readings, for the orbs and for
        // HeadlessUsage alike, so both halves of an unlock project the same
        // shape and the relay's tracker sees the handover as no change. UI-free:
        // settings are only read here, never written.
        internal static IReadOnlyList<RelayUsage.Account> RelayAccountsOf(
            IReadOnlyDictionary<string, AccountUsage> readings,
            IReadOnlyDictionary<string, string?>? emails = null) =>
            readings
                .Where(p => SourceEnabled(p.Value.Source))
                .Select(p => RelayUsage.From(p.Value, emails?.GetValueOrDefault(p.Key), LookFor(
                    p.Value,
                    OrbweaverSettings.AccountOrbOverrideFor(PositionKey(p.Value.ConfigDir)),
                    AccountOrbIcons.IconsDirectory,
                    PersonaImageStore.Accounts.Offer)))
                .ToList();

        // CB-340 (frames-v12): the look this PC gives an account, as the phone
        // is told it. Pure over its inputs. The initials are the two-letter
        // glyph regardless of this PC's display setting, so the phone's derived
        // letters do not change with a toggle on one machine; the icon hash is
        // null until `offer` has a built bundle for the stored file.
        internal static RelayUsage.Look LookFor(
            AccountUsage reading, AccountOrbOverride? over, string iconsDir, Func<string, string?> offer)
        {
            var o = over?.Normalise();
            var glyph = AccountOrbLooks.Resolve(reading.Label, o, twoLetter: true).Glyph;
            var icon = AccountOrbIcons.IsSafeFileName(o?.IconFile)
                ? offer(System.IO.Path.Combine(iconsDir, o!.IconFile!))
                : null;
            return new RelayUsage.Look(o?.Name, glyph, icon, o is null ? null : o.UpdatedAt ?? 0,
                o?.Color is { } colour ? ClaudeDesktopColors.HashHexOf(colour) : null);
        }

        internal void Redraw(DateTimeOffset now)
        {
            var index = 0;

            foreach (var (key, reading) in _readings.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!_orbs.TryGetValue(key, out var orb))
                {
                    orb = Create(key);
                    _orbs[key] = orb;
                    Place(orb, key, index);
                    if (_visible) orb.Show();
                }

                var look = AccountOrbLooks.For(reading);
                orb.UpdateFrom(reading, look, now);
                orb.SetPinned(_pinned.Contains(key));

                if (_cards.TryGetValue(key, out var card))
                {
                    card.UpdateFrom(reading, _emails.GetValueOrDefault(key), now, look.DisplayName);
                    card.Reposition(orb);
                }

                index++;
            }
        }

        internal void SetEmail(string key, string? email) => _emails[key] = email;

        private AccountOrbWindow Create(string key)
        {
            var orb = new AccountOrbWindow(key);

            orb.HoverStarted += OnHoverStarted;
            orb.HoverEnded += OnHoverEnded;
            orb.Clicked += OnClicked;
            orb.Moved += OnMoved;
            orb.CustomizeRequested += OnCustomizeRequested;

            // Listening only while orbs exist: the event is static, so an
            // instance that subscribed for good would outlive its orbs.
            if (!_listening)
            {
                AccountOrbCustomization.Changed += OnCustomizationChanged;
                PersonaImageStore.Accounts.Built += OnIconBundleBuilt;
                _listening = true;
            }

            return orb;
        }

        // Where a new orb goes: wherever it was last left, or the next slot in
        // the row if it has never been moved.
        private static void Place(AccountOrbWindow orb, string key, int index)
        {
            var saved = OrbweaverSettings.OrbPositionFor(PositionKey(key == string.Empty ? null : key));
            if (saved is not null)
            {
                orb.Position = new PixelPoint(saved.X, saved.Y);
                return;
            }

            var screen = orb.Screens.Primary;
            if (screen is null) return;

            var work = screen.WorkingArea;
            var scale = screen.Scaling;
            var size = (int)Math.Round(72 * scale);
            var margin = (int)Math.Round(EdgeMargin * scale);
            var pitch = (int)Math.Round(OrbPitch * scale);

            orb.Position = new PixelPoint(
                work.X + margin + index * pitch,
                work.Y + work.Height - margin - size);
        }

        private void OnMoved(AccountOrbWindow orb)
        {
            var configDir = orb.AccountKey == string.Empty ? null : orb.AccountKey;
            OrbweaverSettings.SetOrbPosition(
                PositionKey(configDir), orb.Position.X, orb.Position.Y);

            if (_cards.TryGetValue(orb.AccountKey, out var card)) card.Reposition(orb);
        }

        // ---- The hover bridge -----------------------------------------------

        private void OnHoverStarted(AccountOrbWindow orb)
        {
            CancelHide();
            ScheduleShow(orb);
        }

        private void OnHoverEnded(AccountOrbWindow orb)
        {
            CancelShow();
            ScheduleHide();
        }

        private void ScheduleShow(AccountOrbWindow orb)
        {
            _pendingShow = orb;

            // Already up: no delay to serve. Re-entering an orb whose card is
            // open should not make the card blink.
            if (_cards.ContainsKey(orb.AccountKey))
            {
                _hovered = orb;
                return;
            }

            _showTimer ??= new DispatcherTimer { Interval = ShowDelay };
            _showTimer.Stop();
            _showTimer.Tick -= OnShowTick;
            _showTimer.Tick += OnShowTick;
            _showTimer.Start();
        }

        private void CancelShow()
        {
            _showTimer?.Stop();
            _pendingShow = null;
        }

        private void OnShowTick(object? sender, EventArgs e)
        {
            _showTimer?.Stop();

            var orb = _pendingShow;
            _pendingShow = null;

            // Re-confirm rather than trust the schedule: the pointer may have
            // left during the wait, and showing a card for an orb nobody is
            // pointing at is how a hover surface becomes a popup.
            // Against the real cursor too (CB-302): an account orb that missed
            // its leave keeps IsPointerOver true with the pointer anywhere.
            if (orb is null || !RealHover.CanOpen(orb, orb.Root)) return;

            _hovered = orb;
            OpenCard(orb);
        }

        private void ScheduleHide()
        {
            _hideTimer ??= new DispatcherTimer { Interval = HideDelay };
            _hideTimer.Stop();
            _hideTimer.Tick -= OnHideTick;
            _hideTimer.Tick += OnHideTick;
            _hideTimer.Start();
        }

        private void CancelHide() => _hideTimer?.Stop();

        // The confirmation that makes the bridge a bridge.
        //
        // Without asking both windows whether the pointer landed on them, the
        // card closes in the gap between the orb and itself — which is the whole
        // journey the pointer has to make to reach it.
        private void OnHideTick(object? sender, EventArgs e)
        {
            _hideTimer?.Stop();

            foreach (var key in _cards.Keys.ToList())
            {
                if (_pinned.Contains(key)) continue;

                if (CardStillHovered(key)) continue;

                CloseCard(key);
            }

            _hovered = null;
        }

        // ---- Cards ------------------------------------------------------------

        private void OpenCard(AccountOrbWindow orb)
        {
            var key = orb.AccountKey;

            if (!_cards.TryGetValue(key, out var card))
            {
                card = new UsageCard();
                card.PointerEnteredCard += _ => CancelHide();
                card.PointerExitedCard += _ => ScheduleHide();
                card.PinToggled += _ => TogglePin(key);
                _cards[key] = card;
            }

            if (_readings.TryGetValue(key, out var reading))
            {
                card.UpdateFrom(reading, _emails.GetValueOrDefault(key), DateTimeOffset.UtcNow,
                    AccountOrbLooks.For(reading).DisplayName);
            }

            card.SetPinned(_pinned.Contains(key));
            card.ShowNear(orb);

            // CB-302: a card whose orb missed its leave never gets the exit that
            // schedules its hide. HoverWatch looks at the real cursor while it is
            // open and hands a lost hover to the ordinary hide, grace and all. Not
            // rescheduled while one is pending, or it would never fire.
            HoverWatch.Register(card,
                () => _pinned.Contains(key) || CardStillHovered(key),
                () =>
                {
                    if (_hideTimer?.IsEnabled != true) ScheduleHide();
                });
        }

        // The real-cursor answer for the orb and its card together.
        internal bool CardStillHovered(string key) =>
            (_orbs.TryGetValue(key, out var orb) && RealHover.IsOver(orb, orb.Root)) ||
            (_cards.TryGetValue(key, out var card) && card.IsPointerOverCard);

        private void CloseCard(string key)
        {
            if (!_cards.Remove(key, out var card)) return;

            HoverWatch.Unregister(card);
            card.Hide();
            card.Close();
        }

        internal void TogglePin(string key)
        {
            if (_pinned.Contains(key))
            {
                _pinned.Remove(key);

                // Unpinning while the pointer is elsewhere should put the card
                // away immediately; unpinning while still hovering should not,
                // or the card vanishes under the cursor that is still on it.
                if (!CardStillHovered(key)) CloseCard(key);
                else if (_cards.TryGetValue(key, out var card)) card.SetPinned(false);
            }
            else
            {
                _pinned.Add(key);
                if (_cards.TryGetValue(key, out var card)) card.SetPinned(true);
            }

            if (_orbs.TryGetValue(key, out var pinnedOrb))
            {
                pinnedOrb.SetPinned(_pinned.Contains(key));
            }
        }

        private void OnClicked(AccountOrbWindow orb) => TogglePin(orb.AccountKey);

        // ---- Visibility and teardown -----------------------------------------

        internal void SetVisible(bool visible)
        {
            _visible = visible;

            foreach (var orb in _orbs.Values)
            {
                if (visible) orb.Show();
                else orb.Hide();
            }

            if (visible) return;

            foreach (var key in _cards.Keys.ToList()) CloseCard(key);
        }

        internal void CloseAll()
        {
            foreach (var key in _readings.Keys.ToList()) Remove(key);
        }

        internal static bool AnyEnabled() =>
            OrbweaverSettings.AccountUsageEnabled
            || OrbweaverSettings.GrokAccountUsageEnabled
            || OrbweaverSettings.CodexAccountUsageEnabled;

        private static bool SourceEnabled(AccountUsageSource source) => source switch
        {
            AccountUsageSource.Grok => OrbweaverSettings.GrokAccountUsageEnabled,
            AccountUsageSource.Codex => OrbweaverSettings.CodexAccountUsageEnabled,
            _ => OrbweaverSettings.AccountUsageEnabled
        };

        private void PruneDisabledSources()
        {
            foreach (var key in _readings.Keys.ToList())
            {
                if (!SourceEnabled(_readings[key].Source)) Remove(key);
            }
        }

        private void Remove(string key)
        {
            if (_cards.ContainsKey(key)) CloseCard(key);

            if (_orbs.TryGetValue(key, out var orb))
            {
                orb.Hide();
                orb.Close();
                _orbs.Remove(key);
            }

            _pinned.Remove(key);
            _readings.Remove(key);

            if (_orbs.Count == 0 && _listening)
            {
                AccountOrbCustomization.Changed -= OnCustomizationChanged;
                PersonaImageStore.Accounts.Built -= OnIconBundleBuilt;
                _listening = false;
            }
        }
    }
}
