using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Orbweaver
{
    // The phone relay's old Keychain items (CB-314), kept only to move them out
    // (CB-547). The relay's private keys and token now live in the owner-only
    // relay-identity.json, like peer-identity.json's key; nothing here writes an
    // item any more. What is left is the one-time migration's two calls: read an
    // item back, and delete it once the file holds the secret.
    //
    // **Both calls pass kSecUseAuthenticationUIFail**, so if the item's access list
    // does not name this build (an upgrade changes the code identity, CLAUDE.md) the
    // call returns errSecInteractionNotAllowed at once instead of putting a dialog
    // on a menu-bar app with nowhere to answer it. That is the documented meaning of
    // the flag and CB-526 already relied on it for the Claude credential read; it was
    // not separately measured against these items. The caller also bounds the read
    // with a timeout on a pool thread (RelayKeychainMigration), because a hung
    // securityd is the failure that motivated CB-547 and no flag guards against it.
    //
    // Items are keyed by (service, account): the service is fixed per brand, the
    // account names the secret ("identity", "agreement", "token").
    //
    // Same mechanics as before: DllImport against the framework's absolute path,
    // CoreFoundation objects released by hand, the class excluded from coverage
    // because a CI runner has no login Keychain. The decisions around it are in
    // RelayKeychainMigration and covered against a fake of ILegacyKeychainItems.
    // The two calls the migration makes, as a seam: the real items are in a
    // login Keychain a runner does not have.
    internal interface ILegacyKeychainItems
    {
        // The stored bytes, or null with the OSStatus that explains why. Never prompts.
        (byte[]? Secret, int Status) Read(string service, string account);

        // Removes one item. Not-found counts as done (0).
        int Delete(string service, string account);
    }

    [ExcludeFromCodeCoverage]
    internal sealed class MacOSKeychainItems : ILegacyKeychainItems
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private const int ErrSecSuccess = 0;
        private const int ErrSecItemNotFound = -25300;
        private const uint KCFStringEncodingUtf8 = 0x08000100;

        [DllImport(Security)] private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
        [DllImport(Security)] private static extern int SecItemDelete(IntPtr query);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, long count, IntPtr keyCallBacks, IntPtr valueCallBacks);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CoreFoundation)] private static extern long CFDataGetLength(IntPtr data);
        [DllImport(CoreFoundation)] private static extern long CFGetTypeID(IntPtr reference);
        [DllImport(CoreFoundation)] private static extern long CFDataGetTypeID();
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr reference);

        private static IntPtr Constant(string library, string symbol) =>
            Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(library), symbol));

        private static IntPtr Address(string library, string symbol) =>
            NativeLibrary.GetExport(NativeLibrary.Load(library), symbol);

        // The stored bytes, or null with the OSStatus that explains why.
        public (byte[]? Secret, int Status) Read(string service, string account)
        {
            if (!OperatingSystem.IsMacOS()) return (null, -1);
            var refs = new List<IntPtr>();
            var result = IntPtr.Zero;
            try
            {
                var svc = Track(refs, CFStringCreateWithCString(IntPtr.Zero, service, KCFStringEncodingUtf8));
                var acct = Track(refs, CFStringCreateWithCString(IntPtr.Zero, account, KCFStringEncodingUtf8));
                var query = Track(refs, Dictionary(
                    (Constant(Security, "kSecClass"), Constant(Security, "kSecClassGenericPassword")),
                    (Constant(Security, "kSecAttrService"), svc),
                    (Constant(Security, "kSecAttrAccount"), acct),
                    (Constant(Security, "kSecMatchLimit"), Constant(Security, "kSecMatchLimitOne")),
                    (Constant(Security, "kSecReturnData"), Constant(CoreFoundation, "kCFBooleanTrue")),
                    (Constant(Security, "kSecUseAuthenticationUI"), Constant(Security, "kSecUseAuthenticationUIFail"))));
                var status = SecItemCopyMatching(query, out result);
                if (status != ErrSecSuccess) return (null, status);
                if (result == IntPtr.Zero || CFGetTypeID(result) != CFDataGetTypeID()) return (null, -3);

                var length = CFDataGetLength(result);
                var buffer = new byte[length];
                if (length > 0) Marshal.Copy(CFDataGetBytePtr(result), buffer, 0, (int)length);
                return (buffer, ErrSecSuccess);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return (null, -2);
            }
            finally
            {
                if (result != IntPtr.Zero) CFRelease(result);
                foreach (var r in refs) if (r != IntPtr.Zero) CFRelease(r);
            }
        }

        // Removes one item. Not-found counts as done.
        public int Delete(string service, string account)
        {
            if (!OperatingSystem.IsMacOS()) return -1;
            var refs = new List<IntPtr>();
            try
            {
                var svc = Track(refs, CFStringCreateWithCString(IntPtr.Zero, service, KCFStringEncodingUtf8));
                var acct = Track(refs, CFStringCreateWithCString(IntPtr.Zero, account, KCFStringEncodingUtf8));
                var query = Track(refs, Dictionary(
                    (Constant(Security, "kSecClass"), Constant(Security, "kSecClassGenericPassword")),
                    (Constant(Security, "kSecAttrService"), svc),
                    (Constant(Security, "kSecAttrAccount"), acct),
                    (Constant(Security, "kSecUseAuthenticationUI"), Constant(Security, "kSecUseAuthenticationUIFail"))));
                var status = SecItemDelete(query);
                return status == ErrSecItemNotFound ? ErrSecSuccess : status;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return -2;
            }
            finally
            {
                foreach (var r in refs) if (r != IntPtr.Zero) CFRelease(r);
            }
        }

        private static IntPtr Track(List<IntPtr> refs, IntPtr reference)
        {
            if (reference == IntPtr.Zero) throw new DllNotFoundException("CoreFoundation returned null");
            refs.Add(reference);
            return reference;
        }

        private static IntPtr Dictionary(params (IntPtr Key, IntPtr Value)[] pairs) =>
            CFDictionaryCreate(IntPtr.Zero,
                pairs.Select(p => p.Key).ToArray(), pairs.Select(p => p.Value).ToArray(), pairs.Length,
                Address(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
                Address(CoreFoundation, "kCFTypeDictionaryValueCallBacks"));
    }
}
