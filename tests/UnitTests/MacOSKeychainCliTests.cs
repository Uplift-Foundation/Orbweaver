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
    // Answers the attributes query and the read separately. A result that already
    // looks like attributes (the stamp tests) is used as is, otherwise a plain
    // located-in-login answer.
    private sealed class FakeCli(SecurityCliResult result, SecurityCliResult? attributes = null) : ISecurityCli
    {
        internal List<IReadOnlyList<string>> Calls { get; } = new();
        internal TimeSpan? Timeout { get; private set; }
        internal IReadOnlyList<string> Find => Calls.Single(c => c[0] == "find-generic-password" && c.Contains("-w"));
        internal bool Read => Calls.Any(c => c[0] == "find-generic-password" && c.Contains("-w"));

        public SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add(arguments);
            Timeout = timeout;

            if (arguments[0] == "find-generic-password" && !arguments.Contains("-w") && attributes is not null)
            {
                return attributes;
            }

            return arguments[0] == "find-generic-password" && !arguments.Contains("-w")
                ? (result.Output.Contains("\"mdat\"") || result.ExitCode != 0 || !result.Started || result.TimedOut
                    ? result : new SecurityCliResult(true, false, 0, LoginKeychainLine))
                : result;
        }
    }

    private const string LoginKeychain = "/Users/x/Library/Keychains/login.keychain-db";
    private const string LoginKeychainLine = "keychain: \"" + LoginKeychain + "\"\nclass: \"genp\"\n";

    private static readonly AclEntry TrustsSecurityEntry = new(true, false, new[] { "/usr/bin/security" }, false);

    private sealed class FakeAcl(AclRead? answer = null) : IItemAclReader
    {
        internal List<(string Keychain, string Service, string Account)> Asked { get; } = new();
        public AclRead Read(string keychainPath, string service, string account)
        {
            Asked.Add((keychainPath, service, account));
            return answer ?? new AclRead(AclReadStatus.Read, new[] { TrustsSecurityEntry });
        }
    }

    private sealed class FakeLock(KeychainLockState state = KeychainLockState.Unlocked) : IKeychainLockProbe
    {
        internal List<string> Asked { get; } = new();
        public KeychainLockState Check(string keychainPath) { Asked.Add(keychainPath); return state; }
    }

    // Every read goes through the lock gate and the ACL gate; unless a test says
    // otherwise the keychain is unlocked and the item trusts /usr/bin/security.
    private static (CredentialOutcome Outcome, string? Json, string? Detail) Reading(string service,
        ISecurityCli cli, string account, ItemAccessCache? cache = null, string? stamp = null,
        IKeychainLockProbe? locks = null, IItemAclReader? acls = null, Func<DateTime>? now = null) =>
        MacOSKeychain.ReadGenericPassword(service, cli, account, cache, stamp, locks ?? new FakeLock(), acls ?? new FakeAcl(), now);

    private static SecurityCliResult Exit(int code, string output = "") => new(true, false, code, output);

    [Fact]
    public void TheReadAsksForTheSecretByAccountAndServiceWithoutAShell()
    {
        var cli = new FakeCli(Exit(0, "{}\n"));

        Reading("svc", cli, "someone");

        Assert.Equal(new[] { "find-generic-password", "-a", "someone", "-s", "svc", "-w" }, cli.Find);
        Assert.Equal(MacOSKeychain.Timeout, cli.Timeout);
    }

    [Fact]
    public void TheAccountDefaultsToTheSignedInUser()
    {
        var cli = new FakeCli(Exit(0, "{}\n"));

        Reading("svc", cli, Environment.UserName);

        Assert.Equal(Environment.UserName, cli.Find[2]);
    }

    [Fact]
    public void TheStampQueryHasNoSecretFlag()
    {
        var cli = new FakeCli(Exit(0, ""));

        MacOSKeychain.ModificationStamp("svc", cli, "someone");

        Assert.Equal(new[] { "find-generic-password", "-a", "someone", "-s", "svc" }, cli.Calls.Single());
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
        var (outcome, json, detail) = Reading("svc",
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

        var (outcome, json, _) = Reading("svc", new FakeCli(Exit(0, hex + "\n")), "u");

        Assert.Equal(CredentialOutcome.Found, outcome);
        Assert.Equal(original, json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("ff\n")]         // hex of a lone 0xff: not UTF-8
    public void AnEmptyOrNonTextValueIsMalformed(string output)
    {
        var (outcome, json, detail) = Reading("svc", new FakeCli(Exit(0, output)), "u");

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
    [InlineData(152, nameof(CredentialOutcome.Unreadable), "status 152")]   // a locked keychain from Aqua, measured; not decoded
    public void TheExitCodeIsTheOsStatusLowByte(int exit, string expectedName, string detailPart)
    {
        var expected = Enum.Parse<CredentialOutcome>(expectedName);
        var (outcome, json, detail) = Reading("svc", new FakeCli(Exit(exit, "leaked")), "u");

        Assert.Equal(expected, outcome);
        Assert.Equal(expected, MacOSKeychain.OutcomeForExit(exit));
        Assert.Null(json);
        Assert.Contains(detailPart, detail);
        Assert.DoesNotContain("leaked", detail);
    }

    [Fact]
    public void AChildThatDidNotAnswerIsCannotPromptAndRetriedNotLatched()
    {
        var (outcome, json, detail) = Reading("svc", new FakeCli(SecurityCliResult.Hung), "u");

        Assert.Equal(CredentialOutcome.CannotPrompt, outcome);
        Assert.Null(json);
        Assert.Contains("did not answer", detail);
    }

    [Fact]
    public void AToolThatCouldNotBeStartedIsUnreadable()
    {
        var (outcome, _, detail) = Reading("svc", new FakeCli(SecurityCliResult.NotStarted), "u");

        Assert.Equal(CredentialOutcome.Unreadable, outcome);
        Assert.Contains("could not be started", detail);
    }

    // ---- the access-list gate -------------------------------------------------

    private static AclRead Entries(params AclEntry[] entries) => new(AclReadStatus.Read, entries);

    private static (CredentialOutcome Outcome, string? Detail, FakeCli Cli, FakeAcl Acl) ReadWith(AclRead acl)
    {
        var cli = new FakeCli(Exit(0, "{\"a\":1}\n"));
        var reader = new FakeAcl(acl);
        var (outcome, _, detail) = Reading("svc", cli, "u", acls: reader);
        return (outcome, detail, cli, reader);
    }

    [Fact]
    public void AnItemThatTrustsSecurityIsReadAfterTheProbe()
    {
        var (outcome, _, cli, acl) = ReadWith(Entries(TrustsSecurityEntry));

        Assert.Equal(CredentialOutcome.Found, outcome);
        Assert.Equal(new[] { "find-generic-password", "-a", "u", "-s", "svc" }, cli.Calls[0]);
        Assert.Equal("-w", cli.Calls[1][^1]);
        // The ACL is read for that one item, in the keychain the attributes query named.
        Assert.Equal(new[] { (LoginKeychain, "svc", "u") }, acl.Asked);
    }

    [Fact]
    public void NoDumpOfAnyKindIsEverRun()
    {
        var cli = new FakeCli(Exit(0, "{}\n"));
        Reading("svc", cli, "u");

        Assert.DoesNotContain(cli.Calls, c => c[0] == "dump-keychain");
    }

    [Theory]
    [InlineData("no-apps")]
    [InlineData("other-app")]
    [InlineData("needs-passphrase")]
    [InlineData("encrypt-only-any-app")]
    [InlineData("no-entries")]
    public void AnItemThatWouldPromptIsNeverRead(string which)
    {
        var acl = which switch
        {
            "no-apps" => Entries(new AclEntry(true, false, Array.Empty<string>(), false)),
            "other-app" => Entries(new AclEntry(true, false, new[] { "/usr/bin/true" }, false)),
            "needs-passphrase" => Entries(new AclEntry(true, true, Array.Empty<string>(), true)),
            "encrypt-only-any-app" => Entries(new AclEntry(false, true, Array.Empty<string>(), false)),
            _ => Entries(),
        };

        var (outcome, detail, cli, _) = ReadWith(acl);

        Assert.Equal(CredentialOutcome.NoAnswer, outcome);
        Assert.Contains("would ask", detail);
        Assert.False(cli.Read);
    }

    [Fact]
    public void AnyApplicationEntryMeansTheChildWillNotPrompt()
    {
        Assert.Equal(CredentialOutcome.Found,
            ReadWith(Entries(new AclEntry(true, true, Array.Empty<string>(), false))).Outcome);
    }

    [Fact]
    public void AnyOneQualifyingEntryIsEnough()
    {
        var acl = Entries(new AclEntry(true, false, new[] { "/usr/bin/true" }, false),
            new AclEntry(false, true, Array.Empty<string>(), false), TrustsSecurityEntry);

        Assert.Equal(CredentialOutcome.Found, ReadWith(acl).Outcome);
    }

    [Fact]
    public void ItemAclJudgeAnswersEachStatus()
    {
        Assert.Equal(MacOSKeychain.ItemAccess.Absent, ItemAclJudge.Judge(AclRead.Absent));
        Assert.Equal(MacOSKeychain.ItemAccess.Unknown, ItemAclJudge.Judge(AclRead.Failed));
        Assert.Equal(MacOSKeychain.ItemAccess.PromptFree, ItemAclJudge.Judge(Entries(TrustsSecurityEntry)));
        Assert.Equal(MacOSKeychain.ItemAccess.WouldPrompt, ItemAclJudge.Judge(Entries()));
    }

    [Fact]
    public void AnAccessListThatCouldNotBeReadIsNotReadAndRetriesLater()
    {
        var (outcome, detail, cli, _) = ReadWith(AclRead.Failed);

        Assert.Equal(CredentialOutcome.CannotPrompt, outcome);
        Assert.Contains("access list", detail);
        Assert.False(cli.Read);
    }

    [Fact]
    public void AnItemThatVanishedBetweenTheQueriesIsNotLoggedIn()
    {
        var (outcome, _, cli, _) = ReadWith(AclRead.Absent);

        Assert.Equal(CredentialOutcome.NotLoggedIn, outcome);
        Assert.False(cli.Read);
    }

    [Fact]
    public void WithoutAnItemOrAKeychainNameTheAclIsNotRead()
    {
        // The attributes query says the item is not there: that is the answer.
        var acl = new FakeAcl();
        var gone = new FakeCli(Exit(44, ""));
        Assert.Equal(CredentialOutcome.NotLoggedIn, Reading("svc", gone, "u", acls: acl).Outcome);

        // It answers but names no keychain: nothing is read and nothing is run.
        var unnamed = new FakeCli(Exit(0, "x"), attributes: new SecurityCliResult(true, false, 0, "class: \"genp\"\n"));
        Assert.Equal(CredentialOutcome.CannotPrompt, Reading("svc", unnamed, "u", acls: acl).Outcome);
        Assert.False(unnamed.Read);

        Assert.Equal(CredentialOutcome.CannotPrompt,
            Reading("svc", new FakeCli(Exit(0, "x"), attributes: SecurityCliResult.Hung), "u", acls: acl).Outcome);
        Assert.Equal(CredentialOutcome.Unreadable,
            Reading("svc", new FakeCli(Exit(0, "x"), attributes: SecurityCliResult.NotStarted), "u", acls: acl).Outcome);
        Assert.Empty(acl.Asked);
    }

    private sealed class SlowAcl(Func<AclRead> answer) : IItemAclReader
    {
        public AclRead Read(string keychainPath, string service, string account) => answer();
    }

    [Fact]
    public void ABoundedAclReaderPassesAnswersThroughAndMakesHangsAndFailuresFailed()
    {
        Assert.Equal(AclReadStatus.Read, new BoundedAclReader(new FakeAcl(), TimeSpan.FromSeconds(5)).Read("/k", "s", "a").Status);

        using var release = new ManualResetEventSlim();
        try
        {
            Assert.Equal(AclReadStatus.Failed, new BoundedAclReader(
                new SlowAcl(() => { release.Wait(); return AclRead.Absent; }), TimeSpan.FromMilliseconds(100)).Read("/k", "s", "a").Status);
        }
        finally { release.Set(); }

        Assert.Equal(AclReadStatus.Failed, new BoundedAclReader(
            new SlowAcl(() => throw new InvalidOperationException("boom")), TimeSpan.FromSeconds(5)).Read("/k", "s", "a").Status);
    }

    // The bound on a read is a timeout, so under load the first read can give up
    // before the pool thread it queued has even started the inner read, and a
    // count taken straight after the loop sees 0. The inner read signals when
    // it has started, and the count is taken only after that signal: no sleep,
    // no widened bound. The 30 s wait is a guard against a hang, never what
    // the assertion rests on.
    [Fact]
    public void AtMostOneAclReadIsEverInFlightWhileSecuritydIsWedged()
    {
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var calls = 0;
        var reader = new BoundedAclReader(
            new SlowAcl(() => { Interlocked.Increment(ref calls); started.Set(); release.Wait(); return AclRead.Absent; }),
            TimeSpan.FromMilliseconds(50));
        try
        {
            for (var i = 0; i < 20; i++) Assert.Equal(AclReadStatus.Failed, reader.Read("/k", "s", "a").Status);

            Assert.True(started.Wait(TimeSpan.FromSeconds(30)), "the first read never started");
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
    }

    [Fact]
    public void TheProductionAclReaderIsBoundedAndShort()
    {
        Assert.IsType<BoundedAclReader>(BoundedAclReader.ForThisMachine);
        Assert.True(BoundedAclReader.DefaultTimeout <= MacOSKeychain.Timeout);
    }

    // ---- backoff -------------------------------------------------------------

    [Fact]
    public void TheBackoffScheduleDoublesFromTenSecondsAndCapsAtFiveMinutes()
    {
        Assert.Equal(TimeSpan.Zero, ItemAccessCache.BackoffFor(0));
        var seconds = Enumerable.Range(1, 8).Select(n => (int)ItemAccessCache.BackoffFor(n).TotalSeconds).ToArray();
        Assert.Equal(new[] { 10, 20, 40, 80, 160, 300, 300, 300 }, seconds);
        Assert.Equal(TimeSpan.FromMinutes(5), ItemAccessCache.BackoffFor(1000));
    }

    [Fact]
    public void AHungReadIsNotAttemptedAgainUntilItsBackoffHasPassed()
    {
        var clock = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var cache = new ItemAccessCache();
        var hung = new FakeCli(SecurityCliResult.Hung);
        var asked = () => hung.Calls.Count;

        Assert.Equal(CredentialOutcome.CannotPrompt, Reading("svc", hung, "u", cache, "s", now: () => clock).Outcome);
        var first = asked();

        // Inside the 10 s window: answered quietly, nothing run.
        var early = Reading("svc", hung, "u", cache, "s", now: () => clock.AddSeconds(9));
        Assert.Equal(CredentialOutcome.CannotPrompt, early.Outcome);
        Assert.Contains("shortly", early.Detail);
        Assert.Equal(first, asked());

        // After it: tried again, and the second failure doubles the wait to 20 s.
        Reading("svc", hung, "u", cache, "s", now: () => clock.AddSeconds(10));
        Assert.True(asked() > first);
        var second = asked();
        Reading("svc", hung, "u", cache, "s", now: () => clock.AddSeconds(10 + 19));
        Assert.Equal(second, asked());
        Reading("svc", hung, "u", cache, "s", now: () => clock.AddSeconds(10 + 20));
        Assert.True(asked() > second);
    }

    [Fact]
    public void AGoodReadOrAMovedStampResetsTheBackoff()
    {
        var clock = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var cache = new ItemAccessCache();
        var hung = new FakeCli(SecurityCliResult.Hung);
        Reading("svc", hung, "u", cache, "s", now: () => clock);
        Reading("svc", hung, "u", cache, "s", now: () => clock.AddSeconds(10));   // second failure: 20 s

        // A moved stamp is tried at once.
        var before = hung.Calls.Count;
        Reading("svc", hung, "u", cache, "s2", now: () => clock.AddSeconds(11));
        Assert.True(hung.Calls.Count > before);

        // A good read clears it: the next failure waits 10 s again, not 40.
        var good = new FakeCli(Exit(0, "{}\n"));
        Assert.Equal(CredentialOutcome.Found, Reading("svc", good, "u", cache, "s2", now: () => clock.AddSeconds(31)).Outcome);
        Reading("svc", hung, "u", cache, "s2", now: () => clock.AddSeconds(40));
        var afterFail = hung.Calls.Count;
        Reading("svc", hung, "u", cache, "s2", now: () => clock.AddSeconds(50));
        Assert.True(hung.Calls.Count > afterFail);
    }

    [Fact]
    public void AnAccessListThatCannotBeReadAlsoBacksOff()
    {
        var clock = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var cache = new ItemAccessCache();
        var acl = new FakeAcl(AclRead.Failed);
        var cli = new FakeCli(Exit(0, "x"));

        Reading("svc", cli, "u", cache, "s", acls: acl, now: () => clock);
        Reading("svc", cli, "u", cache, "s", acls: acl, now: () => clock.AddSeconds(5));
        Assert.Single(acl.Asked);
        Reading("svc", cli, "u", cache, "s", acls: acl, now: () => clock.AddSeconds(10));
        Assert.Equal(2, acl.Asked.Count);
    }

    [Fact]
    public void AHangWithNoCacheToHoldBackoffStillRetriesRatherThanLatching()
    {
        var read = MacOSKeychain.ReadGenericPassword("svc", new FakeCli(SecurityCliResult.Hung), "u",
            locks: new FakeLock(), acls: new FakeAcl());
        Assert.Equal(CredentialOutcome.CannotPrompt, read.Outcome);
    }

    [Fact]
    public void TwoItemsSharingAServiceAreJudgedByTheirOwnAccounts()
    {
        var trusting = new AclRead(AclReadStatus.Read, new[] { TrustsSecurityEntry });
        var closed = new AclRead(AclReadStatus.Read, new[] { new AclEntry(true, false, Array.Empty<string>(), false) });
        var acl = new ByAccountAcl(new() { ["me"] = trusting, ["someone-else"] = closed });

        Assert.Equal(CredentialOutcome.Found, Reading("svc", new FakeCli(Exit(0, "{}\n")), "me", acls: acl).Outcome);
        Assert.Equal(CredentialOutcome.NoAnswer, Reading("svc", new FakeCli(Exit(0, "{}\n")), "someone-else", acls: acl).Outcome);
        Assert.Equal(new[] { "me", "someone-else" }, acl.Accounts);
    }

    private sealed class ByAccountAcl(Dictionary<string, AclRead> byAccount) : IItemAclReader
    {
        internal List<string> Accounts { get; } = new();
        public AclRead Read(string keychainPath, string service, string account)
        {
            Accounts.Add(account);
            return byAccount[account];
        }
    }

    // ---- the lock gate ---------------------------------------------------------

    [Theory]
    [InlineData(nameof(KeychainLockState.Locked), "locked")]
    [InlineData(nameof(KeychainLockState.Unknown), "lock state")]
    public void ALockedOrUnreadableKeychainIsNeverProbedOrReadAndRetriesLater(string stateName, string word)
    {
        var locks = new FakeLock(Enum.Parse<KeychainLockState>(stateName));
        var cli = new FakeCli(Exit(0, "{\"a\":1}\n"));
        var acl = new FakeAcl();

        var (outcome, json, detail) = Reading("svc", cli, "u", locks: locks, acls: acl);
        Assert.Empty(acl.Asked);   // the ACL is not read from a locked keychain either

        Assert.Equal(CredentialOutcome.CannotPrompt, outcome);
        Assert.Null(json);
        Assert.Contains(word, detail);
        Assert.False(cli.Read);
        Assert.Equal(new[] { LoginKeychain }, locks.Asked);   // the keychain the attributes query named
    }

    [Fact]
    public void TheLockIsCheckedOnEveryReadEvenWithACachedVerdict()
    {
        var cache = new ItemAccessCache();
        var locks = new FakeLock();
        var cli = new FakeCli(Exit(0, "{\"a\":1}\n"));
        var acl = new FakeAcl();

        Reading("svc", cli, "u", cache, "s", locks, acl);
        Reading("svc", cli, "u", cache, "s", locks, acl);
        Assert.Equal(2, locks.Asked.Count);
        Assert.Single(acl.Asked);
        Assert.Equal(1, cli.Calls.Count(c => c[0] == "find-generic-password" && !c.Contains("-w")));   // path came from the cache

        // The keychain locks between two reads: the second must not run the child.
        var relocked = new FakeLock(KeychainLockState.Locked);
        var again = Reading("svc", cli, "u", cache, "s", relocked, acl);
        Assert.Equal(CredentialOutcome.CannotPrompt, again.Outcome);
        Assert.Equal(2, cli.Calls.Count(c => c.Contains("-w")));
    }

    private sealed class FakeInner(Func<string, KeychainLockState> answer) : IKeychainLockProbe
    {
        public KeychainLockState Check(string keychainPath) => answer(keychainPath);
    }

    [Fact]
    public void ABoundedProbePassesAnswersThroughAndMakesHangsAndFailuresUnknown()
    {
        Assert.Equal(KeychainLockState.Locked,
            new BoundedLockProbe(new FakeInner(_ => KeychainLockState.Locked), TimeSpan.FromSeconds(5)).Check("/k"));

        using var release = new ManualResetEventSlim();
        try
        {
            Assert.Equal(KeychainLockState.Unknown, new BoundedLockProbe(
                new FakeInner(_ => { release.Wait(); return KeychainLockState.Unlocked; }),
                TimeSpan.FromMilliseconds(100)).Check("/k"));
        }
        finally { release.Set(); }

        Assert.Equal(KeychainLockState.Unknown, new BoundedLockProbe(
            new FakeInner(_ => throw new InvalidOperationException("boom")), TimeSpan.FromSeconds(5)).Check("/k"));
    }

    // Same race as the ACL twin above: the bound is a timeout, so under load the
    // twenty checks can all give up before the pool thread they queued has entered
    // the inner probe, and a count taken straight after the loop sees 0 (CI,
    // CB-567). The fake signals when it is entered and the count waits for that.
    [Fact]
    public void AtMostOneProbeIsEverInFlightWhileSecuritydIsWedged()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var calls = 0;
        var inFlight = 0;
        var mostInFlight = 0;
        var probe = new BoundedLockProbe(
            new FakeInner(_ =>
            {
                Interlocked.Increment(ref calls);
                entered.Set();
                var now = Interlocked.Increment(ref inFlight);
                int seen;
                while (now > (seen = Volatile.Read(ref mostInFlight))
                       && Interlocked.CompareExchange(ref mostInFlight, now, seen) != seen) { }
                try { release.Wait(); return KeychainLockState.Unlocked; }
                finally { Interlocked.Decrement(ref inFlight); }
            }),
            TimeSpan.FromMilliseconds(50));
        try
        {
            for (var i = 0; i < 20; i++) Assert.Equal(KeychainLockState.Unknown, probe.Check("/k"));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "the first probe never started");
            Assert.Equal(1, Volatile.Read(ref calls));   // one parked thread, not twenty
        }
        finally { release.Set(); }

        // Once the stuck call has returned, the next check runs afresh. How many
        // fresh calls that takes is timing: on a loaded runner one can outlast the
        // 50 ms bound, answer Unknown and be asked again (CI saw 3 at 16fe62ba8).
        // What must hold is that there was a fresh call and never two at once.
        Assert.Equal(KeychainLockState.Unlocked, WaitForAnswer(probe));
        Assert.True(calls >= 2, $"expected a fresh call after the release, saw {calls}");
        Assert.Equal(1, mostInFlight);
    }

    private static KeychainLockState WaitForAnswer(BoundedLockProbe probe)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        KeychainLockState state;
        do { state = probe.Check("/k"); } while (state == KeychainLockState.Unknown && DateTime.UtcNow < deadline);
        return state;
    }

    [Fact]
    public void TheProductionProbeIsBoundedAndShort()
    {
        Assert.IsType<BoundedLockProbe>(BoundedLockProbe.ForThisMachine);
        Assert.True(BoundedLockProbe.DefaultTimeout <= MacOSKeychain.Timeout);
    }

    // ---- the verdict is asked again only when the stamp moves -----------------

    [Fact]
    public void TheProbeRunsOnceForAStampAndAgainOnlyWhenItMoves()
    {
        var cache = new ItemAccessCache();
        var cli = new FakeCli(Exit(0, "{\"a\":1}\n"));
        var acl = new FakeAcl();

        for (var i = 0; i < 3; i++)
            Assert.Equal(CredentialOutcome.Found, Reading("svc", cli, "u", cache, "stamp-1", acls: acl).Outcome);
        Assert.Single(acl.Asked);
        Assert.Equal(3, cli.Calls.Count(c => c.Contains("-w")));

        Reading("svc", cli, "u", cache, "stamp-2", acls: acl);
        Assert.Equal(2, acl.Asked.Count);
    }

    [Fact]
    public void ARefusalIsRememberedForTheStampAndStaysQuiet()
    {
        var cache = new ItemAccessCache();
        var cli = new FakeCli(Exit(0, "x"));
        var acl = new FakeAcl(Entries());

        for (var i = 0; i < 3; i++)
            Assert.Equal(CredentialOutcome.NoAnswer, Reading("svc", cli, "u", cache, "s", acls: acl).Outcome);

        Assert.Single(acl.Asked);
        Assert.False(cli.Read);
    }

    [Fact]
    public void AnUnsettledAnswerIsNotRemembered()
    {
        var clock = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var cache = new ItemAccessCache();
        var cli = new FakeCli(Exit(0, "x"));
        var acl = new FakeAcl(AclRead.Failed);

        Reading("svc", cli, "u", cache, "s", acls: acl, now: () => clock);
        Reading("svc", cli, "u", cache, "s", acls: acl, now: () => clock.AddMinutes(1));

        Assert.Equal(2, acl.Asked.Count);   // asked again after the backoff, not remembered
    }

    [Fact]
    public void WithNoStampThereIsNothingToKeyTheVerdictOn()
    {
        var cache = new ItemAccessCache();
        var cli = new FakeCli(Exit(0, "{}\n"));
        var acl = new FakeAcl();

        Reading("svc", cli, "u", cache, null, acls: acl);
        Reading("svc", cli, "u", cache, null, acls: acl);

        Assert.Equal(2, acl.Asked.Count);
    }

    [Fact]
    public void TheKeychainIsNamedFromTheAttributesLine()
    {
        Assert.Equal("/Users/x/Library/Keychains/login.keychain-db",
            MacOSKeychain.KeychainFrom("keychain: \"/Users/x/Library/Keychains/login.keychain-db\"\nclass: \"genp\""));
        Assert.Null(MacOSKeychain.KeychainFrom("class: \"genp\""));
    }

    [Fact]
    public void AHungOrUnstartableProbeNeverReachesTheRead()
    {
        var hung = new FakeCli(Exit(0, "x"), SecurityCliResult.Hung);
        Assert.Equal(CredentialOutcome.CannotPrompt, Reading("svc", hung, "u").Outcome);
        Assert.False(hung.Read);

        var missing = new FakeCli(Exit(0, "x"), SecurityCliResult.NotStarted);
        Assert.Equal(CredentialOutcome.Unreadable, Reading("svc", missing, "u").Outcome);
        Assert.False(missing.Read);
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
// Throwaway keychains are made, locked and deleted only where nobody can see a
// dialog: CI's runner, or a developer who sets ORBWEAVER_KEYCHAIN_TESTS=1 knowing
// what it does. A locked keychain in the user's search list is a dialog for any app
// that searches it, so these tests take theirs out of the list before they lock it
// and put the original list back in a finally. Same shape as the CB-246
// OpenArgumentDeliveryTests gate.
public sealed class ScratchKeychainFactAttribute : FactAttribute
{
    public ScratchKeychainFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "the Keychain exists only on macOS";
        else if (Environment.GetEnvironmentVariable("CI") != "true"
                 && BrandEnv.Get(BrandEnv.KeychainTests) != "1")
            Skip = $"makes and locks a throwaway keychain; runs on CI, or set {BrandEnv.Name(BrandEnv.KeychainTests)}=1";
    }
}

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

    private string[]? _originalList;

    private string[] UserSearchList()
    {
        var result = new SecurityCliProcess().Run(new[] { "list-keychains", "-d", "user" }, TimeSpan.FromSeconds(30));
        Assert.True(result is { Started: true, TimedOut: false, ExitCode: 0 });
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Trim('"')).ToArray();
    }

    private void Make()
    {
        Directory.CreateDirectory(_dir);
        _originalList = UserSearchList();
        Assert.True(Security("create-keychain", "-p", "pw", KeychainPath));
        // create-keychain adds the new file to the search list. Take it out again
        // before anything locks it.
        Assert.True(Security(new[] { "list-keychains", "-d", "user", "-s" }.Concat(_originalList).ToArray()));
        Assert.True(Security("unlock-keychain", "-p", "pw", KeychainPath));
    }

    private void Add(string service, string password, params string[] trust) =>
        Assert.True(Security(new[] { "add-generic-password", "-a", Account, "-s", service, "-w", password }
            .Concat(trust).Append(KeychainPath).ToArray()));

    public void Dispose()
    {
        if (_originalList is not null)
        {
            // Restore the exact list the test found, whatever happened in between.
            Security(new[] { "list-keychains", "-d", "user", "-s" }.Concat(_originalList).ToArray());
            Security("delete-keychain", KeychainPath);
            Security(new[] { "list-keychains", "-d", "user", "-s" }.Concat(_originalList).ToArray());
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [ScratchKeychainFact]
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
    [ScratchKeychainFact]
    public void AnItemThatDoesNotTrustSecurityIsNeverReadAndTheProbeIsPromptFree()
    {
        Make();
        Add("svc-ordinary", "{\"a\":1}");
        Add("svc-empty-acl", "{\"b\":2}", "-T", "");
        Add("svc-other-app", "{\"c\":3}", "-T", "/usr/bin/true");

        var ordinary = new InKeychain(KeychainPath);
        var found = MacOSKeychain.ReadGenericPassword("svc-ordinary", ordinary, Account);
        Assert.Equal(CredentialOutcome.Found, found.Outcome);
        Assert.Equal(new[] { "find-generic-password", "find-generic-password" }, ordinary.Verbs);

        foreach (var service in new[] { "svc-empty-acl", "svc-other-app" })
        {
            var cli = new InKeychain(KeychainPath);
            var started = Stopwatch.StartNew();

            var read = MacOSKeychain.ReadGenericPassword(service, cli, Account);

            Assert.Equal(CredentialOutcome.NoAnswer, read.Outcome);
            Assert.Null(read.Json);
            Assert.False(cli.ReadSecret, $"{service}: the -w child must not run");
            Assert.Equal(new[] { "find-generic-password" }, cli.Verbs);   // located, then refused by the ACL gate
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(4), "the probe answers at once, it did not wait on a dialog");
        }
    }

    // The measurement the lock gate rests on, taken where no dialog can be seen: does
    // SecKeychainGetStatus answer a locked and an unlocked keychain correctly with UI
    // disabled, and never with errSecInteractionNotAllowed? Then the same through
    // the production probe. A GetStatus that needed UI would show here as a failure
    // or a hang on a runner with nobody at the screen.
    [ScratchKeychainFact]
    public void GetStatusTellsLockedFromUnlockedWithoutNeedingInteraction()
    {
        Make();
        var production = new MacOSKeychainLock();

        SecKeychainSetUserInteractionAllowed(0);
        try
        {
            var unlocked = RawStatus(KeychainPath);
            Assert.Equal((0, 0), (unlocked.Open, unlocked.Get));
            Assert.Equal(1u, unlocked.Bits & 1u);
            Assert.Equal(KeychainLockState.Unlocked, production.Check(KeychainPath));

            Assert.True(Security("lock-keychain", KeychainPath));

            var locked = RawStatus(KeychainPath);
            Assert.NotEqual(-25308, locked.Open);
            Assert.NotEqual(-25308, locked.Get);
            Assert.Equal((0, 0), (locked.Open, locked.Get));
            Assert.Equal(0u, locked.Bits & 1u);
            Assert.Equal(KeychainLockState.Locked, production.Check(KeychainPath));
            Assert.Equal(KeychainLockState.Locked, BoundedLockProbe.ForThisMachine.Check(KeychainPath));
        }
        finally
        {
            SecKeychainSetUserInteractionAllowed(1);
        }

        // With interaction allowed again, the unlocked case reads the same.
        Assert.True(Security("unlock-keychain", "-p", "pw", KeychainPath));
        var again = RawStatus(KeychainPath);
        Assert.Equal((0, 0), (again.Open, again.Get));
        Assert.Equal(1u, again.Bits & 1u);

        // A path that is not a keychain is Unknown, never a read.
        Assert.Equal(KeychainLockState.Unknown, production.Check(Path.Combine(_dir, "missing", "nope.keychain-db")));
    }

    // The per-item ACL read, measured where no dialog can be seen and with UI turned
    // off first, to show it needs none: an ordinary item trusts /usr/bin/security, an
    // item made with `-T ""` and one with `-T /usr/bin/true` do not, and an unknown
    // item is Absent. Through the raw reader, the bounded production reader and the
    // judge.
    [ScratchKeychainFact]
    public void PerItemAclSaysWhichItemsTrustSecurityWithoutNeedingInteraction()
    {
        Make();
        Add("svc-ordinary", "v1");
        Add("svc-empty-acl", "v2", "-T", "");
        Add("svc-other-app", "v3", "-T", "/usr/bin/true");

        SecKeychainSetUserInteractionAllowed(0);
        try
        {
            var raw = new MacOSKeychainItemAcl();
            var bounded = BoundedAclReader.ForThisMachine;
            foreach (var reader in new IItemAclReader[] { raw, bounded })
            {
                Assert.Equal(MacOSKeychain.ItemAccess.PromptFree,
                    ItemAclJudge.Judge(reader.Read(KeychainPath, "svc-ordinary", Account)));
                Assert.Equal(MacOSKeychain.ItemAccess.WouldPrompt,
                    ItemAclJudge.Judge(reader.Read(KeychainPath, "svc-empty-acl", Account)));
                Assert.Equal(MacOSKeychain.ItemAccess.WouldPrompt,
                    ItemAclJudge.Judge(reader.Read(KeychainPath, "svc-other-app", Account)));
                Assert.Equal(MacOSKeychain.ItemAccess.Absent,
                    ItemAclJudge.Judge(reader.Read(KeychainPath, "svc-nope", Account)));
            }

            Assert.Equal(AclReadStatus.Failed,
                raw.Read(Path.Combine(_dir, "missing", "nope.keychain-db"), "svc-ordinary", Account).Status);
        }
        finally
        {
            SecKeychainSetUserInteractionAllowed(1);
        }
    }

    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte allowed);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainOpen(
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path,
        out IntPtr keychain);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainGetStatus(IntPtr keychain, out uint status);

    [System.Runtime.InteropServices.DllImport(CoreFoundationLib)]
    private static extern void CFRelease(IntPtr reference);

    private static (int Open, int Get, uint Bits) RawStatus(string path)
    {
        var open = SecKeychainOpen(path, out var keychain);
        if (open != 0) return (open, -1, 0);
        try { return (open, SecKeychainGetStatus(keychain, out var bits), bits); }
        finally { CFRelease(keychain); }
    }
}
