using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Orbweaver
{
    // The "Muse agent" group of Settings (CB-521). Its own file, like Paperclip's:
    // this reads the snapshot MuseSessions publishes and the sign-in store, and the
    // rest of SettingsWindow knows only that it exists.
    //
    // The sign-in rows (email, code, paste, cookies file) are engineer B's, in
    // SettingsWindow.MuseSignIn.cs; this file draws everything around them. No
    // control here ever holds a cookie: the store is only asked whether one exists
    // and when it ends.
    internal sealed partial class SettingsWindow
    {
        internal const string MuseSignOutName = "Sign out of Muse";
        internal const string MuseDisclosure =
            "Uses your muse.ai browser sign-in to talk to your own Muse. It is stored on this machine only "
            + "and lasts about 30 days. This is the web app's own sign-in, not an official integration, "
            + "and it may stop working.";

        private TextBlock? _museStatus;
        private string _museKey = "";

        internal string? MuseStatusText => _museStatus?.Text;

        // The status line as pure text plus whether it should be amber: not signed
        // in, expired, waking, unreachable, or signed in with the days left.
        internal static (string Text, bool Amber) MuseStatusLine(
            MuseSnapshot snapshot, MuseSignInInfo? stored, DateTime nowUtc)
        {
            if (stored == null) return (MuseScan.StatusLine(snapshot, signedIn: false), false);
            switch (snapshot.Link)
            {
                case MuseLinkState.SignInExpired: return (snapshot.StatusText, true);
                case MuseLinkState.Waking:
                case MuseLinkState.Unreachable:
                case MuseLinkState.Connecting:
                    return (snapshot.StatusText, false);
            }
            if (stored.ExpiresUtc is not { } ends) return ("Signed in. Sign-in expiry unknown", false);
            var left = ends - nowUtc;
            if (left <= TimeSpan.Zero) return ("Muse sign-in expired. Sign in again below", true);
            var days = (int)Math.Ceiling(left.TotalDays);
            return ($"Signed in. Sign-in expires in {days} {(days == 1 ? "day" : "days")}", days <= 3);
        }

        // Peek reads the expiry and source without unwrapping the secret (never the value),
        // and returns null for nothing stored or unreadable (IMuseCookieStore), so nothing
        // is caught here. This runs on every status tick.
        private MuseSignInInfo? MuseStored() => SessionManager.MuseStoreFactory().Peek();

        // Changes under the user's hands: the poll publishes, the sign-in changes.
        private string MuseKey()
        {
            var s = MuseSessions.Snapshot();
            var stored = MuseStored();
            return string.Join("|", OrbweaverSettings.MuseEnabled, OrbweaverSettings.MuseReplyEnabled,
                s.Link, s.StatusText, stored != null, stored?.ExpiresUtc?.Ticks);
        }

        // Called from OnStatusTick.
        private void TickMuse()
        {
            if (_museKey != "" && MuseKey() != _museKey) Rebuild();
        }

        internal Control[] MuseRows()
        {
            _museKey = MuseKey();
            _museStatus = null;
            var rows = new List<Control>();

            rows.Add(Row("Show my Muse agent", Switch(OrbweaverSettings.MuseEnabled, OnMuseToggled),
                "Shows your Muse chat, its side chats and its scheduled tasks as orbs."));

            if (OrbweaverSettings.MuseEnabled)
            {
                var (text, amber) = MuseStatusLine(MuseSessions.Snapshot(), MuseStored(), DateTime.UtcNow);
                _museStatus = Note(text);
                if (amber) _museStatus.Foreground = new SolidColorBrush(Color.Parse("#E0A030"));
                rows.Add(NoteRow(_museStatus));

                // Without B's own "Signed in until..." note: the status line above says it,
                // with the link state and the days left.
                rows.AddRange(MuseSignInRows(withSummary: false));

                rows.Add(Row("Allow replying from Orbweaver", Switch(OrbweaverSettings.MuseReplyEnabled, OnMuseReplyToggled),
                    "Off, the chat panel only shows your conversation. On, you can send a message to your Muse from it, "
                    + "and it answers on your account like any message you send."));
                rows.Add(Row("Show side chats as orbs", Switch(OrbweaverSettings.MuseSideChats, OnMuseSideChatsToggled)));
                rows.Add(Row("Scheduled tasks", ClusterModePicker(() => OrbweaverSettings.MuseCronMode, OnMuseCronModeChanged),
                    "Hidden takes the task orbs off the screen; Own shape arranges them beside your chats."));

                if (MuseStored() != null)
                {
                    var signOut = MuseButton("Sign out", MuseSignOutName);
                    signOut.Click += (_, _) => OnMuseSignOut();
                    rows.Add(Row("", signOut,
                        "Removes the sign-in from this machine. It does not end the session on muse.ai's side."));
                }
            }

            rows.Add(NoteRow(Note(MuseDisclosure)));
            return rows.ToArray();
        }

        internal void OnMuseToggled(bool enabled)
        {
            OrbweaverSettings.MuseEnabled = enabled;
            if (!enabled) SessionManager.Instance?.ClearMuseChats();
            // Off means no loop at all, so switching on has to start one; Restart also
            // stops a running loop when this is the switch going off.
            _ = MuseSessions.Restart();
            SessionManager.Instance?.RequestScan();
            Rebuild();
        }

        internal void OnMuseReplyToggled(bool enabled)
        {
            OrbweaverSettings.MuseReplyEnabled = enabled;
            SessionManager.Instance?.MuseReplySettingChanged();
            Rebuild();
        }

        internal void OnMuseSideChatsToggled(bool enabled)
        {
            OrbweaverSettings.MuseSideChats = enabled;
            SessionManager.Instance?.RequestScan();
        }

        internal void OnMuseCronModeChanged(ClusterMode mode)
        {
            OrbweaverSettings.MuseCronMode = mode;
            SessionManager.Instance?.ReapplyArrangement();
        }

        // Deletes the stored sign-in and asks the loop to step: with the store empty
        // the next step finds no sign-in, so the orbs go and nothing more is requested.
        internal void OnMuseSignOut()
        {
            try { SessionManager.MuseStoreFactory().Clear(); } catch (Exception) { /* nothing stored to clear */ }
            SessionManager.Instance?.ClearMuseChats();
            MuseSessions.PollNow();
            SessionManager.Instance?.RequestScan();
            Rebuild();
        }
    }
}
