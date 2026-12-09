using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Orbweaver
{
    // Where the phone relay's secrets live at rest (CB-314): the identity and
    // agreement private keys and the relay token. The spec says macOS Keychain
    // and Windows DPAPI, and those are two different shapes — the Keychain
    // holds the secret itself and the file only names it, while DPAPI hands
    // back a wrapped blob the file has to keep. So a store turns a secret into
    // a *reference* that goes in relay-identity.json, and back again:
    //
    //   keychain:<account>   the bytes are in the login Keychain (legacy: an
    //                        earlier build wrote these, and macOS now only reads
    //                        them once to move them into the file — CB-547)
    //   dpapi:<base64>       the bytes are in the file, wrapped to this user
    //   plain:<base64>       the bytes are in the file, owner-only, unwrapped
    //
    // The prefix is what makes a file self-describing: it is read back by the
    // method that wrote it whichever platform store is current, so a Keychain
    // write that failed once and fell back to plain still loads after the
    // Keychain starts working again.
    // The store holds the secret but would not hand it over — a Keychain
    // item whose access list names a different code identity (an ad-hoc or
    // unsigned build), a denied or impossible prompt. Distinct from "not
    // found" on purpose: a missing key may be replaced, a refused one must not
    // be, or one unsigned dev run would wipe the signed app's pairings.
    internal sealed class RelaySecretUnavailableException(string message) : Exception(message);

    internal interface IRelaySecretStore
    {
        // A reference to store, or null if this store could not keep it.
        string? Protect(string name, byte[] secret);

        // The bytes back, or null if the secret is not there (or not this
        // store's). Throws RelaySecretUnavailableException if it is there and
        // was refused.
        byte[]? Unprotect(string reference);

        // Forgets a reference. Best effort.
        void Forget(string reference);
    }

    internal static class RelaySecrets
    {
        internal const string KeychainPrefix = "keychain:";
        internal const string DpapiPrefix = "dpapi:";
        internal const string PlainPrefix = "plain:";

        // The store this machine should use: DPAPI on Windows, the owner-only
        // file on macOS (reading old Keychain items once to move them out), and
        // the plain file anywhere else (nothing ships elsewhere,
        // but `dotnet test` on Linux should not throw).
        [ExcludeFromCodeCoverage] // one arm per OS; each test run sees one
        internal static IRelaySecretStore ForThisPlatform() =>
            OperatingSystem.IsWindows() ? new DpapiSecretStore()
            : OperatingSystem.IsMacOS() ? new MacOSRelaySecretStore(new MacOSKeychainItems(), MacOSRelaySecretStore.DefaultTimeout)
            : PlainSecretStore.Instance;
    }

    // Unwrapped bytes in the file. The degraded path, named as such wherever
    // it is chosen — RelayIdentity logs every secret that lands here. Owner-
    // only file permissions are the only protection, which is what
    // peer-identity.json has today.
    internal sealed class PlainSecretStore : IRelaySecretStore
    {
        internal static readonly PlainSecretStore Instance = new();

        public string? Protect(string name, byte[] secret) => RelaySecrets.PlainPrefix + Convert.ToBase64String(secret);

        public byte[]? Unprotect(string reference)
        {
            if (!reference.StartsWith(RelaySecrets.PlainPrefix, StringComparison.Ordinal)) return null;
            try { return Convert.FromBase64String(reference[RelaySecrets.PlainPrefix.Length..]); }
            catch (FormatException) { return null; }
        }

        public void Forget(string reference) { }
    }

    // DPAPI, CurrentUser scope: only this Windows account on this machine can
    // unwrap. The entropy is fixed per purpose so another program running as
    // the same user cannot unwrap the blob by passing it to DPAPI without
    // knowing what it is for — a small bar, but free.
    [ExcludeFromCodeCoverage] // Windows-only; RelaySecretStoreWindowsTests runs it on the Windows leg
    [SupportedOSPlatform("windows")]
    internal sealed class DpapiSecretStore : IRelaySecretStore
    {
        private static readonly byte[] Entropy = "orbweaver-relay-secret-v1"u8.ToArray();

        public string? Protect(string name, byte[] secret)
        {
            try { return RelaySecrets.DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(secret, Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
        }

        public byte[]? Unprotect(string reference)
        {
            if (!reference.StartsWith(RelaySecrets.DpapiPrefix, StringComparison.Ordinal)) return null;
            try { return ProtectedData.Unprotect(Convert.FromBase64String(reference[RelaySecrets.DpapiPrefix.Length..]), Entropy, DataProtectionScope.CurrentUser); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
        }

        public void Forget(string reference) { }
    }

    // macOS (CB-547): the secrets live in relay-identity.json, owner-only (0600
    // from the first byte, OwnerOnlyFile), the same bar peer-identity.json's
    // private key already meets. New secrets are written as plain: references. The
    // Keychain is left to the one-time move of items an earlier build wrote
    // there: a `keychain:` reference in the file is read back once, without ever
    // prompting and within a timeout, and RelayIdentity then rewrites it as plain:
    // and deletes the item.
    //
    // **The protection drops from a Keychain access list to file mode 0600, and
    // that is accepted here.** The Keychain's gain was keeping the secrets from
    // *other processes running as the same user*. This app's own settings, peer
    // identity key and OAuth cache already sit under that same bar, and the item's
    // access list only held while the build's code identity stayed stable: every
    // unsigned or re-signed install lost it, and the failure mode was a dialog on a
    // menu-bar app with nowhere to show one, or a call that never returned (CB-547).
    // A relay secret that cannot be read is worse than one a same-user process
    // could read, because it takes every pairing with it.
    //
    // **A refused or timed-out migration read never regenerates anything.** The
    // reference stays, the failure is logged once per launch, and the next launch
    // tries again. It surfaces as RelaySecretUnavailableException, which RelayIdentity
    // already treats as "there but refused": keys and pairings are left untouched.
    internal sealed class MacOSRelaySecretStore : IRelaySecretStore
    {
        internal static readonly string Service = Brand.MacBundleId + ".relay";

        // A read that passes kSecUseAuthenticationUIFail answers at once, so
        // this only ever fires for a securityd that has stopped answering.
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        private readonly ILegacyKeychainItems _items;
        private readonly TimeSpan _timeout;
        private readonly object _gate = new();
        private string? _refusal;

        internal MacOSRelaySecretStore(ILegacyKeychainItems items, TimeSpan timeout)
        {
            _items = items;
            _timeout = timeout;
        }

        public string? Protect(string name, byte[] secret) => PlainSecretStore.Instance.Protect(name, secret);

        public byte[]? Unprotect(string reference)
        {
            if (!reference.StartsWith(RelaySecrets.KeychainPrefix, StringComparison.Ordinal)) return null;
            lock (_gate)
            {
                // Already refused this launch: say the same thing without asking
                // again or logging again.
                if (_refusal is not null) throw new RelaySecretUnavailableException(_refusal);

                var account = reference[RelaySecrets.KeychainPrefix.Length..];
                var outcome = Bounded(() => _items.Read(Service, account));
                if (outcome is { Secret: { } secret }) return secret;

                var why = outcome is null ? "the Keychain did not answer in time" : Describe(outcome.Value.Status);
                // Gone is gone (-25300): a missing key may be replaced.
                if (outcome is { Status: StatusItemNotFound })
                {
                    MirrorLog.Say("relay-keychain", $"old Keychain item {account} is gone");
                    return null;
                }

                _refusal = $"the old Keychain item for the relay keys could not be read without asking ({why}); keeping the reference and trying again next launch";
                MirrorLog.Say("relay-keychain", _refusal);
                throw new RelaySecretUnavailableException(_refusal);
            }
        }

        public void Forget(string reference)
        {
            if (!reference.StartsWith(RelaySecrets.KeychainPrefix, StringComparison.Ordinal)) return;
            lock (_gate)
            {
                // Best effort, and not worth another wait if the Keychain
                // already failed to answer once this launch.
                if (_refusal is not null) return;
                var status = Bounded(() => (Secret: (byte[]?)null, Status: _items.Delete(Service, reference[RelaySecrets.KeychainPrefix.Length..])));
                if (status is not { Status: 0 })
                    MirrorLog.Say("relay-keychain", $"could not delete the old Keychain item: {(status is null ? "no answer in time" : Describe(status.Value.Status))}");
            }
        }

        internal const int StatusItemNotFound = -25300;

        // The work on a pool thread under the timeout. Null when it did not
        // finish or threw; the abandoned thread is the cost of a hung call, one pool
        // thread, and it is written down here rather than claimed away.
        private (byte[]? Secret, int Status)? Bounded(Func<(byte[]? Secret, int Status)> work)
        {
            var task = Task.Run(work);
            try { return task.Wait(_timeout) ? task.Result : null; }
            catch (AggregateException) { return null; }
        }

        internal static string Describe(int status) => status switch
        {
            0 => "ok",
            StatusItemNotFound => "not found",
            -1 => "not macOS",
            -2 => "the Keychain API is unavailable",
            -3 => "the item is not data",
            -25308 => "the Keychain would have to ask the user",
            _ => $"OSStatus {status}",
        };
    }
}
