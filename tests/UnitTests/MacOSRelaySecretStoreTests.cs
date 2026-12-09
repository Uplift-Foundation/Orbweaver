using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-547: the relay's secrets live in the owner-only file on macOS, and Keychain
// items an earlier build wrote are moved out once — never prompting, bounded by a
// timeout, never regenerating the identity (which would unpair every phone).
public class MacOSRelaySecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb547-relay-" + Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(200);
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class FakeItems : ILegacyKeychainItems
    {
        internal readonly Dictionary<string, byte[]> Items = new();
        internal readonly List<string> Reads = new();
        internal readonly List<string> Deletes = new();
        internal int? ReadStatus;                    // answers with this status instead of the item
        internal bool Hang;                          // never answers
        internal bool Throw;
        internal int DeleteStatus;
        internal Action<string>? OnDelete;
        internal readonly ManualResetEventSlim Release = new(false);

        public (byte[]? Secret, int Status) Read(string service, string account)
        {
            lock (Reads) Reads.Add(account);
            if (Throw) throw new InvalidOperationException("boom");
            if (Hang) Release.Wait();
            if (ReadStatus is { } status) return (null, status);
            return Items.TryGetValue(account, out var v) ? (v, 0) : (null, -25300);
        }

        public int Delete(string service, string account)
        {
            Deletes.Add(account);
            OnDelete?.Invoke(account);
            if (Hang) Release.Wait();
            if (DeleteStatus == 0) Items.Remove(account);
            return DeleteStatus;
        }
    }

    // Writes the references an earlier build wrote: `keychain:<account>` in the
    // file, the bytes held outside it.
    private sealed class LegacyWriter : IRelaySecretStore
    {
        internal readonly Dictionary<string, byte[]> Items = new();
        public string? Protect(string name, byte[] secret) { Items[name] = secret; return "keychain:" + name; }
        public byte[]? Unprotect(string reference) => null;
        public void Forget(string reference) { }
    }

    private string FilePath => Path.Combine(_dir, RelayIdentity.FileName);

    // An identity as the old build left it, and the items it would have in the
    // Keychain, with a token registered.
    private (FakeItems Items, RelayCrypto.KeyPair Identity, RelayCrypto.KeyPair Agreement) LegacyInstall()
    {
        var writer = new LegacyWriter();
        var old = new RelayIdentity(_dir, writer, () => T0);
        var (id, ka) = old.Keys();
        old.SetRegistration("device-1", "token-1");
        var items = new FakeItems();
        foreach (var (name, bytes) in writer.Items) items.Items[name] = bytes;
        return (items, id, ka);
    }

    private static MacOSRelaySecretStore Store(FakeItems items, TimeSpan? timeout = null) => new(items, timeout ?? Quick);

    // ---- the store -------------------------------------------------------------

    [Fact]
    public void NewSecretsAreWrittenAsOwnerOnlyFileReferencesAndNeverToTheKeychain()
    {
        var items = new FakeItems();
        var reference = Store(items).Protect("identity", new byte[] { 1, 2, 3 });

        Assert.Equal("plain:AQID", reference);
        Assert.Empty(items.Reads);
        Assert.Empty(items.Deletes);
    }

    [Fact]
    public void AnItemThatIsStillThereIsReadOnce()
    {
        var items = new FakeItems();
        items.Items["identity"] = new byte[] { 9, 9 };

        Assert.Equal(new byte[] { 9, 9 }, Store(items).Unprotect("keychain:identity"));
        Assert.Equal(new[] { "identity" }, items.Reads);
    }

    [Fact]
    public void OnlyKeychainReferencesAreTheStoresToRead()
    {
        var items = new FakeItems();
        var store = Store(items);

        Assert.Null(store.Unprotect("plain:AQID"));
        Assert.Null(store.Unprotect("dpapi:AQID"));
        Assert.Empty(items.Reads);
    }

    [Fact]
    public void AnItemThatIsGoneIsNotFoundNotRefused()
    {
        var store = Store(new FakeItems());

        Assert.Null(store.Unprotect("keychain:identity"));
        Assert.Null(store.Unprotect("keychain:identity"));   // not latched: a gone item stays gone
    }

    [Theory]
    [InlineData(-25308)]   // errSecInteractionNotAllowed: it would have had to ask
    [InlineData(-25293)]   // errSecAuthFailed
    [InlineData(-3)]
    public void ARefusedReadThrowsAndIsNotRetriedThisLaunch(int status)
    {
        var items = new FakeItems { ReadStatus = status };
        var store = Store(items);

        var first = Assert.Throws<RelaySecretUnavailableException>(() => store.Unprotect("keychain:identity"));
        var second = Assert.Throws<RelaySecretUnavailableException>(() => store.Unprotect("keychain:agreement"));

        Assert.Equal(first.Message, second.Message);
        Assert.Contains("next launch", first.Message);
        Assert.Equal(new[] { "identity" }, items.Reads);   // one attempt, then latched
    }

    [Fact]
    public void AReadThatNeverAnswersTimesOutAsARefusalAndFreesTheCaller()
    {
        var items = new FakeItems { Hang = true };
        try
        {
            var ex = Assert.Throws<RelaySecretUnavailableException>(
                () => Store(items, TimeSpan.FromMilliseconds(100)).Unprotect("keychain:identity"));

            Assert.Contains("did not answer in time", ex.Message);
        }
        finally { items.Release.Set(); }
    }

    [Fact]
    public void AReadThatThrowsIsARefusalToo()
    {
        var items = new FakeItems { Throw = true };

        var ex = Assert.Throws<RelaySecretUnavailableException>(() => Store(items).Unprotect("keychain:identity"));

        Assert.Contains("did not answer in time", ex.Message);   // no answer is an answer of no
    }

    [Fact]
    public void ForgettingDeletesOnlyKeychainItems()
    {
        var items = new FakeItems();
        items.Items["identity"] = new byte[] { 1 };
        var store = Store(items);

        store.Forget("plain:AQID");
        Assert.Empty(items.Deletes);
        store.Forget("keychain:identity");
        Assert.Equal(new[] { "identity" }, items.Deletes);
    }

    [Fact]
    public void AFailedOrHungDeleteIsBestEffort()
    {
        var failing = new FakeItems { DeleteStatus = -25308 };
        Store(failing).Forget("keychain:identity");
        Assert.Equal(new[] { "identity" }, failing.Deletes);

        var hung = new FakeItems { Hang = true };
        try { Store(hung, TimeSpan.FromMilliseconds(100)).Forget("keychain:identity"); }
        finally { hung.Release.Set(); }
        Assert.Equal(new[] { "identity" }, hung.Deletes);
    }

    [Fact]
    public void NothingIsDeletedAfterTheKeychainRefusedThisLaunch()
    {
        var items = new FakeItems { ReadStatus = -25308 };
        var store = Store(items);
        Assert.Throws<RelaySecretUnavailableException>(() => store.Unprotect("keychain:identity"));

        store.Forget("keychain:identity");

        Assert.Empty(items.Deletes);
    }

    [Fact]
    public void StatusesHaveWords()
    {
        Assert.Equal("ok", MacOSRelaySecretStore.Describe(0));
        Assert.Equal("not found", MacOSRelaySecretStore.Describe(-25300));
        Assert.Equal("not macOS", MacOSRelaySecretStore.Describe(-1));
        Assert.Equal("the Keychain API is unavailable", MacOSRelaySecretStore.Describe(-2));
        Assert.Equal("the item is not data", MacOSRelaySecretStore.Describe(-3));
        Assert.Contains("ask the user", MacOSRelaySecretStore.Describe(-25308));
        Assert.Equal("OSStatus 7", MacOSRelaySecretStore.Describe(7));
    }

    [Fact]
    public void ThisPlatformsStoreOnMacIsTheFileOne()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.IsType<MacOSRelaySecretStore>(RelaySecrets.ForThisPlatform());
    }

    // ---- the migration, through RelayIdentity ----------------------------------

    [Fact]
    public void OldKeychainSecretsMoveIntoTheFileAndOnlyThenAreDeleted()
    {
        var (items, id, ka) = LegacyInstall();
        var fileHeldSecretsWhenDeleted = new List<bool>();
        items.OnDelete = _ => fileHeldSecretsWhenDeleted.Add(
            !File.ReadAllText(FilePath).Contains("keychain:", StringComparison.Ordinal));

        var keys = new RelayIdentity(_dir, Store(items), () => T0).Keys();

        Assert.Equal(id.Private, keys.Identity.Private);
        Assert.Equal(ka.Private, keys.Agreement.Private);
        var json = JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement;
        Assert.StartsWith("plain:", json.GetProperty("id_priv").GetString());
        Assert.StartsWith("plain:", json.GetProperty("ka_priv").GetString());
        Assert.StartsWith("plain:", json.GetProperty("token").GetString());
        Assert.Equal(new[] { "identity", "agreement", "token" }, items.Deletes);
        Assert.All(fileHeldSecretsWhenDeleted, held => Assert.True(held));
        Assert.Empty(items.Items);

        // And the next launch needs no Keychain at all.
        var after = new FakeItems();
        var reopened = new RelayIdentity(_dir, Store(after), () => T0);
        Assert.Equal(id.Private, reopened.Keys().Identity.Private);
        Assert.Equal("token-1", reopened.Token);
        Assert.Empty(after.Reads);
    }

    [Fact]
    public void ARefusedMigrationKeepsTheReferencesNeverRegeneratesAndTriesAgainNextLaunch()
    {
        var (items, id, _) = LegacyInstall();
        var before = File.ReadAllText(FilePath);
        items.ReadStatus = -25308;
        var identity = new RelayIdentity(_dir, Store(items), () => T0);

        Assert.Throws<RelaySecretUnavailableException>(() => identity.Keys());
        Assert.Throws<RelaySecretUnavailableException>(() => identity.Keys());   // the retry inside one launch

        Assert.Equal(before, File.ReadAllText(FilePath));      // not rewritten, not regenerated
        Assert.Empty(items.Deletes);
        Assert.Single(items.Reads);                            // asked once, not on every call

        // Next launch, the Keychain answers: the move happens then.
        items.ReadStatus = null;
        Assert.Equal(id.Private, new RelayIdentity(_dir, Store(items), () => T0).Keys().Identity.Private);
        Assert.Equal(3, items.Deletes.Count);
    }

    [Fact]
    public void AHungKeychainDoesNotRegenerateTheIdentityEither()
    {
        var (items, _, _) = LegacyInstall();
        var before = File.ReadAllText(FilePath);
        items.Hang = true;
        try
        {
            var identity = new RelayIdentity(_dir, Store(items, TimeSpan.FromMilliseconds(100)), () => T0);

            Assert.Throws<RelaySecretUnavailableException>(() => identity.Keys());
            Assert.Equal(before, File.ReadAllText(FilePath));
        }
        finally { items.Release.Set(); }
    }

    [Fact]
    public void AnItemThatIsGoneIsTheExistingMissingKeyCase()
    {
        var (items, id, _) = LegacyInstall();
        items.Items.Clear();

        var keys = new RelayIdentity(_dir, Store(items), () => T0).Keys();

        Assert.NotEqual(id.Private, keys.Identity.Private);   // replaced, as before: a missing key may be
    }

    [Fact]
    public void WithNoTokenOnlyTheKeysMove()
    {
        var writer = new LegacyWriter();
        new RelayIdentity(_dir, writer, () => T0).Keys();
        var items = new FakeItems();
        foreach (var (name, bytes) in writer.Items) items.Items[name] = bytes;

        new RelayIdentity(_dir, Store(items), () => T0).Keys();

        Assert.Equal(new[] { "identity", "agreement" }, items.Deletes);
    }

    [UnixModeFact]
    public void IfTheFileCannotBeRewrittenNothingIsDeleted()
    {
        var (items, id, _) = LegacyInstall();
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var keys = new RelayIdentity(_dir, Store(items), () => T0).Keys();

            Assert.Equal(id.Private, keys.Identity.Private);   // still works this launch
            Assert.Empty(items.Deletes);                       // the items are the only copy
            Assert.Contains("keychain:", File.ReadAllText(FilePath));
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
