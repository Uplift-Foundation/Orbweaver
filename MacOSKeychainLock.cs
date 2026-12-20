using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Orbweaver
{
    // The lock state of one keychain file (CB-547), through SecKeychainOpen and
    // SecKeychainGetStatus: no item, no access list, no secret. Excluded from
    // coverage for the same reason the rest of the native Keychain code was: the
    // decisions around it are in MacOSKeychain and BoundedLockProbe, tested against a
    // fake IKeychainLockProbe.
    //
    // **Status: NOT YET MEASURED.** The claim this class rests on is that
    // GetStatus answers from securityd's keychain state without needing UI, with the
    // unlocked bit set for an unlocked keychain and clear for a locked one, never
    // errSecInteractionNotAllowed. It has to be shown with
    // SecKeychainSetUserInteractionAllowed(false) in a harness before this is used;
    // see the PR. Any non-success answer is Unknown, which the caller treats as
    // "do not read".
    [ExcludeFromCodeCoverage]
    internal sealed class MacOSKeychainLock : IKeychainLockProbe
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        // SecKeychainStatus bits, from SecKeychain.h.
        private const uint UnlockStateStatus = 1;

        [DllImport(Security)] private static extern int SecKeychainOpen(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr keychain);
        [DllImport(Security)] private static extern int SecKeychainGetStatus(IntPtr keychain, out uint status);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr reference);

        public KeychainLockState Check(string keychainPath)
        {
            if (!OperatingSystem.IsMacOS()) return KeychainLockState.Unknown;

            var keychain = IntPtr.Zero;
            try
            {
                if (SecKeychainOpen(keychainPath, out keychain) != 0 || keychain == IntPtr.Zero)
                    return KeychainLockState.Unknown;
                if (SecKeychainGetStatus(keychain, out var status) != 0)
                    return KeychainLockState.Unknown;
                return (status & UnlockStateStatus) != 0 ? KeychainLockState.Unlocked : KeychainLockState.Locked;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return KeychainLockState.Unknown;
            }
            finally
            {
                if (keychain != IntPtr.Zero) CFRelease(keychain);
            }
        }
    }
}
