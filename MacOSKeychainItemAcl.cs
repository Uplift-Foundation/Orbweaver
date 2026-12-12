using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Orbweaver
{
    // One generic-password item's access list (CB-547), read in-process through the
    // legacy file-keychain API: find the item *without its data* (NULL password
    // buffers, so nothing is decrypted), SecKeychainItemCopyAccess, then each ACL
    // entry's authorizations, trusted applications and prompt selector. It reads no
    // secret and asks securityd for no decryption. The decision over what it returns
    // is ItemAclJudge, covered against fakes; this class only translates.
    //
    // **Not a Keychain data read, but an in-process Keychain call, so the PR's earlier
    // "no in-process call on this path" no longer holds.** The reasons it is
    // acceptable: it cannot prompt on an unlocked keychain (the lock gate runs first),
    // and the caller bounds it (BoundedAclReader: three seconds, at most one in
    // flight, Failed on a hang or throw), so a wedged securityd costs one parked
    // thread and an Unknown answer, never the app.
    //
    // **Measured only on CI's macOS runner**, where no dialog could be seen: see
    // MacOSKeychainRealToolTests. Excluded from coverage like the other native calls.
    [ExcludeFromCodeCoverage]
    internal sealed class MacOSKeychainItemAcl : IItemAclReader
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private const int ErrSecItemNotFound = -25300;
        private const uint KCFStringEncodingUtf8 = 0x08000100;

        // SecKeychainPromptSelector: kSecKeychainPromptRequirePassphase.
        private const uint PromptRequirePassphrase = 1;

        // kSecACLAuthorizationDecrypt and kSecACLAuthorizationAny, as the framework
        // spells them.
        private const string AuthorizationDecrypt = "ACLAuthorizationDecrypt";
        private const string AuthorizationAny = "ACLAuthorizationAny";

        [DllImport(Security)] private static extern int SecKeychainOpen(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr keychain);
        [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(
            IntPtr keychainOrArray, uint serviceLength, byte[] service, uint accountLength, byte[] account,
            IntPtr passwordLength, IntPtr passwordData, out IntPtr item);
        [DllImport(Security)] private static extern int SecKeychainItemCopyAccess(IntPtr item, out IntPtr access);
        [DllImport(Security)] private static extern int SecAccessCopyACLList(IntPtr access, out IntPtr aclList);
        [DllImport(Security)] private static extern IntPtr SecACLCopyAuthorizations(IntPtr acl);
        [DllImport(Security)] private static extern int SecACLCopyContents(
            IntPtr acl, out IntPtr applications, out IntPtr description, out uint promptSelector);
        [DllImport(Security)] private static extern int SecTrustedApplicationCopyData(IntPtr application, out IntPtr data);

        [DllImport(CoreFoundation)] private static extern long CFArrayGetCount(IntPtr array);
        [DllImport(CoreFoundation)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, long index);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CoreFoundation)] private static extern long CFDataGetLength(IntPtr data);
        [DllImport(CoreFoundation)] private static extern bool CFStringGetCString(
            IntPtr text, byte[] buffer, long size, uint encoding);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr reference);

        public AclRead Read(string keychainPath, string service, string account)
        {
            if (!OperatingSystem.IsMacOS()) return AclRead.Failed;

            // SecKeychainOpen hands back a reference for a path that does not exist,
            // and the find then reports the item as not found (measured on CI), which
            // would read as a clean Absent. A keychain file that is not there is a
            // read that could not be done, not an item that is not there.
            if (!File.Exists(keychainPath)) return AclRead.Failed;

            IntPtr keychain = IntPtr.Zero, item = IntPtr.Zero, access = IntPtr.Zero, acls = IntPtr.Zero;
            try
            {
                if (SecKeychainOpen(keychainPath, out keychain) != 0 || keychain == IntPtr.Zero) return AclRead.Failed;

                var svc = Encoding.UTF8.GetBytes(service);
                var acct = Encoding.UTF8.GetBytes(account);
                var found = SecKeychainFindGenericPassword(keychain, (uint)svc.Length, svc, (uint)acct.Length, acct,
                    IntPtr.Zero, IntPtr.Zero, out item);
                if (found == ErrSecItemNotFound) return AclRead.Absent;
                if (found != 0 || item == IntPtr.Zero) return AclRead.Failed;

                if (SecKeychainItemCopyAccess(item, out access) != 0 || access == IntPtr.Zero) return AclRead.Failed;
                if (SecAccessCopyACLList(access, out acls) != 0 || acls == IntPtr.Zero) return AclRead.Failed;

                var entries = new List<AclEntry>();
                for (long i = 0, n = CFArrayGetCount(acls); i < n; i++)
                {
                    if (Entry(CFArrayGetValueAtIndex(acls, i)) is not { } entry) return AclRead.Failed;
                    entries.Add(entry);
                }

                return new AclRead(AclReadStatus.Read, entries);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return AclRead.Failed;
            }
            finally
            {
                if (acls != IntPtr.Zero) CFRelease(acls);
                if (access != IntPtr.Zero) CFRelease(access);
                if (item != IntPtr.Zero) CFRelease(item);
                if (keychain != IntPtr.Zero) CFRelease(keychain);
            }
        }

        private static AclEntry? Entry(IntPtr acl)
        {
            var authorizations = SecACLCopyAuthorizations(acl);
            if (authorizations == IntPtr.Zero) return null;

            IntPtr applications = IntPtr.Zero, description = IntPtr.Zero;
            try
            {
                var decrypt = false;
                for (long i = 0, n = CFArrayGetCount(authorizations); i < n; i++)
                {
                    var name = Text(CFArrayGetValueAtIndex(authorizations, i));
                    if (name is AuthorizationDecrypt or AuthorizationAny) decrypt = true;
                }

                if (SecACLCopyContents(acl, out applications, out description, out var selector) != 0) return null;

                var paths = new List<string>();
                if (applications != IntPtr.Zero)
                {
                    for (long i = 0, n = CFArrayGetCount(applications); i < n; i++)
                    {
                        if (SecTrustedApplicationCopyData(CFArrayGetValueAtIndex(applications, i), out var data) != 0
                            || data == IntPtr.Zero)
                            continue;
                        try { paths.Add(PathFrom(data)); }
                        finally { CFRelease(data); }
                    }
                }

                // A NULL application list means any caller may use the entry.
                return new AclEntry(decrypt, applications == IntPtr.Zero, paths,
                    (selector & PromptRequirePassphrase) != 0);
            }
            finally
            {
                if (applications != IntPtr.Zero) CFRelease(applications);
                if (description != IntPtr.Zero) CFRelease(description);
                CFRelease(authorizations);
            }
        }

        // The trusted application's data is its path, NUL terminated.
        private static string PathFrom(IntPtr data)
        {
            var length = (int)CFDataGetLength(data);
            var bytes = new byte[length];
            if (length > 0) Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, length);
            var end = Array.IndexOf(bytes, (byte)0);
            return Encoding.UTF8.GetString(bytes, 0, end < 0 ? length : end);
        }

        private static string? Text(IntPtr cfString)
        {
            if (cfString == IntPtr.Zero) return null;
            var buffer = new byte[256];
            return CFStringGetCString(cfString, buffer, buffer.Length, KCFStringEncodingUtf8)
                ? Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0))
                : null;
        }
    }
}
