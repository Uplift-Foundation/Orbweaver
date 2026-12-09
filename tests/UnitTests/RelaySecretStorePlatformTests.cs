using Xunit;

namespace Orbweaver.Tests;

// CB-314: the real DPAPI store, on the one platform it exists for. The class is
// [ExcludeFromCodeCoverage] because a coverage run sees only one OS; this is
// what actually runs it.
//
// DPAPI runs on every Windows run (CI's windows leg included): CurrentUser
// DPAPI needs no setup and leaves nothing behind.
//
// macOS no longer has a Keychain store of its own (CB-547): MacOSRelaySecretStoreTests
// covers the file store and the one-time move of old items.
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "DPAPI exists only on Windows";
    }
}

public class RelaySecretStorePlatformTests
{
    [WindowsOnlyFact]
    public void Dpapi_round_trips_and_refuses_tampering()
    {
        if (!OperatingSystem.IsWindows()) return;   // for the analyzer; the attribute already skips
        var store = new DpapiSecretStore();
        var secret = RelayCrypto.GenerateKeyPair().Private;
        var reference = store.Protect("identity", secret)!;
        Assert.StartsWith(RelaySecrets.DpapiPrefix, reference);
        Assert.DoesNotContain(Convert.ToBase64String(secret), reference);
        Assert.Equal(secret, store.Unprotect(reference));

        var blob = Convert.FromBase64String(reference[RelaySecrets.DpapiPrefix.Length..]);
        blob[^1] ^= 1;
        Assert.Null(store.Unprotect(RelaySecrets.DpapiPrefix + Convert.ToBase64String(blob)));
        Assert.Null(store.Unprotect(RelaySecrets.DpapiPrefix + "***"));
        Assert.Null(store.Unprotect("keychain:identity"));
        store.Forget(reference);
    }

    [Fact]
    public void This_platform_gets_its_own_store()
    {
        var store = RelaySecrets.ForThisPlatform();
        if (OperatingSystem.IsWindows()) Assert.IsType<DpapiSecretStore>(store);
        else if (OperatingSystem.IsMacOS()) Assert.IsType<MacOSRelaySecretStore>(store);
        else Assert.Same(PlainSecretStore.Instance, store);
    }
}
