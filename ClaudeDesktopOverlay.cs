using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Orbweaver
{
    // Tints the frontmost Claude Desktop window in its profile's colour.
    //
    // This is the only way to put an arbitrary colour on Claude's own UI. The app
    // has no accent-colour concept (its theme is a body class driven by
    // prefers-color-scheme), Chromium dropped --user-stylesheet years ago, and
    // remote debugging — the one route that could inject CSS — is gated behind an
    // Ed25519-signed, path-bound, five-minute CLAUDE_CDP_AUTH token. So instead of
    // changing the app, we draw over it: a click-through borderless window holding
    // a coloured border and a faint wash, positioned on the window's frame.
    //
    // Only ever the *frontmost* instance is tinted. The overlay is topmost, so
    // showing it for a background window would put a coloured rectangle on top of
    // whatever app you were actually using — which is exactly what a prototype
    // did before this gate existed.
    internal static class ClaudeDesktopOverlay
    {
        // A sample — frontmost pid plus the window list — measures at 0.4 ms, so
        // tracking at 60 Hz costs about 2.4% of one core. That's affordable while
        // a window is actually moving and wasteful when it isn't, hence three
        // rates: chase at 60 Hz for a moment after anything changes, 30 Hz while a
        // Claude instance is in front but still — so the *first* sample of a drag
        // is never the bottleneck — and ~1 Hz when it isn't in front at all.
        private static readonly TimeSpan MotionPoll = TimeSpan.FromMilliseconds(16);
        private static readonly TimeSpan ActivePoll = TimeSpan.FromMilliseconds(33);
        private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(900);

        // How long to keep chasing at 60 Hz after the last observed change, so a
        // drag that pauses mid-flight doesn't drop back to the slow rate and lag
        // when it resumes.
        private static readonly TimeSpan MotionLinger = TimeSpan.FromMilliseconds(600);

        private static long _lastMotionAt;

        private static readonly Dictionary<uint, OverlayWindow> Overlays = new();

        // Overlays are parked and reused, never closed. Constructing and
        // destroying these windows as focus moves crashed the app: Avalonia's
        // renderer segfaulted in ~AvnGlRenderingSession while presenting a
        // surface belonging to a window that had just been torn down. Hiding is
        // also far cheaper than rebuilding a native render target.
        private static readonly Stack<OverlayWindow> Parked = new();

        // Enough for a few windows across a few instances; beyond that, extra
        // overlays are simply not reused.
        private const int MaxParked = 6;
        private static DispatcherTimer? _timer;

        public static bool Enabled { get; private set; } = OrbweaverSettings.TintActiveWindow;

        // Excluded from coverage: creates real overlay windows and an Avalonia
        // timer over them.
        [ExcludeFromCodeCoverage]
        public static void Start()
        {
            if (!OperatingSystem.IsMacOS() || _timer is not null) return;

            _timer = new DispatcherTimer { Interval = IdlePoll };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        // Which Claude Desktop window, if any, should be wearing a tint right now.
        //
        // Pulled out of Tick() because it is the only *decision* in there — the
        // rest of that method asks CGWindowList where windows are and moves real
        // ones onto them, which is why it is excluded. A lambda inside an excluded
        // method is not itself excluded, incidentally: the compiler hoists it to
        // its own method and the attribute does not follow, so the predicate this
        // replaces was being counted while the method around it was not.
        //
        // Three ways to be "nothing in front", and they are easy to conflate:
        //   - no profile is running as the frontmost pid;
        //   - a pid of 0, which is what a profile that has never been launched
        //     reports, and which would otherwise match a frontmost pid of 0 and
        //     tint an instance that is not running at all;
        //   - the profile is frontmost but has opted out of the window tint while
        //     keeping its swatch and Dock icon, which is a real setting and not
        //     the same thing as the feature being off.
        //
        // And since CB-599 a fourth: the profile's overlay mode says no for its
        // native-look reading (DesktopOverlayRule), most often fallback on a
        // profile whose look Claude Desktop is already drawing. `lookStatus`
        // is the reading for a profile; tests hand one in, the app reads the
        // state file through LookStatuses.
        internal static ProfileView? TintTarget(
            IEnumerable<ProfileView> profiles, int frontmostPid,
            Func<ProfileView, DesktopLookReading?>? lookStatus = null)
        {
            var profile = profiles.FirstOrDefault(
                p => p.IsRunning && p.Pid == frontmostPid && p.Pid != 0);

            if (profile is null) return null;

            var folder = Path.GetFileName(profile.Directory);
            var mode = OrbweaverSettings.For(folder).Overlay;

            // Off and always need no reading, so none is taken for them.
            if (mode == DesktopOverlayMode.Off) return null;
            if (mode == DesktopOverlayMode.Always) return profile;

            return DesktopOverlayRule.Shows(mode, (lookStatus ?? LookStatuses.StatusFor)(profile))
                ? profile
                : null;
        }

        // The state reader's outcome per profile, read at most every couple of
        // seconds: TintTarget runs on a 33 ms tick while a window is moving,
        // and the state file changes at a session's start and attach, not
        // between frames. Read through DesktopLookNow, with the profile's app
        // version and last launch (CB-600), so a file from an earlier launch
        // or an older app does not read Applied and hide the overlay.
        internal sealed class LookStatusCache
        {
            private readonly Func<ProfileView, DesktopLookReading> _read;
            private readonly Func<DateTimeOffset> _now;
            private readonly TimeSpan _lifetime;
            private readonly Dictionary<string, (DesktopLookReading Reading, DateTimeOffset At)> _seen = new(StringComparer.Ordinal);
            private readonly object _gate = new();

            internal LookStatusCache(Func<ProfileView, DesktopLookReading> read, Func<DateTimeOffset> now, TimeSpan lifetime)
            {
                _read = read;
                _now = now;
                _lifetime = lifetime;
            }

            internal DesktopLookReading? StatusFor(ProfileView profile)
            {
                var folder = Path.GetFileName(profile.Directory);
                var now = _now();
                lock (_gate)
                {
                    if (_seen.TryGetValue(folder, out var seen) && now - seen.At < _lifetime)
                    {
                        return seen.Reading;
                    }
                }

                var reading = _read(profile);
                lock (_gate)
                {
                    _seen[folder] = (reading, now);
                }

                return reading;
            }
        }

        internal static readonly LookStatusCache LookStatuses = new(
            profile => DesktopLookNow.For(profile),
            () => DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(2));

        public static void SetEnabled(bool enabled)
        {
            if (Enabled == enabled) return;
            Enabled = enabled;
            OrbweaverSettings.TintActiveWindow = enabled;

            if (!enabled) HideAll();
            TrayController.Instance?.Refresh();
        }

        // Excluded from coverage: asks CGWindowListCopyWindowInfo where every
        // Claude Desktop window is and moves real overlay windows onto them.
        [ExcludeFromCodeCoverage]
        private static void Tick()
        {
            if (!Enabled)
            {
                HideAll();
                return;
            }

            var frontmost = MacOSWindowList.FrontmostPid();
            var profile = TintTarget(ClaudeDesktopManager.Snapshot.Profiles, frontmost);

            if (profile is null)
            {
                if (_timer is not null) _timer.Interval = IdlePoll;
                HideAll();
                return;
            }

            var colour = ClaudeDesktopColors.For(
                Path.GetFileName(profile.Directory), profile.IsDefault);

            var frames = MacOSWindowList.ForPid(frontmost);
            var live = new HashSet<uint>();
            var moved = false;

            foreach (var frame in frames)
            {
                // Windows on other Spaces are still "on screen" as far as
                // CGWindowList is concerned, but they report coordinates in that
                // Space's frame — far outside any display. Tinting one would put a
                // coloured rectangle at a nonsense position on the Space you are
                // actually looking at.
                if (!OnAVisibleScreen(frame)) continue;

                live.Add(frame.WindowId);

                if (!Overlays.TryGetValue(frame.WindowId, out var overlay))
                {
                    overlay = Parked.Count > 0 ? Parked.Pop() : new OverlayWindow();
                    Overlays[frame.WindowId] = overlay;
                    moved = true;
                }

                if (overlay.Apply(colour, frame)) moved = true;
            }

            var now = Environment.TickCount64;
            if (moved) _lastMotionAt = now;

            if (_timer is not null)
            {
                _timer.Interval = now - _lastMotionAt < MotionLinger.TotalMilliseconds
                    ? MotionPoll
                    : ActivePoll;
            }

            // Windows that closed, moved to another Space, or belong to an
            // instance that is no longer in front.
            foreach (var (id, overlay) in Overlays.ToList())
            {
                if (live.Contains(id)) continue;
                Park(overlay);
                Overlays.Remove(id);
            }
        }

        // Frames are CoreGraphics points; Avalonia screen bounds are physical
        // pixels, hence the divide by scaling. A window only counts if its centre
        // falls inside a display.
        // Excluded from coverage: compares a window-server frame against the live
        // screen list.
        [ExcludeFromCodeCoverage]
        private static bool OnAVisibleScreen(MacOSWindowList.WindowFrame frame)
        {
            var screens = (Application.Current?.ApplicationLifetime
                    as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow?.Screens;

            // No window to ask, so fall back to the overlay windows we own, and
            // failing that assume visible rather than silently tinting nothing.
            screens ??= Overlays.Values.FirstOrDefault()?.Screens;
            if (screens is null) return true;

            var centreX = frame.X + frame.Width / 2;
            var centreY = frame.Y + frame.Height / 2;

            foreach (var screen in screens.All)
            {
                var scale = screen.Scaling;
                var left = screen.Bounds.X / scale;
                var top = screen.Bounds.Y / scale;
                var right = left + screen.Bounds.Width / scale;
                var bottom = top + screen.Bounds.Height / scale;

                if (centreX >= left && centreX < right && centreY >= top && centreY < bottom) return true;
            }

            return false;
        }

        // Excluded from coverage: hides real overlay windows.
        [ExcludeFromCodeCoverage]
        private static void HideAll()
        {
            if (Overlays.Count == 0) return;

            foreach (var overlay in Overlays.Values) Park(overlay);
            Overlays.Clear();
        }

        // Excluded from coverage: hides a real overlay window and returns it to
        // the pool.
        [ExcludeFromCodeCoverage]
        private static void Park(OverlayWindow overlay)
        {
            overlay.Park();
            if (Parked.Count < MaxParked) Parked.Push(overlay);
        }

        // Excluded from coverage, as a class: there is no member of this type that
        // does anything but drive a real native window. The constructor asks for a
        // transparent, undecorated, topmost, non-activating window; Apply() calls
        // Show() and sets a native frame in physical pixels; Park() calls Hide();
        // MakeClickThrough() reaches through TryGetPlatformHandle to an NSWindow
        // and sends it setIgnoresMouseEvents: via objc_msgSend. Under the headless
        // platform there is no NSWindow to send it to, so a test could construct
        // one of these and learn only that the P/Invoke was skipped.
        //
        // The one thing in here that is a decision rather than a native call —
        // "has the frame actually changed", which drives the poll rate — is
        // reported by Apply()'s return value and observable from Tick() alone,
        // and Tick() is excluded for the same reason. Worth revisiting if this
        // window ever grows logic that is not about placing pixels on top of
        // another application.
        [ExcludeFromCodeCoverage]
        private sealed class OverlayWindow : Window
        {
            private readonly Border _frame;
            private bool _shown;

            public OverlayWindow()
            {
                WindowDecorations = WindowDecorations.None;
                Background = Brushes.Transparent;
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
                Topmost = true;
                ShowInTaskbar = false;
                ShowActivated = false;
                CanResize = false;
                SizeToContent = SizeToContent.Manual;

                _frame = new Border
                {
                    BorderThickness = new Thickness(3),
                    CornerRadius = new CornerRadius(10),
                    IsHitTestVisible = false
                };
                Content = _frame;

                // Deliberately NOT ShowOnAllSpaces, unlike the orbs. This window
                // tracks one specific window's frame, so it belongs on the Space
                // that window is on; joining all Spaces would paint its rectangle
                // onto every other Space too.
                Opened += (_, _) => MakeClickThrough();
            }

            private Color _colour;
            private MacOSWindowList.WindowFrame _applied;

            // Returns whether anything actually changed, which is what drives the
            // poll rate. Everything here is skipped when the frame is unchanged:
            // at 60 Hz a static window should cost only the sample, not a layout
            // pass and a native setFrame every tick.
            // Hidden, not closed — see the note on Parked.
            public void Park()
            {
                Hide();
                _shown = false;
                _applied = default;
            }

            public bool Apply(Color colour, MacOSWindowList.WindowFrame frame)
            {
                if (colour != _colour)
                {
                    _colour = colour;
                    _frame.BorderBrush = new SolidColorBrush(colour);

                    // A wash this faint reads as a tint without costing text
                    // contrast; the border is what identifies the window.
                    _frame.Background = new SolidColorBrush(colour, 0.07);
                }

                if (_shown && frame == _applied) return false;
                _applied = frame;

                var scale = Screens.Primary?.Scaling ?? 1.0;

                Width = frame.Width;
                Height = frame.Height;
                Position = new PixelPoint((int)(frame.X * scale), (int)(frame.Y * scale));

                if (_shown) return true;
                _shown = true;
                Show();
                return true;
            }

            // Without this the tint would swallow every click meant for Claude.
            private void MakeClickThrough()
            {
                if (!OperatingSystem.IsMacOS()) return;

                if (TryGetPlatformHandle() is IMacOSTopLevelPlatformHandle handle
                    && handle.NSWindow != IntPtr.Zero)
                {
                    objc_msgSend_bool(handle.NSWindow, sel_registerName("setIgnoresMouseEvents:"), true);
                }
            }

            [DllImport("/usr/lib/libobjc.A.dylib")]
            private static extern IntPtr sel_registerName(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
            private static extern void objc_msgSend_bool(IntPtr receiver, IntPtr selector,
                [MarshalAs(UnmanagedType.U1)] bool value);
        }
    }
}
