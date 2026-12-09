using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-547: the Claude Code credential is read through a `security` child, never
// in-process. The decisions — argument vector, exit-code mapping, hex decoding,
// timeout, stamp parsing — are tested here against a fake ISecurityCli. The real
// child is MacOSKeychainCliProcessTests. No secret value appears in an assertion
// message: values are compared, never printed.
public class MacOSKeychainCliTests
{
    // Answers the access-list probe (dump-keychain) and the read separately, since
    // every read now makes both calls. By default the probe says the item is
    // prompt-free for `service`/`account`.
    private sealed class FakeCli(SecurityCliResult result, SecurityCliResult? dump = null,
        string service = "svc", string account = "u") : ISecurityCli
    {
        internal List<IReadOnlyList<string>> Calls { get; } = new();
        internal TimeSpan? Timeout { get; private set; }
        internal IReadOnlyList<string> Find => Calls.Single(c => c[0] == "find-generic-password");
        internal bool Read => Calls.Any(c => c[0] == "find-generic-password" && c.Contains("-w"));

        public SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add(arguments);
            Timeout = timeout;
            return arguments[0] == "dump-keychain"
                ? dump ?? new SecurityCliResult(true, false, 0, Dump(service, account, TrustsSecurity))
                : result;
        }
    }

    private const string TrustsSecurity = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                don't-require-password
                description: d
                applications (1):
                    0: /usr/bin/security (OK)
                        requirement: identifier "com.apple.security" and anchor apple
            entry 1:
                authorizations (1): encrypt
                don't-require-password
                description: d
                applications: <null>
            entry 2:
                authorizations (1): change_acl
                don't-require-password
                description: d
                applications (0):
        """;

    private static string Dump(string service, string account, string entries) =>
        $"keychain: \"/Users/x/Library/Keychains/login.keychain-db\"\nversion: 256\nclass: \"genp\"\nattributes:\n    \"acct\"<blob>=\"{account}\"\n    \"svce\"<blob>=\"{service}\"\naccess: 3 entries\n{entries}\n";

    private static SecurityCliResult Exit(int code, string output = "") => new(true, false, code, output);

    [Fact]
    public void TheReadAsksForTheSecretByAccountAndServiceWithoutAShell()
    {
        var cli = new FakeCli(Exit(0, "{}\n"), account: "someone");

        MacOSKeychain.ReadGenericPassword("svc", cli, "someone");

        Assert.Equal(new[] { "find-generic-password", "-a", "someone", "-s", "svc", "-w" }, cli.Find);
        Assert.Equal(MacOSKeychain.Timeout, cli.Timeout);
    }

    [Fact]
    public void TheAccountDefaultsToTheSignedInUser()
    {
        var cli = new FakeCli(Exit(0, "{}\n"), account: Environment.UserName);

        MacOSKeychain.ReadGenericPassword("svc", cli);

        Assert.Equal(Environment.UserName, cli.Find[2]);
    }

    [Fact]
    public void TheStampQueryHasNoSecretFlag()
    {
        var cli = new FakeCli(Exit(0, ""));

        MacOSKeychain.ModificationStamp("svc", cli, "someone");

        Assert.Equal(new[] { "find-generic-password", "-a", "someone", "-s", "svc" }, cli.Find);
        Assert.Equal(MacOSKeychain.Timeout, cli.Timeout);
    }

    [Fact]
    public void TheFiveSecondTimeoutIsWellInsideTheCallersBudget()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), MacOSKeychain.Timeout);
        Assert.True(MacOSKeychain.Timeout < ClaudeCliCredentials.UnmeasuredReadBudget);
    }

    [Fact]
    public void APlainValueIsReturnedWithoutItsTrailingNewline()
    {
        var (outcome, json, detail) = MacOSKeychain.ReadGenericPassword("svc",
            new FakeCli(Exit(0, "{\"a\":1}\n")), "u");

        Assert.Equal(CredentialOutcome.Found, outcome);
        Assert.Equal("{\"a\":1}", json);
        Assert.Null(detail);
    }

    [Fact]
    public void AHexEncodedValueIsDecodedToTheOriginalText()
    {
        var original = "{\n  \"name\": \"h\u00e9llo\"\n}";
        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(original)).ToLowerInvariant();

        var (outcome, json, _) = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(Exit(0, hex + "\n")), "u");

        Assert.Equal(CredentialOutcome.Found, outcome);
        Assert.Equal(original, json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("ff\n")]         // hex of a lone 0xff: not UTF-8
    public void AnEmptyOrNonTextValueIsMalformed(string output)
    {
        var (outcome, json, detail) = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(Exit(0, output)), "u");

        Assert.Equal(CredentialOutcome.Malformed, outcome);
        Assert.Null(json);
        Assert.NotNull(detail);
    }

    [Fact]
    public void TrailingWhitespaceInAPlainValueSurvivesExceptTheOneNewline()
    {
        Assert.Equal("{\"a\":1}  ", MacOSKeychain.DecodeOutput("{\"a\":1}  \n"));
        Assert.Equal("{\"a\":1}\n", MacOSKeychain.DecodeOutput("{\"a\":1}\n\n"));
    }

    [Fact]
    public void NonAsciiJsonComesBackHexEncodedAndIsDecoded()
    {
        var original = "{\"name\":\"Ren\u00e9e \u2713\"}";
        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(original)).ToLowerInvariant();

        Assert.Equal(original, MacOSKeychain.DecodeOutput(hex + "\n"));
    }

    [Fact]
    public void AValueThatIsNotHexIsLeftAlone()
    {
        Assert.Equal("abc", MacOSKeychain.DecodeOutput("abc"));
        Assert.Equal("{\"a\":\"ff\"}", MacOSKeychain.DecodeOutput("{\"a\":\"ff\"}\n"));
        Assert.Equal("\0", MacOSKeychain.DecodeOutput("00"));   // a NUL byte is still text, not empty
    }

    // The measured codes: 44 = errSecItemNotFound, 36 = errSecInteractionNotAllowed.
    // 51 and 128 follow from the same low-byte rule and were not produced on the
    // machine; the rest are Unreadable.
    [Theory]
    [InlineData(44, nameof(CredentialOutcome.NotLoggedIn), "no Claude Code login")]
    [InlineData(36, nameof(CredentialOutcome.CannotPrompt), "locked")]
    [InlineData(51, nameof(CredentialOutcome.Denied), "refused")]
    [InlineData(128, nameof(CredentialOutcome.Denied), "refused")]
    [InlineData(1, nameof(CredentialOutcome.Unreadable), "status 1")]
    [InlineData(-1, nameof(CredentialOutcome.Unreadable), "status -1")]
    public void TheExitCodeIsTheOsStatusLowByte(int exit, string expectedName, string detailPart)
    {
        var expected = Enum.Parse<CredentialOutcome>(expectedName);
        var (outcome, json, detail) = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(Exit(exit, "leaked")), "u");

        Assert.Equal(expected, outcome);
        Assert.Equal(expected, MacOSKeychain.OutcomeForExit(exit));
        Assert.Null(json);
        Assert.Contains(detailPart, detail);
        Assert.DoesNotContain("leaked", detail);
    }

    [Fact]
    public void AChildThatDidNotAnswerIsNoAnswerAndNothingElse()
    {
        var (outcome, json, detail) = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(SecurityCliResult.Hung), "u");

        Assert.Equal(CredentialOutcome.NoAnswer, outcome);
        Assert.Null(json);
        Assert.Contains("did not answer", detail);
    }

    [Fact]
    public void AToolThatCouldNotBeStartedIsUnreadable()
    {
        var (outcome, _, detail) = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(SecurityCliResult.NotStarted), "u");

        Assert.Equal(CredentialOutcome.Unreadable, outcome);
        Assert.Contains("could not be started", detail);
    }

    // ---- the access-list gate -------------------------------------------------

    private static (CredentialOutcome Outcome, string? Detail, FakeCli Cli) ReadWithEntries(string entries,
        string service = "svc", string account = "u", int dumpExit = 0)
    {
        var cli = new FakeCli(Exit(0, "{\"a\":1}\n"), new SecurityCliResult(true, false, dumpExit, Dump(service, account, entries)));
        var (outcome, _, detail) = MacOSKeychain.ReadGenericPassword("svc", cli, "u");
        return (outcome, detail, cli);
    }

    [Fact]
    public void AnItemThatTrustsSecurityIsReadAfterTheProbe()
    {
        var (outcome, _, cli) = ReadWithEntries(TrustsSecurity);

        Assert.Equal(CredentialOutcome.Found, outcome);
        Assert.Equal(new[] { "dump-keychain", "-a" }, cli.Calls[0]);
        Assert.Equal("find-generic-password", cli.Calls[1][0]);
    }

    [Fact]
    public void TheProbeNeverAsksForSecrets()
    {
        var cli = new FakeCli(Exit(0, "{}\n"));
        MacOSKeychain.ReadGenericPassword("svc", cli, "u");

        Assert.DoesNotContain("-d", cli.Calls[0]);
        Assert.Equal(new[] { "dump-keychain", "-a" }, cli.Calls[0]);
    }

    private const string NoApps = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                don't-require-password
                description: d
                applications (0):
            entry 1:
                authorizations (1): encrypt
                don't-require-password
                description: d
                applications: <null>
        """;

    private const string OtherApp = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                don't-require-password
                description: d
                applications (1):
                    0: /usr/bin/true (OK)
        """;

    private const string AnyApp = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                don't-require-password
                description: d
                applications: <null>
        """;

    private const string NeedsPassword = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                require-password
                description: d
                applications: <null>
        """;

    private const string StaleTrust = """
            entry 0:
                authorizations (6): decrypt derive export_clear export_wrapped mac sign
                don't-require-password
                description: d
                applications (1):
                    0: /usr/bin/security (invalid)
        """;

    [Theory]
    [InlineData(nameof(NoApps))]
    [InlineData(nameof(OtherApp))]
    [InlineData(nameof(NeedsPassword))]
    [InlineData(nameof(StaleTrust))]
    public void AnItemThatWouldPromptIsNeverRead(string which)
    {
        var entries = which switch
        {
            nameof(NoApps) => NoApps, nameof(OtherApp) => OtherApp,
            nameof(NeedsPassword) => NeedsPassword, _ => StaleTrust,
        };

        var (outcome, detail, cli) = ReadWithEntries(entries);

        Assert.Equal(CredentialOutcome.NoAnswer, outcome);
        Assert.Contains("would ask", detail);
        Assert.False(cli.Read);
    }

    [Fact]
    public void AnyApplicationEntryMeansTheChildWillNotPrompt()
    {
        Assert.Equal(CredentialOutcome.Found, ReadWithEntries(AnyApp).Outcome);
    }

    [Fact]
    public void AnEncryptOnlyAnyAppEntryDoesNotCountAsDecrypt()
    {
        // NoApps carries an any-app *encrypt* entry; it must not satisfy the gate.
        Assert.Equal(MacOSKeychain.ItemAccess.WouldPrompt, MacOSKeychain.AccessFrom(Dump("svc", "u", NoApps), "svc", "u"));
    }

    [Fact]
    public void AnItemWhoseAccessListCouldNotBeReadIsNotReadAndRetriesLater()
    {
        // The block is there with attributes, but the tool printed no access list.
        var dump = "keychain: \"/x\"\nclass: \"genp\"\nattributes:\n    \"acct\"<blob>=\"u\"\n    \"svce\"<blob>=\"svc\"\n";
        var cli = new FakeCli(Exit(0, "{}\n"), new SecurityCliResult(true, false, 1, dump));

        var (outcome, _, detail) = MacOSKeychain.ReadGenericPassword("svc", cli, "u");

        Assert.Equal(CredentialOutcome.CannotPrompt, outcome);
        Assert.Contains("access list", detail);
        Assert.False(cli.Read);
    }

    [Fact]
    public void AnItemAbsentFromTheDumpIsNotLoggedInOrTheDumpsOwnFailure()
    {
        var other = new SecurityCliResult(true, false, 0, Dump("other-service", "u", TrustsSecurity));
        Assert.Equal(CredentialOutcome.NotLoggedIn,
            MacOSKeychain.ReadGenericPassword("svc", new FakeCli(Exit(0, "x"), other), "u").Outcome);

        var failed = new SecurityCliResult(true, false, 36, "");
        Assert.Equal(CredentialOutcome.CannotPrompt,
            MacOSKeychain.ReadGenericPassword("svc", new FakeCli(Exit(0, "x"), failed), "u").Outcome);
    }

    [Fact]
    public void AHungOrUnstartableProbeNeverReachesTheRead()
    {
        var hung = new FakeCli(Exit(0, "x"), SecurityCliResult.Hung);
        Assert.Equal(CredentialOutcome.NoAnswer, MacOSKeychain.ReadGenericPassword("svc", hung, "u").Outcome);
        Assert.False(hung.Read);

        var missing = new FakeCli(Exit(0, "x"), SecurityCliResult.NotStarted);
        Assert.Equal(CredentialOutcome.Unreadable, MacOSKeychain.ReadGenericPassword("svc", missing, "u").Outcome);
        Assert.False(missing.Read);
    }

    [Fact]
    public void OnlyTheMatchingServiceAndAccountAreJudged()
    {
        // A prompt-free item under another account must not vouch for ours.
        var dump = Dump("svc", "someone-else", TrustsSecurity) + Dump("svc", "u", NoApps);

        Assert.Equal(MacOSKeychain.ItemAccess.WouldPrompt, MacOSKeychain.AccessFrom(dump, "svc", "u"));
        Assert.Equal(MacOSKeychain.ItemAccess.PromptFree, MacOSKeychain.AccessFrom(dump, "svc", "someone-else"));
        Assert.Equal(MacOSKeychain.ItemAccess.Absent, MacOSKeychain.AccessFrom(dump, "nope", "u"));
    }

    private const string Attributes = """
        keychain: "/Users/x/Library/Keychains/login.keychain-db"
        class: "genp"
        attributes:
            "acct"<blob>="x"
            "mdat"<timedate>=0x32303236313230393030323133345A00  "20261209002134Z\000"
            "svce"<blob>="Claude Code-credentials"
        """;

    [Fact]
    public void TheStampIsTheModificationDateWithoutItsNul()
    {
        Assert.Equal("20261209002134Z", MacOSKeychain.StampFrom(Attributes));
        Assert.Equal("20261209002134Z", MacOSKeychain.ModificationStamp("svc", new FakeCli(Exit(0, Attributes)), "x"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"mdat\"<timedate>=<NULL>")]
    [InlineData("\"mdat\"<timedate>=\"\\000\"")]
    public void AnAttributeListWithoutADateHasNoStamp(string attributes)
    {
        Assert.Null(MacOSKeychain.StampFrom(attributes));
    }

    [Fact]
    public void AFailedOrHungStampQueryHasNoStamp()
    {
        Assert.Null(MacOSKeychain.ModificationStamp("svc", new FakeCli(Exit(44, Attributes)), "x"));
        Assert.Null(MacOSKeychain.ModificationStamp("svc", new FakeCli(SecurityCliResult.Hung), "x"));
        Assert.Null(MacOSKeychain.ModificationStamp("svc", new FakeCli(SecurityCliResult.NotStarted), "x"));
    }
}

// The real child, on a platform that has /bin/sh. Nothing here touches a Keychain:
// the runner is pointed at ordinary programs so the timeout, the kill of the whole
// tree, the closed stdin and the argument handling are measured, not assumed.
public class MacOSKeychainCliProcessTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    [UnixModeFact]
    public void StdoutAndExitCodeComeBack()
    {
        var result = new SecurityCliProcess("/bin/sh").Run(new[] { "-c", "printf hello; exit 44" }, Plenty);

        Assert.True(result.Started);
        Assert.False(result.TimedOut);
        Assert.Equal(44, result.ExitCode);
        Assert.Equal("hello", result.Output);
    }

    [UnixModeFact]
    public void ArgumentsReachTheChildUnparsedByAShell()
    {
        var result = new SecurityCliProcess("/bin/echo").Run(new[] { "a b;c", "$HOME", "`x`" }, Plenty);

        Assert.Equal("a b;c $HOME `x`\n", result.Output);
    }

    [UnixModeFact]
    public void StdinIsClosedSoAChildThatReadsItDoesNotWait()
    {
        var result = new SecurityCliProcess("/bin/cat").Run(Array.Empty<string>(), Plenty);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.Output);
    }

    [UnixModeFact]
    public void AChildThatNeverFinishesIsKilledWithItsDescendants()
    {
        var pids = Path.Combine(Path.GetTempPath(), "cb547-pids-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The shell backgrounds a grandchild, records both pids, then waits.
            var script = $"sleep 60 & echo $$ $! > '{pids}'; wait";
            var started = Stopwatch.StartNew();

            var result = new SecurityCliProcess("/bin/sh").Run(new[] { "-c", script }, TimeSpan.FromSeconds(1));

            Assert.True(result.Started);
            Assert.True(result.TimedOut);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(20));
            var ids = File.ReadAllText(pids).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse).ToArray();
            Assert.Equal(2, ids.Length);
            foreach (var id in ids) Assert.True(Gone(id), $"process {id} survived the kill");
        }
        finally
        {
            try { File.Delete(pids); } catch { }
        }
    }

    private static bool Gone(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try { Process.GetProcessById(pid).Dispose(); }
            catch (ArgumentException) { return true; }
            Thread.Sleep(50);
        }
        return false;
    }

    [UnixModeFact]
    public void OutputFarLargerThanAPipeBufferDoesNotDeadlock()
    {
        var result = new SecurityCliProcess("/bin/sh").Run(
            new[] { "-c", "head -c 1000000 /dev/zero | tr '\\0' 'a'" }, Plenty);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1_000_000, result.Output.Length);
    }

    [UnixModeFact]
    public void AChildThatSleepsPastTheTimeoutIsKilledPromptly()
    {
        var started = Stopwatch.StartNew();

        var result = new SecurityCliProcess("/bin/sleep").Run(new[] { "60" }, TimeSpan.FromMilliseconds(500));

        Assert.True(result.TimedOut);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void AMissingProgramIsNotStarted()
    {
        var result = new SecurityCliProcess("/nonexistent/cb547-no-such-tool").Run(new[] { "x" }, Plenty);

        Assert.Equal(SecurityCliResult.NotStarted, result);
    }

    [Fact]
    public void TheRealToolIsTheAbsolutePathTheCliUses()
    {
        Assert.Equal("/usr/bin/security", SecurityCliProcess.SecurityPath);
    }
}

// The real /usr/bin/security against a throwaway keychain file, so the exit codes
// and the `-w` encoding asserted above are checked against the tool, not only
// against a fake of what it was seen to do. The runner is wrapped to append the
// keychain path, which the production vector never carries.
public class MacOSKeychainRealToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb547-kc-" + Guid.NewGuid().ToString("N"));
    private string KeychainPath => Path.Combine(_dir, "t.keychain-db");
    private const string Account = "cb547-user";

    private sealed class InKeychain(string keychain) : ISecurityCli
    {
        internal List<string> Verbs { get; } = new();
        internal bool ReadSecret { get; private set; }

        public SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Verbs.Add(arguments[0]);
            if (arguments.Contains("-w")) ReadSecret = true;
            return new SecurityCliProcess().Run(arguments.Append(keychain).ToArray(), timeout);
        }
    }

    private bool Security(params string[] args)
    {
        var result = new SecurityCliProcess().Run(args, TimeSpan.FromSeconds(30));
        return result is { Started: true, TimedOut: false, ExitCode: 0 };
    }

    private void Make()
    {
        Directory.CreateDirectory(_dir);
        Assert.True(Security("create-keychain", "-p", "pw", KeychainPath));
        Assert.True(Security("unlock-keychain", "-p", "pw", KeychainPath));
    }

    private void Add(string service, string password, params string[] trust) =>
        Assert.True(Security(new[] { "add-generic-password", "-a", Account, "-s", service, "-w", password }
            .Concat(trust).Append(KeychainPath).ToArray()));

    public void Dispose()
    {
        if (OperatingSystem.IsMacOS()) Security("delete-keychain", KeychainPath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [MacOnlyFact]
    public void ReadsStampsAndMapsTheRealExitCodes()
    {
        Make();
        var cli = new InKeychain(KeychainPath);
        var json = "{\"claudeAiOauth\":{\"accessToken\":\"t\"}}";
        Add("svc-json", json);
        var multiline = "{\n  \"claudeAiOauth\": {\"accessToken\": \"t\"}\n}";
        Add("svc-multiline", multiline);
        Add("svc-unicode", "{\"n\":\"h\u00e9llo\"}");

        var plain = MacOSKeychain.ReadGenericPassword("svc-json", cli, Account);
        Assert.Equal(CredentialOutcome.Found, plain.Outcome);
        Assert.Equal(json, plain.Json);

        // The tool hex-encodes anything that is not one printable line.
        var viaHex = MacOSKeychain.ReadGenericPassword("svc-multiline", cli, Account);
        Assert.Equal(CredentialOutcome.Found, viaHex.Outcome);
        Assert.Equal(multiline, viaHex.Json);
        Assert.Equal("{\"n\":\"h\u00e9llo\"}", MacOSKeychain.ReadGenericPassword("svc-unicode", cli, Account).Json);

        Assert.Equal(CredentialOutcome.NotLoggedIn, MacOSKeychain.ReadGenericPassword("svc-absent", cli, Account).Outcome);

        var stamp = MacOSKeychain.ModificationStamp("svc-json", cli, Account);
        Assert.NotNull(stamp);
        Assert.Matches(@"^\d{14}Z$", stamp);
        Assert.Null(MacOSKeychain.ModificationStamp("svc-absent", cli, Account));

        // A locked keychain answers at once with 36, it does not hang.
        Assert.True(Security("lock-keychain", KeychainPath));
        var started = Stopwatch.StartNew();
        var locked = MacOSKeychain.ReadGenericPassword("svc-json", cli, Account);
        Assert.Equal(CredentialOutcome.CannotPrompt, locked.Outcome);
        Assert.True(started.Elapsed < MacOSKeychain.Timeout);
    }

    // QA measured on the mini that a `security -w` child reading an item whose
    // access list does not trust it raises a consent dialog that the kill does not
    // dismiss. The probe must say so from metadata alone and the child must never
    // run. The probe itself returns at once on both kinds of item.
    [MacOnlyFact]
    public void AnItemThatDoesNotTrustSecurityIsNeverReadAndTheProbeIsPromptFree()
    {
        Make();
        Add("svc-ordinary", "{\"a\":1}");
        Add("svc-empty-acl", "{\"b\":2}", "-T", "");
        Add("svc-other-app", "{\"c\":3}", "-T", "/usr/bin/true");

        var ordinary = new InKeychain(KeychainPath);
        var found = MacOSKeychain.ReadGenericPassword("svc-ordinary", ordinary, Account);
        Assert.Equal(CredentialOutcome.Found, found.Outcome);
        Assert.Equal(new[] { "dump-keychain", "find-generic-password" }, ordinary.Verbs);

        foreach (var service in new[] { "svc-empty-acl", "svc-other-app" })
        {
            var cli = new InKeychain(KeychainPath);
            var started = Stopwatch.StartNew();

            var read = MacOSKeychain.ReadGenericPassword(service, cli, Account);

            Assert.Equal(CredentialOutcome.NoAnswer, read.Outcome);
            Assert.Null(read.Json);
            Assert.False(cli.ReadSecret, $"{service}: the -w child must not run");
            Assert.Equal(new[] { "dump-keychain" }, cli.Verbs);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(4), "the probe answers at once, it did not wait on a dialog");
        }
    }
}
