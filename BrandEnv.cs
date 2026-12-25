namespace Orbweaver
{
    // Every environment variable the app, its installers and its tests use to
    // redirect something, read in one place (CB-256).
    //
    // They were CLAUDE_BUDDY_<name> until the rename and are ORBWEAVER_<name>
    // now. The old spelling still works: a developer's shell profile, a CI
    // job somebody wrote by hand or a launchd plist can carry the old name for
    // years, and a test seam that silently stops redirecting does not fail —
    // it writes into the real settings.json, the real log directory, the real
    // bundle cache. So the new name wins and the old one is the fallback,
    // here and in the copies the shell installers carry (their brand_env
    // function), and nowhere else.
    //
    // One helper rather than nine copies of a two-name read, so the fallback
    // can be deleted by one grep for LegacyPrefix: nothing outside this file
    // spells the old prefix in C#, and LogDirSingleReadSiteTests holds every
    // read of either spelling to this file.
    //
    // An empty value counts as unset on both spellings, matching every read
    // this replaced (`is { Length: > 0 }`) and CrashLogFormatTests' case that
    // sets "" to mean "not redirected". Without that an exported-but-empty
    // ORBWEAVER_SETTINGS_DIR would shadow a real legacy value with nothing.
    internal static class BrandEnv
    {
        internal const string Prefix = "ORBWEAVER_";
        internal const string LegacyPrefix = "CLAUDE_BUDDY_";

        // The suffixes, one per variable. The first eight are read by the app,
        // the two *Tests ones by the test suites' opt-in gates, and the
        // shell-script ones (install-hooks.sh, stop-installed-buddy.sh, the team
        // resolver) only by those scripts, listed here so BrandEnvTests can hold
        // the whole set to one list.
        internal const string SettingsDir = "SETTINGS_DIR";
        internal const string LogDir = "LOG_DIR";
        internal const string StatusRoot = "STATUS_ROOT";
        internal const string BundleRoot = "BUNDLE_ROOT";
        internal const string ProfileRoot = "PROFILE_ROOT";
        // CB-601: "0" turns the Windows taskbar identity service off.
        internal const string TaskbarIdentity = "TASKBAR_IDENTITY";
        internal const string NoCredentialStore = "NO_CREDENTIAL_STORE";
        internal const string PersonaWalkCeiling = "PERSONA_WALK_CEILING";
        internal const string MirrorLog = "MIRROR_LOG";
        internal const string LocalGateShadow = "LOCAL_GATE_SHADOW";
        internal const string LiveBridgeTests = "LIVE_BRIDGE_TESTS";
        internal const string LaunchTests = "LAUNCH_TESTS";
        internal const string LiveDaemonTests = "LIVE_DAEMON_TESTS";
        internal const string KeepAliveDryRun = "KEEPALIVE_DRY_RUN";
        internal const string LaunchAgentsDir = "LAUNCHAGENTS_DIR";
        internal const string KeepAliveAppCandidates = "KEEPALIVE_APP_CANDIDATES";
        internal const string StopGraceSeconds = "STOP_GRACE_SECONDS";

        // CB-291. PERSONAS is read by the app (PersonaPool) and by the team
        // resolver script: the folder holding a user's shared profiles/, roles/
        // and teams/. The other two are the resolver script's own test seams:
        // where its built-in roles are, and which instance names count as live
        // (so a test never depends on what happens to be running). No older
        // spelling of any of them ever existed; they are listed so the one
        // list is complete, and so BrandEnv.Get gives them the same precedence
        // as the rest.
        internal const string Personas = "PERSONAS";
        internal const string TeamBuiltinRoles = "BUILTIN_ROLES";
        internal const string TeamLiveNames = "LIVE_NAMES";
        internal const string TeamWindowsUsers = "WINDOWS_USERS";

        // CB-270 Stage 6. The probe's own switches (tools/openclaw-probe): the
        // scopes and caps it asks for in place of the app's, and the opt-in that
        // lets its `approvals resolve` mode answer a real approval. No older
        // spelling ever existed; they are here for the one list and the same
        // precedence. ALLOW_RESOLVE is read as exactly "1" and nothing else.
        internal const string ProbeScopes = "PROBE_SCOPES";
        internal const string ProbeCaps = "PROBE_CAPS";
        internal const string ProbeAllowResolve = "PROBE_ALLOW_RESOLVE";

        // CB-308, the auto-updater's two test levers. FEED_URL replaces the GitHub
        // API base the update check talks to (a fixture server in a test), and
        // CURRENT_VERSION makes the running build claim to be an older one, so a
        // real current release looks newer without building an old binary. Neither
        // had an older spelling.
        internal const string UpdateFeedUrl = "UPDATE_FEED_URL";
        internal const string UpdateCurrentVersion = "UPDATE_CURRENT_VERSION";

        // Opt-in gate on the one test that talks to the real api.github.com and
        // downloads a real installer (UpdateRealNetworkTests). CI must never set it.
        internal const string NetworkTests = "NETWORK_TESTS";

        // CB-314: opt-in gate on the one test that writes a real item into the
        // login Keychain (RelaySecretStorePlatformTests). CI must never set it.
        internal const string KeychainTests = "KEYCHAIN_TESTS";

        // CB-314: where the phone relay is, for a test or QA's stub relay —
        // the same shape as UPDATE_FEED_URL. Unset means the real relay.
        internal const string RelayUrl = "RELAY_URL";

        // CB-314: scripted pairing for an end-to-end harness (RelayTestHooks).
        // Explicit opt-in only; nothing sets it by default.
        internal const string RelayTestHooks = "RELAY_TEST_HOOKS";

        // CB-437: a harness drives an orb's right-click menu on a machine where synthetic input cannot open
        // one (OrbTestHooks). Explicit opt-in only; nothing sets it by default.
        internal const string OrbTestHooks = "ORB_MENU_TEST_HOOKS";

        // CB-323: the hour gate's desktop activity log (RelayActivityLog), a
        // path. Unset means no log. No older spelling ever existed.
        internal const string ActivityLog = "ACTIVITY_LOG";

        // CB-394: the status hook's deadline, in tenths of a second, for each
        // Codex-daemon ps/lsof/tmux lookup. Unset means 20 (2 s); a test sets it
        // short. No older spelling ever existed.
        internal const string HookLookupTimeoutDs = "HOOK_LOOKUP_TIMEOUT_DS";

        // CB-443: opt-in gate on the one test that drives the chat panel against
        // a real Paperclip (PaperclipChatLiveProofTests). Its value is the path
        // of a settings file holding the address, ids and two keys, so the keys
        // never sit in an environment. CI must never set it.
        internal const string PaperclipLive = "PAPERCLIP_LIVE";

        // CB-560: opt-in gates on the live proofs that a real Claude Code session is
        // answered from the chat panel and from a peer (AskRequestLiveProofTests,
        // MirrorRoundTripTests.AskLive). ASK_LIVE=1 runs them; ASK_LIVE_KEEP=1 keeps
        // the scratch folder for reading afterwards. CI must never set either.
        internal const string AskLive = "ASK_LIVE";
        internal const string AskLiveKeep = "ASK_LIVE_KEEP";

        // CB-552: opt-in gate on the live proof of CLI chat pictures
        // (CliPicturesLiveProofTests): a real transcript drawn by the real
        // session and panel on this machine. PICTURES_LIVE is the transcript and
        // runs the test; the rest are optional. CI must never set them.
        internal const string PicturesLive = "PICTURES_LIVE";
        internal const string PicturesLiveCwd = "PICTURES_LIVE_CWD";
        internal const string PicturesLiveCli = "PICTURES_LIVE_CLI";
        internal const string PicturesLiveExpect = "PICTURES_LIVE_EXPECT";
        internal const string PicturesLiveExpectFirst = "PICTURES_LIVE_EXPECT_FIRST";
        internal const string PicturesLiveOut = "PICTURES_LIVE_OUT";

        // CB-466, the anonymous install count. INSTALL_PING=0/off/false disables it
        // whatever the setting says; INTERNAL=1 marks the install as ours; and
        // INSTALL_PING_URL replaces the analytics base URL (a fixture in a test),
        // the same shape as UPDATE_FEED_URL. None had an older spelling.
        internal const string InstallPing = "INSTALL_PING";
        internal const string InternalInstall = "INTERNAL";
        internal const string InstallPingUrl = "INSTALL_PING_URL";

        // CB-382: the integration test host's watchdog (HostWatchdog), test-only.
        // TEST_STALL_SECONDS is how long the host may show no progress before it
        // is killed; WATCHDOG_SELFTEST_HANG makes the watchdog's own child host
        // hang on purpose; WATCHDOG_REPORT is a file the watchdog also writes its
        // kill report to, so the self-test reads the report from disk instead of
        // from a stderr stream that dies with the host. None had an older spelling.
        internal const string TestStallSeconds = "TEST_STALL_SECONDS";
        internal const string WatchdogSelftestHang = "WATCHDOG_SELFTEST_HANG";
        internal const string WatchdogReport = "WATCHDOG_REPORT";

        // OrbweaverAsk.sh/.ps1's polling intervals (CB-560): how often it looks at
        // the app, how long a frozen heartbeat is tolerated, how long it polls fast, and how long an
        // absent app gets before the question is given up.
        // Read only by those two scripts, and only so a test need not wait out 30 s
        // per case. New in CB-560, so no older spelling.
        internal const string AskCheckSeconds = "ASK_CHECK_SECONDS";
        internal const string AskFrozenSeconds = "ASK_FROZEN_SECONDS";
        internal const string AskFastSeconds = "ASK_FAST_SECONDS";
        internal const string AskGraceSeconds = "ASK_GRACE_SECONDS";

        // CB-568's desk-panel live proof (TeammateDeskLiveProofTests), test-only: PROOF=1 runs it, PANE is the lead's
        // tmux pane id, ANSWER is yes or no. New in CB-568, so no older spelling.
        internal const string TeammateLiveProof = "TEAMMATE_LIVE_PROOF";
        internal const string TeammateLivePane = "TEAMMATE_LIVE_PANE";
        internal const string TeammateLiveAnswer = "TEAMMATE_LIVE_ANSWER";

        // CB-556: the file tools/headless-path.sh writes its block into instead of ~/.zshenv. Test-only: every suite's
        // bootstrap sets it to a scratch file so nothing can touch a real one. New in CB-556, so no older spelling.
        internal const string Zshenv = "ZSHENV";

        // CB-594: the look file Orbweaver names on the Claude Desktop it launches,
        // read by the orbweaver-account-look mod inside that app's sessions. Not an
        // override this app reads: it is set on another process, and its full
        // spelling is fixed by the look contract (CB-580), so nothing reads it
        // through Get and there is no older spelling.
        internal const string DesktopLook = "DESKTOP_LOOK";

        internal static readonly IReadOnlyList<string> All =
        [
            SettingsDir, LogDir, StatusRoot, BundleRoot, ProfileRoot, TaskbarIdentity,
            NoCredentialStore, PersonaWalkCeiling, MirrorLog, LocalGateShadow,
            LiveBridgeTests, LaunchTests, LiveDaemonTests,
            KeepAliveDryRun, LaunchAgentsDir, KeepAliveAppCandidates, StopGraceSeconds,
            Personas, TeamBuiltinRoles, TeamLiveNames, TeamWindowsUsers,
            ProbeScopes, ProbeCaps, ProbeAllowResolve,
            UpdateFeedUrl, UpdateCurrentVersion, NetworkTests, KeychainTests, RelayUrl, RelayTestHooks, OrbTestHooks, ActivityLog,
            HookLookupTimeoutDs, PaperclipLive, AskLive, AskLiveKeep,
            PicturesLive, PicturesLiveCwd, PicturesLiveCli, PicturesLiveExpect, PicturesLiveExpectFirst, PicturesLiveOut,
            InstallPing, InternalInstall, InstallPingUrl,
            AskCheckSeconds, AskFrozenSeconds, AskFastSeconds, AskGraceSeconds,
            TestStallSeconds, WatchdogSelftestHang, WatchdogReport,
            TeammateLiveProof, TeammateLivePane, TeammateLiveAnswer,
            Zshenv,
            DesktopLook,
        ];

        // Pure: the environment is a parameter, so the precedence is a test
        // with no process state behind it, and so the two callers that already
        // took an injected reader (DataDirMigration, LegacyHookCleanup) keep
        // taking one.
        internal static string? Get(string suffix, Func<string, string?> env) =>
            NonEmpty(env(Prefix + suffix)) ?? NonEmpty(env(LegacyPrefix + suffix));

        internal static string? Get(string suffix) => Get(suffix, Environment.GetEnvironmentVariable);

        // The spelling to set. Tests and the app's own subprocess launches use
        // this rather than a literal, so a setter cannot drift onto the old name.
        internal static string Name(string suffix) => Prefix + suffix;

        private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
