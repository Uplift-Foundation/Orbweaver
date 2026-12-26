using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

// Every [AvaloniaFact] in this assembly shares one Avalonia application and
// one headless dispatcher (see TestAppBuilder) — there is no per-test
// instance to isolate them. xUnit's default is to run different test
// classes as separate collections in parallel, on separate threads, which
// against a single shared dispatcher means real concurrent construction of
// Window objects from multiple threads — a plausible contributor to the
// intermittent KeyNotFoundException for "fonts:SystemFonts" documented on
// TestAppBuilder.WarmUpFontManager.
//
// On its own, this setting did NOT stop that failure recurring in CI
// (confirmed by reproducing it on real hardware with this exact setting in
// place) — it is one piece of a defense-in-depth stack alongside the
// warm-up and the CI-level retry (see ci.yml), not a fix by itself. Kept
// because it can only reduce the odds of a documented, still-not-fully-
// understood upstream race, never increase them, and disabling
// parallelization costs nothing here — 108 tests across three suites run
// in under two seconds regardless.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Orbweaver.Tests;

// Runs before any test in this assembly touches a single line of app code.
//
// OrbweaverSettings.Directory is a static property read lazily, but the
// model behind it (OrbweaverSettings.Load) is cached for the process once
// read — see OrbweaverSettings.ReloadForTests's own comment. The danger
// this heads off is real and cheap to hit by accident: OrbWindow's
// constructor has a field initializer,
// `private readonly SolidColorBrush _orbBrush = new(OrbColors.Idle);`,
// which reads OrbweaverSettings.IdleColor the moment an OrbWindow is
// constructed — before a test method's own body runs a single statement.
// Point ORBWEAVER_SETTINGS_DIR at a fresh, private scratch directory
// before that happens, or the very first OrbWindow built anywhere in this
// suite reads (and, on a save, writes) the developer's real settings.json.
//
// [ModuleInitializer] runs once per assembly load, ahead of any test
// collection, and ahead of the Avalonia headless bootstrap in
// TestAppBuilder — both of which is required, since AppBuilder.Configure
// touches OrbweaverSettings too (App.axaml.cs reads it while composing
// styles).
internal static class TestBootstrap
{
    internal static string? BootProfileRoot { get; private set; }
    internal static string? BootBundleRoot { get; private set; }
    internal static bool BootRefreshOff { get; private set; }

    [ModuleInitializer]
    public static void Initialize()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "cb-uitests-" + Guid.NewGuid());
        Directory.CreateDirectory(scratch);

        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", scratch);
        // CB-610: a profile root and a bundle root of the host's own, empty, so
        // nothing in this suite ever reads the machine's real Claude Desktop
        // profiles or cloned bundles; and the background refresh switched off,
        // because building a profile row kicks one, and it would publish over a
        // test's adopted snapshot and write look files into its settings folder
        // from a pool thread. A test that needs the real refresh turns it on.
        Environment.SetEnvironmentVariable("ORBWEAVER_PROFILE_ROOT", Directory.CreateTempSubdirectory("cb-ui-profiles-").FullName);
        Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", Directory.CreateTempSubdirectory("cb-ui-bundles-").FullName);
        ClaudeDesktopManager.BackgroundRefreshOff = true;
        // What the two variables held once this ran, read back rather than
        // remembered, so BootstrapRootsTests fails if either line above goes.
        // Captured here because other tests point the variables elsewhere.
        BootProfileRoot = Environment.GetEnvironmentVariable("ORBWEAVER_PROFILE_ROOT");
        BootBundleRoot = Environment.GetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT");
        BootRefreshOff = ClaudeDesktopManager.BackgroundRefreshOff;

        // Where LocalPersona's walk up from a session's directory stops. The
        // scratch projects these tests build live under the temp directory,
        // which on Windows is inside the developer's home, so an unbounded walk
        // reaches the real home CLAUDE.md and the persona it imports — and
        // every test expecting "no persona", or its own fixture's, gets the
        // developer's instead. Ceilinged at the temp directory itself: the walk
        // still climbs through every scratch ancestor a test builds.
        Environment.SetEnvironmentVariable(
            "ORBWEAVER_PERSONA_WALK_CEILING", Path.GetTempPath());

        // No test in this assembly asks the OS for a credential. On macOS the
        // cloud arm's credential lives in the login Keychain, and reading it from
        // another application raises a consent dialog — which, headless, nobody
        // answers: the read waits out its forty-five-second budget, leaks the pool
        // thread parked inside Security.framework, and repeats for the next test
        // that gets there. It is invisible in CI, where no such Keychain item
        // exists and the query fails fast, and it only bites on a machine where
        // somebody has actually logged in. Set here with the settings seam above,
        // before any static constructor can run.
        Environment.SetEnvironmentVariable("ORBWEAVER_NO_CREDENTIAL_STORE", "1");

        // CB-466: no suite ever sends the anonymous install ping.
        Environment.SetEnvironmentVariable("ORBWEAVER_INSTALL_PING", "0");

        // The floor under CrashLog.Directory (CB-285). Every ClaudeCloudChatSession
        // writes its decisions to cloud-chat.log there unless a test hands it its
        // own Log, and this assembly builds sessions that do not — so, left unset,
        // a run wrote into the developer's real ~/Library/Logs/Orbweaver. Only
        // IntegrationTests pointed it at scratch before; see its TestBootstrap for
        // why one assembly-wide directory rather than one per class.
        Environment.SetEnvironmentVariable(
            "ORBWEAVER_LOG_DIR",
            Path.Combine(Path.GetTempPath(), "cb-uitests-log-" + Guid.NewGuid()));

        // Where StatusDirectory.Path() puts settings-errors.log — left unset,
        // every suite run appends failure traces to the developer's real
        // $TMPDIR/orbweaver/settings-errors.log (CB-17).
        //
        // ORBWEAVER_STATUS_ROOT, not TMPDIR: moving TMPDIR from inside the
        // test process breaks the coverage collector's IPC and cost this repo
        // its added-line coverage rule for a while. See IntegrationTests'
        // TestBootstrap for the full reasoning (CB-172).
        var statusRoot = Path.Combine(
            Path.GetTempPath(), "cbt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(statusRoot);
        Environment.SetEnvironmentVariable("ORBWEAVER_STATUS_ROOT", statusRoot);

        // CB-556: the ~/.zshenv block writer (tools/headless-path.sh) reads
        // this before $HOME, so no suite can ever touch a real ~/.zshenv, not
        // a test that runs install-hooks.sh and not the Settings switch's
        // runner. A file that does not exist yet; the block's tests make it.
        Environment.SetEnvironmentVariable(
            "ORBWEAVER_ZSHENV", Path.Combine(statusRoot, "zshenv-guard"));

        // CB-168: no test in this assembly, including one nobody has
        // written yet, may reach a real speech engine or chime process — see
        // TextToSpeech.SilenceForTests and ChimePlayer.SilenceForTests for
        // why this has to be a process-wide guard rather than trusted to
        // every call site remembering its own seam. Set here because this is
        // the assembly where it was actually found: OrbWindowSpeakTests and
        // TurnSummarySpeechTests posted a real Speak call via
        // Dispatcher.UIThread.Post without ever awaiting it, and the posted
        // job ran on whichever later test next pumped the dispatcher.
        TextToSpeech.SilenceForTests = true;
        // CB-404: no run-controls probe (claude -p, codex app-server) ever starts in a suite.
        RunSourcesLive.ProbesOffForTests = true;
        ChimePlayer.SilenceForTests = true;

        // CB-302: no test reads the developer's real mouse. ThoughtBubbles and
        // the flyout watch ask CursorProbe where the cursor is; null is "unknown",
        // which falls back to IsPointerOver exactly as before. Tests that need a
        // cursor set one and put this back.
        CursorProbe.Read = () => null;

        // CB-284: no test in this assembly opens a real browser. A link in a
        // chat bubble opens through ChatLinks.Open on a click, and a
        // synthesized click is exactly what these tests make; tests that want
        // to see what would have opened swap in a recorder and put this back.
        ChatLinks.Open = _ => false;
        ChatLinks.OpenFile = _ => false;
        ChatLinks.RevealFile = _ => false;

        OrbweaverSettings.ReloadForTests();
    }
}
