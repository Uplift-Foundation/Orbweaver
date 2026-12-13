using System.Diagnostics;
using System.Reflection;
using Xunit.Sdk;

// Compiled into every suite that links this file, so linking it is what turns
// the guard on.
[assembly: Orbweaver.TestSupport.NoTemporaryKeychains]

namespace Orbweaver.TestSupport;

// CB-559: fails a test run that creates a temporary keychain on macOS.
//
// On macOS, CertificateRequest.CreateSelfSigned, X509CertificateLoader
// .LoadPkcs12 and X509Certificate2.CopyWithPrivateKey each create a
// `<guid>.keychain` in the per-user temp directory and ask securityd to manage
// it, and so does an SslStream authenticating with a key-bearing certificate.
// A few hundred of them in one `tools/coverage.sh` run crashed securityd five
// times on 13 Dec 2026; every restart locked the login keychain, which meant
// endless "wants to use the login keychain" prompts and iMessage signed out.
// Nothing about that is visible in a test result, so nothing stopped the next
// test from adding one. This does.
//
// Applied to the whole assembly ([assembly: NoTemporaryKeychains]), it looks at
// the temp directory after every test and fails the test during which a
// keychain file appeared, naming the file. Files are matched by name and by
// being created after this process started, so a keychain another program left
// in the same per-user directory earlier is not charged to the suite. Tests
// run in parallel, so the failure lands on the test that finished first after
// the file appeared, which is the right neighbourhood and says so.
//
// It does nothing off macOS, where none of those calls touches a key store.
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NoTemporaryKeychainsAttribute : BeforeAfterTestAttribute
{
    private readonly string? _directory;
    private readonly ISet<string>? _reported;

    // What xUnit uses: the real temp directory, one process-wide record of
    // what has been charged already.
    public NoTemporaryKeychainsAttribute() { }

    // A scratch directory and a record of its own, so a test of the guard
    // never puts a file where another test's guard would find it.
    internal NoTemporaryKeychainsAttribute(string directory, ISet<string> reported)
    {
        _directory = directory;
        _reported = reported;
    }

    public override void After(MethodInfo methodUnderTest)
    {
        var directory = _directory ?? Path.GetTempPath();
        var made = KeychainGuard.TakeNew(directory, _reported ?? KeychainGuard.Reported);
        if (made.Count == 0) return;

        throw new InvalidOperationException(
            $"A temporary keychain was created in {directory} during or just before " +
            $"{methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name}: {string.Join(", ", made)}. " +
            "On macOS CreateSelfSigned, LoadPkcs12, CopyWithPrivateKey and SslStream with a private key " +
            "are keychain operations and crash securityd in bulk. Use TestCert (BouncyCastle) instead (CB-559).");
    }
}

internal static class KeychainGuard
{
    private static readonly DateTime Started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    internal static readonly HashSet<string> Reported = [];

    // The keychain files in `directory` made at or after `since` that have not
    // been reported yet. Pure over the directory, so a test can point it at a
    // scratch one.
    internal static IReadOnlyList<string> NewIn(string directory, DateTime since, ISet<string> reported)
    {
        var found = new List<string>();

        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*.keychain*"))
        {
            if (File.GetCreationTimeUtc(path) < since) continue;
            if (reported.Add(path)) found.Add(Path.GetFileName(path));
        }

        return found;
    }

    internal static IReadOnlyList<string> TakeNew(string directory, ISet<string> reported)
    {
        if (!OperatingSystem.IsMacOS()) return [];

        lock (reported) return NewIn(directory, Started, reported);
    }
}
