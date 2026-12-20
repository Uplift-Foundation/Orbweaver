using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Orbweaver.Tests;

// CB-547: the credential read reaches the Keychain only through the ISecurityCli
// seam. No type on that path may declare the native SecItemCopyMatching call, which
// is the query that carries kSecReturnData and raised the consent dialog. The
// relay-secret store (MacOSKeychainItems) still uses it and is not on this path.
public class CredentialReadNeverUsesDataQueryTests
{
    private static readonly Type[] CredentialPath =
    {
        typeof(MacOSKeychain),
        typeof(KeychainCredentialSource),
        typeof(MacOSKeychainItemAcl),
        typeof(MacOSKeychainLock),
        typeof(SecurityCliProcess),
    };

    [Fact]
    public void NoTypeOnTheCredentialReadPathImportsSecItemCopyMatching()
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in CredentialPath)
        {
            var natives = type.GetMethods(all)
                .Where(m => m.GetCustomAttribute<DllImportAttribute>() is not null)
                .Select(m => m.GetCustomAttribute<DllImportAttribute>()!.EntryPoint ?? m.Name)
                .ToList();
            Assert.DoesNotContain(natives, n => n.StartsWith("SecItem", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheCredentialReadReachesTheKeychainOnlyThroughTheSecurityChild()
    {
        var calls = new List<IReadOnlyList<string>>();
        var cli = new RecordingCli(calls);

        MacOSKeychain.ReadGenericPassword("Claude Code-credentials", cli, "someone");

        Assert.NotEmpty(calls);
        Assert.All(calls, c => Assert.Equal("find-generic-password", c[0]));
    }

    private sealed class RecordingCli(List<IReadOnlyList<string>> calls) : ISecurityCli
    {
        public SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            calls.Add(arguments);
            return new SecurityCliResult(true, false, 44, "");
        }
    }
}
